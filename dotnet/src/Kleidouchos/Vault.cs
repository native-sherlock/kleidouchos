using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kleidouchos;

/// <summary>
/// The <c>vault</c> provider, also registered as <c>openbao</c>: HashiCorp Vault, and OpenBao, which keeps
/// Vault's API. The setting <c>address</c> is an http or https URL with no query or fragment; <c>mount</c>,
/// default <c>secret</c>, has its <c>/</c> at either end dropped and no empty, <c>.</c> or <c>..</c> part and no
/// <c>%</c>, <c>?</c> or <c>#</c>; <c>auth</c>'s <c>method</c> is <c>kubernetes</c>, with <c>role</c>,
/// <c>tokenFile</c> and <c>path</c> (default <c>kubernetes</c>, as <c>mount</c>), or <c>token</c>, with
/// <c>tokenFile</c>; and in code an optional <c>httpClient</c>, an <see cref="HttpClient"/>. A name is read from
/// and written to <c>&lt;address&gt;/v1/&lt;mount&gt;/data/&lt;name&gt;</c>, the key-value store version 2,
/// and deleted, every version, at <c>.../metadata/&lt;name&gt;</c>; the previous value reads the current
/// version's number there, then the version before it, with <c>?version=</c>; a list walks <c>metadata</c> one
/// folder at a time. A token the store refuses leads to one fresh sign-in, and concurrent calls share it.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "The semaphore never allocates a wait handle, so there is nothing to dispose, and a store has no owner to dispose it.")]
internal sealed class VaultProvider : IProvider
{
    // The most an answer may hold, as in Go and Rust.
    private const long MaxAnswer = 8L * 1024 * 1024;

    // Shared by every store that supplies no client of its own, so a store needs no disposing.
    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
    {
        // No time limit of its own: the core's, 10 seconds unless the caller sets one, bounds each call.
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly JsonWriterOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _base;
    private readonly string _mount;
    private readonly string _method;
    private readonly string _role;
    private readonly string _tokenFile;
    private readonly string _login;
    private readonly HttpClient _client;

    // Held while signing in, so calls whose token was refused share one sign-in. A call stopped while it signs
    // in or waits releases it and leaves the token as it was.
    private readonly SemaphoreSlim _signingIn = new(1, 1);
    private string? _token;

    private VaultProvider(string address, string mount, string method, string role, string tokenFile, string login, HttpClient? client)
    {
        _base = address;
        _mount = mount;
        _method = method;
        _role = role;
        _tokenFile = tokenFile;
        _login = login;
        _client = client ?? SharedClient;
    }

    internal static IProvider Create(Config config)
    {
        var address = config.GetString("address") ?? string.Empty;

        // A query or fragment, even an empty one, would swallow the path each call appends.
        var ok = Uri.TryCreate(address, UriKind.Absolute, out var url)
            && url.Scheme is "http" or "https"
            && url.Host.Length > 0
            && !address.Contains('?', StringComparison.Ordinal)
            && !address.Contains('#', StringComparison.Ordinal);
        if (!ok)
        {
            throw Bad("address must be an http or https URL with no query or fragment");
        }

        var mount = Trimmed(config.GetString("mount"), "secret");
        if (!Plain(mount))
        {
            throw Bad("mount must have no empty, . or .. part, and no %, ? or #");
        }

        JsonObject auth;
        switch (config["auth"])
        {
            case null:
                auth = [];
                break;
            case JsonObject object1:
                auth = object1;
                break;
            default:
                throw Bad("auth must be an object");
        }

        var method = Text(auth, "method");
        var role = Text(auth, "role");
        var tokenFile = Text(auth, "tokenFile");
        var login = Trimmed(Text(auth, "path"), "kubernetes");
        if (!Plain(login))
        {
            throw Bad("auth.path must have no empty, . or .. part, and no %, ? or #");
        }

        if (method == "kubernetes" && (role.Length == 0 || tokenFile.Length == 0))
        {
            throw Bad("auth method kubernetes needs role and tokenFile");
        }

        if (method == "token" && tokenFile.Length == 0)
        {
            throw Bad("auth method token needs tokenFile");
        }

        if (method is not ("kubernetes" or "token"))
        {
            throw Bad("auth.method must be kubernetes or token");
        }

        return new VaultProvider(address.TrimEnd('/'), Escape(mount), method, role, tokenFile, Escape(login), config.GetCode<HttpClient>("httpClient"));
    }

    public async Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken)
    {
        var url = Url("data", Checked(name));
        var answer = await RequestAsync("GET", url, null, cancellationToken).ConfigureAwait(false);
        return answer.Status == HttpStatusCode.NotFound
            ? throw new KleidouchosException(ErrorKind.NotFound, "no secret has that name")
            : SecretOf(answer.Body);
    }

    public async Task<Secret> GetPreviousAsync(string name, CancellationToken cancellationToken)
    {
        var url = Url("data", Checked(name));
        var current = await RequestAsync("GET", url, null, cancellationToken).ConfigureAwait(false);
        if (current.Status == HttpStatusCode.NotFound)
        {
            throw new KleidouchosException(ErrorKind.NotFound, "no secret has that name");
        }

        var version = VersionOf(current.Body);
        if (version <= 1)
        {
            throw new KleidouchosException(ErrorKind.NotFound, "the secret has no previous version");
        }

        // A version deleted or destroyed in Vault answers 404.
        var previous = await RequestAsync("GET", $"{url}?version={version - 1}", null, cancellationToken).ConfigureAwait(false);
        return previous.Status == HttpStatusCode.NotFound
            ? throw new KleidouchosException(ErrorKind.NotFound, "the store holds no previous version")
            : SecretOf(previous.Body);
    }

    public async Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken)
    {
        var url = Url("data", Checked(name));

        // invalid_value, with no part of the value, unless an object of strings.
        var fields = FieldsJson.Encode(new Secret(value).Fields());
        var body = Encoding.UTF8.GetBytes("{\"data\":").Concat(fields).Append((byte)'}').ToArray();
        var answer = await RequestAsync("POST", url, body, cancellationToken).ConfigureAwait(false);
        if (answer.Status == HttpStatusCode.NotFound)
        {
            throw new KleidouchosException(ErrorKind.Unavailable, "the store answered with status 404");
        }
    }

    public async Task DeleteAsync(string name, CallOptions options, CancellationToken cancellationToken)
    {
        // A 404 is a secret already gone.
        _ = await RequestAsync("DELETE", Url("metadata", Checked(name)), null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListAsync(string prefix, CallOptions options, CancellationToken cancellationToken)
    {
        var names = new List<string>();

        // The folder the prefix is in.
        var folders = new Stack<string>([prefix[..(prefix.LastIndexOf('/') + 1)]]);
        while (folders.Count > 0)
        {
            var folder = folders.Pop();
            if (folder.Length > 0 && Climbs(folder[..^1]))
            {
                continue;
            }

            var answer = await RequestAsync("LIST", Url("metadata", folder), null, cancellationToken).ConfigureAwait(false);
            if (answer.Status == HttpStatusCode.NotFound)
            {
                // No names there.
                continue;
            }

            foreach (var key in KeysOf(answer.Body))
            {
                var path = folder + key;
                if (!key.EndsWith('/'))
                {
                    names.Add(path);
                }
                else if (path.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(path, StringComparison.Ordinal))
                {
                    folders.Push(path);
                }
            }
        }

        return names;
    }

    // The setting with its / at either end dropped, or the default when nothing is left.
    private static string Trimmed(string? setting, string fallback) =>
        setting?.Trim('/') is { Length: > 0 } trimmed ? trimmed : fallback;

    private static KleidouchosException Bad(string message) => new(ErrorKind.InvalidConfig, $"vault: {message}");

    private static string Text(JsonObject settings, string key)
    {
        var node = settings[key];
        if (node is null)
        {
            return string.Empty;
        }

        return node is JsonValue value && value.TryGetValue<string>(out var text) ? text : throw Bad($"{key} must be a string");
    }

    /// <summary>The name, or <see cref="ErrorKind.NotFound"/> if it climbs: get, set and delete refuse the same names.</summary>
    private static string Checked(string name) =>
        Climbs(name) ? throw new KleidouchosException(ErrorKind.NotFound, "no secret has that name") : name;

    /// <summary>Whether a part is empty or a dot, which would climb out of the mount once the URL is normalised.</summary>
    private static bool Climbs(string path) => path.Split('/').Any(part => part is "" or "." or "..");

    /// <summary>
    /// Whether a mount names one place as written: no empty or dot part, and no <c>%</c>, which another client could
    /// decode into one, nor a <c>?</c> or <c>#</c>.
    /// </summary>
    private static bool Plain(string path) => !Climbs(path) && path.IndexOfAny(['%', '?', '#']) < 0;

    private static string Escape(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private string Url(string kind, string path) => $"{_base}/v1/{_mount}/{kind}/{Escape(path)}";

    /// <summary>The key-value store's answer, a 2xx or a 404, after one fresh sign-in if it refused the token.</summary>
    private async Task<Answer> RequestAsync(string method, string url, byte[]? payload, CancellationToken cancellationToken)
    {
        var token = await SessionAsync(null, cancellationToken).ConfigureAwait(false);
        var answer = await SendAsync(method, url, token, payload, cancellationToken).ConfigureAwait(false);
        if (answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            token = await SessionAsync(token, cancellationToken).ConfigureAwait(false);
            answer = await SendAsync(method, url, token, payload, cancellationToken).ConfigureAwait(false);
        }

        if (answer.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new KleidouchosException(ErrorKind.Denied, "the store refused the caller");
        }

        return answer.Status != HttpStatusCode.NotFound && (int)answer.Status is < 200 or > 299
            ? throw new KleidouchosException(ErrorKind.Unavailable, $"the store answered with status {(int)answer.Status}")
            : answer;
    }

    /// <summary>The token to send: the current one, or a fresh sign-in's if there is none or it was refused.</summary>
    private async Task<string> SessionAsync(string? refused, CancellationToken cancellationToken)
    {
        await _signingIn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_token is null || _token == refused)
            {
                _token = await SignInAsync(cancellationToken).ConfigureAwait(false);
            }

            return _token;
        }
        finally
        {
            _signingIn.Release();
        }
    }

    private async Task<string> SignInAsync(CancellationToken cancellationToken)
    {
        string read;
        try
        {
            read = await File.ReadAllTextAsync(_tokenFile, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new KleidouchosException(ErrorKind.InvalidConfig, "cannot read the tokenFile", error);
        }

        var token = read.Trim();
        if (_method == "kubernetes")
        {
            var login = $"{_base}/v1/auth/{_login}/login";
            var body = LoginBody(("role", _role), ("jwt", token));
            var answer = await SendAsync("POST", login, string.Empty, body, cancellationToken).ConfigureAwait(false);
            if (answer.Status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                throw new KleidouchosException(ErrorKind.Denied, "the store refused the sign-in");
            }

            if (answer.Status != HttpStatusCode.OK)
            {
                throw new KleidouchosException(ErrorKind.Unavailable, $"the store answered the sign-in with status {(int)answer.Status}");
            }

            token = ClientToken(answer.Body) ?? throw new KleidouchosException(ErrorKind.Unavailable, "the store's sign-in answer holds no token");
        }

        return token.Length == 0 ? throw new KleidouchosException(ErrorKind.InvalidConfig, "the tokenFile is empty") : token;
    }

    private async Task<Answer> SendAsync(string method, string url, string token, byte[]? payload, CancellationToken cancellationToken)
    {
        Exception? failure;
        try
        {
            if (!Uri.TryCreate(url, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }, out var uri))
            {
                throw new KleidouchosException(ErrorKind.Unavailable, "the request's address is not valid");
            }

            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            if (token.Length > 0)
            {
                request.Headers.Add("X-Vault-Token", token);
            }

            if (payload is not null)
            {
                request.Content = new ByteArrayContent(payload);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }

            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return new Answer(response.StatusCode, await ReadAsync(response, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or FormatException or InvalidOperationException)
        {
            // OperationCanceledException here is the supplied client's own time limit, which fired: the store
            // did not answer in time. Nothing but a connection's own failure is kept as the cause.
            failure = error is HttpRequestException or IOException ? error : null;
        }

        throw new KleidouchosException(ErrorKind.Unavailable, "the store could not be reached", failure);
    }

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > MaxAnswer)
        {
            throw TooBig();
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var body = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (body.Length + read > MaxAnswer)
                {
                    throw TooBig();
                }

                body.Write(chunk, 0, read);
            }

            return body.ToArray();
        }
    }

    private static KleidouchosException TooBig() => new(ErrorKind.Unavailable, "the store's answer is over 8 MiB");

    private static byte[] LoginBody(params (string Key, string Value)[] fields)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in fields)
            {
                writer.WriteString(key, value);
            }

            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    // The answer's JSON, or null: never thrown, as the parser's error holds the body, which may hold a secret.
    private static JsonDocument? Json(byte[] body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ClientToken(byte[] body)
    {
        using var document = Json(body);
        return document is not null
            && document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("auth", out var auth)
            && auth.ValueKind == JsonValueKind.Object
            && auth.TryGetProperty("client_token", out var token)
            && token.ValueKind == JsonValueKind.String
            && token.GetString() is { Length: > 0 } given
                ? given
                : null;
    }

    private static KleidouchosException NotKv() =>
        new(ErrorKind.Unavailable, "the store's answer is not what a key-value store version 2 gives");

    private static Secret SecretOf(byte[] body)
    {
        using var document = Json(body);
        if (document is null
            || document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
        {
            throw NotKv();
        }

        if (!data.TryGetProperty("data", out var fields) || fields.ValueKind == JsonValueKind.Null)
        {
            // A deleted version.
            throw new KleidouchosException(ErrorKind.NotFound, "the secret has no current version");
        }

        if (fields.ValueKind != JsonValueKind.Object)
        {
            throw NotKv();
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, Compact))
        {
            fields.WriteTo(writer);
        }

        return new Secret(stream.ToArray());
    }

    private static long VersionOf(byte[] body)
    {
        using var document = Json(body);

        // Versions count from 1.
        return document is not null
            && document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("metadata", out var metadata)
            && metadata.ValueKind == JsonValueKind.Object
            && metadata.TryGetProperty("version", out var version)
            && version.ValueKind == JsonValueKind.Number
            && version.TryGetInt64(out var number)
            && number >= 1
                ? number
                : throw new KleidouchosException(ErrorKind.Unavailable, "the store's answer names no version of the secret");
    }

    private static List<string> KeysOf(byte[] body)
    {
        using var document = Json(body);
        if (document is not null
            && document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("keys", out var keys)
            && keys.ValueKind == JsonValueKind.Array
            && keys.EnumerateArray().All(key => key.ValueKind == JsonValueKind.String))
        {
            return [.. keys.EnumerateArray().Select(key => key.GetString()!)];
        }

        throw new KleidouchosException(ErrorKind.Unavailable, "the store's list is not what a key-value store version 2 gives");
    }

    private readonly record struct Answer(HttpStatusCode Status, byte[] Body);
}
