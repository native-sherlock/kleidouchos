using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Kleidouchos.Tests.Conformance;

/// <summary>
/// A real Vault and a real OpenBao, each in Docker on the host network and a free port, for the whole run;
/// removed at its end, pass or fail. The Kubernetes method needs a TokenReview answer, which the
/// <see cref="Reviewer"/> gives, counting each one as a sign-in. Started by the first case that needs them.
/// </summary>
public sealed class Stores : IAsyncDisposable
{
    internal const string RootToken = "SENTINEL-token-root";

    // The mounts emptied before each case.
    internal static readonly string[] Mounts = ["secret", "kv"];

    private static readonly (string Which, string Image, string Env)[] Images =
    [
        ("vault", "hashicorp/vault:latest", "VAULT"),
        ("openbao", "openbao/openbao:latest", "BAO"),
    ];

    private readonly SemaphoreSlim _starting = new(1, 1);
    private readonly List<string> _names = [];
    private Dictionary<string, string>? _addresses;

    internal Reviewer Reviewer { get; } = new();

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static async Task<string> Docker(params string[] arguments)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return process.ExitCode == 0
            ? await output
            : throw new InvalidOperationException($"docker {arguments[0]} failed: {await error}");
    }

    /// <summary>The address of each store, started if they are not yet.</summary>
    internal async Task<IReadOnlyDictionary<string, string>> Addresses()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable("KLEIDOUCHOS_NO_DOCKER") is { Length: > 0 }, "KLEIDOUCHOS_NO_DOCKER is set");
        await _starting.WaitAsync();
        try
        {
            return _addresses ??= await Start();
        }
        finally
        {
            _starting.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_names.Count > 0)
        {
            try
            {
                _ = await Docker(["rm", "-f", .. _names]);
            }
            catch (InvalidOperationException)
            {
                // Already gone.
            }
        }

        Reviewer.Dispose();
        _starting.Dispose();
    }

    private static string Pem()
    {
        // Any certificate: OpenBao wants a CA even though the Reviewer is plain http.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return certificate.ExportCertificatePem();
    }

    private async Task<Dictionary<string, string>> Start()
    {
        var addresses = new Dictionary<string, string>();
        foreach (var (which, image, env) in Images)
        {
            // Unique to this run, since another run may use Docker at the same time.
            var name = $"kleidouchos-dotnet-{which}-{Environment.ProcessId}";
            _names.Add(name);
            var port = FreePort();
            _ = await Docker(
                "run", "-d", "--rm", "--name", name, "--network", "host",
                "-e", $"{env}_DEV_ROOT_TOKEN_ID={RootToken}",
                "-e", $"{env}_DEV_LISTEN_ADDRESS=127.0.0.1:{port}",
                image, "server", "-dev");
            addresses[which] = $"http://127.0.0.1:{port}";
        }

        var ca = Pem();
        foreach (var address in addresses.Values)
        {
            await Configure(address, Reviewer.Address, ca);
        }

        return addresses;
    }

    private static async Task Configure(string address, string reviewer, string ca)
    {
        using var http = new HttpClient();
        var healthy = false;
        for (var i = 0; i < 150 && !healthy; i++)
        {
            try
            {
                _ = await Api(http, address, "GET", "sys/health");
                healthy = true;
            }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException)
            {
                await Task.Delay(200);
            }
        }

        Assert.True(healthy, $"no store came up at {address}");
        _ = await Api(http, address, "POST", "sys/mounts/kv", new JsonObject { ["type"] = "kv", ["options"] = new JsonObject { ["version"] = "2" } });
        var policy = string.Concat(Mounts.Select(m =>
            $"path \"{m}/data/*\" {{ capabilities = [\"create\", \"update\", \"read\"] }}\n"
            + $"path \"{m}/metadata/*\" {{ capabilities = [\"delete\", \"list\"] }}\n"
            + $"path \"{m}/metadata\" {{ capabilities = [\"list\"] }}\n"));
        _ = await Api(http, address, "PUT", "sys/policies/acl/kv-write", new JsonObject { ["policy"] = policy });
        _ = await Api(http, address, "POST", "sys/auth/kubernetes", new JsonObject { ["type"] = "kubernetes" });
        _ = await Api(http, address, "POST", "auth/kubernetes/config", new JsonObject
        {
            ["kubernetes_host"] = reviewer,
            ["token_reviewer_jwt"] = "x",
            ["disable_local_ca_jwt"] = true,
            ["disable_iss_validation"] = true,
            ["kubernetes_ca_cert"] = ca,
        });
        JsonObject Role(bool withPolicy)
        {
            var role = new JsonObject
            {
                ["bound_service_account_names"] = "myapp",
                ["bound_service_account_namespaces"] = "default",
                ["ttl"] = "1h",
            };
            if (withPolicy)
            {
                role["policies"] = "kv-write";
            }

            return role;
        }

        _ = await Api(http, address, "POST", "auth/kubernetes/role/myapp", Role(withPolicy: true));

        // Signs in, reads nothing.
        _ = await Api(http, address, "POST", "auth/kubernetes/role/myapp-denied", Role(withPolicy: false));
    }

    /// <summary>Calls the store directly, as root; null for an empty answer.</summary>
    internal static async Task<JsonNode?> Api(HttpClient http, string address, string method, string path, JsonObject? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{address}/v1/{path}");
        request.Headers.Add("X-Vault-Token", RootToken);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var response = await http.SendAsync(request);
        var answer = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new VaultApiException(response.StatusCode, $"{method} {path} answered {(int)response.StatusCode}");
        }

        return answer.Length == 0 ? null : JsonNode.Parse(answer);
    }

    internal sealed class VaultApiException(HttpStatusCode status, string message) : InvalidOperationException(message)
    {
        internal HttpStatusCode Status { get; } = status;
    }
}

/// <summary>Vouches for any service-account token, as Kubernetes' TokenReview would for JWT.</summary>
internal sealed class Reviewer : IDisposable
{
    private const string Review =
        """{"apiVersion":"authentication.k8s.io/v1","kind":"TokenReview","status":{"authenticated":true,"user":{"username":"system:serviceaccount:default:myapp","uid":"1","groups":["system:serviceaccounts"]}}}""";

    private readonly HttpListener _listener = new();
    private int _reviews;

    internal Reviewer()
    {
        var port = Stores.FreePort();
        Address = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(Address + "/");
        _listener.Start();
        _ = Task.Run(Serve);
    }

    internal string Address { get; }

    /// <summary>The reviews answered since the run began.</summary>
    internal int Reviews => Volatile.Read(ref _reviews);

    public void Dispose() => _listener.Close();

    private async Task Serve()
    {
        while (_listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync();
                using var body = new StreamReader(context.Request.InputStream);
                _ = await body.ReadToEndAsync();
                _ = Interlocked.Increment(ref _reviews);
                var answer = Encoding.UTF8.GetBytes(Review);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = answer.Length;
                await context.Response.OutputStream.WriteAsync(answer);
                context.Response.Close();
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // The listener was closed, or a client went away.
            }
        }
    }
}

/// <summary>An unsigned service-account token with the claims the kubernetes method reads: the store checks it with the Reviewer, not by its signature.</summary>
internal static class Jwt
{
    internal static readonly string Token = string.Join(
        '.',
        Part("""{"alg":"RS256","typ":"JWT"}"""),
        Part("""{"iss":"kubernetes/serviceaccount","sub":"system:serviceaccount:default:myapp","kubernetes.io":{"namespace":"default","serviceaccount":{"name":"myapp","uid":"1"}}}"""),
        "sig");

    private static string Part(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
