using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;

namespace Kleidouchos.AwsSecretsManager;

/// <summary>
/// A name is read with <c>GetSecretValue</c>; its <c>SecretString</c>, or else its <c>SecretBinary</c>, is the
/// secret's bytes, and the previous value reads the version staged <c>AWSPREVIOUS</c> the same way. A set calls
/// <c>PutSecretValue</c>, and <c>CreateSecret</c> when the secret is missing, or <c>RestoreSecret</c> first when it
/// awaits deletion; a delete calls <c>DeleteSecret</c> with AWS's default recovery window; a list follows every
/// page of <c>ListSecrets</c> with the <c>name</c> filter.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "A store has no owner to dispose its provider; the SDK shares its connections between clients.")]
internal sealed partial class SecretsManagerProvider : IProvider
{
    // The most bytes AWS holds in one secret's value.
    private const int Limit = 65_536;

    // A name the store does not accept, or a secret scheduled for deletion (InvalidRequestException).
    private static readonly HashSet<string> NotFoundCodes =
    [
        "ResourceNotFoundException",
        "InvalidParameterException",
        "ValidationException",
        "InvalidRequestException",
    ];

    private static readonly HashSet<string> DeniedCodes =
    [
        "AccessDeniedException",
        "UnrecognizedClientException",
        "InvalidSignatureException",
        "ExpiredTokenException",
        "InvalidClientTokenId",
    ];

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string? _region;
    private readonly Lock _making = new();
    private AmazonSecretsManagerClient? _client;

    private SecretsManagerProvider(string? region)
    {
        _region = region;
    }

    /// <summary>Tests point the provider at a stand-in store; otherwise the SDK's own settings name the endpoint.</summary>
    internal static string? EndpointOverride { get; set; }

    /// <summary>How many clients the provider has made: none before its first call.</summary>
    internal bool HasClient => _client is not null;

    internal static IProvider Create(Config config) =>
        new SecretsManagerProvider(config.GetString("region"));

    public async Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken) =>
        await ReadAsync(name, null, cancellationToken).ConfigureAwait(false);

    public async Task<Secret> GetPreviousAsync(string name, CancellationToken cancellationToken) =>
        await ReadAsync(name, "AWSPREVIOUS", cancellationToken).ConfigureAwait(false);

    public async Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken)
    {
        if (value.Length > Limit)
        {
            throw new KleidouchosException(ErrorKind.InvalidValue, "the value is over 65,536 bytes, AWS's limit");
        }

        var client = Connect();
        var bytes = value.ToArray();
        string? text = null;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // Not text: stored as binary.
        }

        var put = new PutSecretValueRequest { SecretId = name };
        var create = new CreateSecretRequest { Name = name };
        if (text is not null)
        {
            put.SecretString = text;
            create.SecretString = text;
        }
        else
        {
            put.SecretBinary = new MemoryStream(bytes);
            create.SecretBinary = new MemoryStream(bytes);
        }

        var (_, code) = await AskAsync(() => client.PutSecretValueAsync(put, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (code == "ResourceNotFoundException")
        {
            (_, code) = await AskAsync(() => client.CreateSecretAsync(create, cancellationToken), cancellationToken).ConfigureAwait(false);

            // A concurrent set created it first.
            if (code == "ResourceExistsException")
            {
                put.SecretBinary?.Seek(0, SeekOrigin.Begin);
                (_, code) = await AskAsync(() => client.PutSecretValueAsync(put, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
        }
        else if (code == "InvalidRequestException" && await AwaitsDeletionAsync(client, name, cancellationToken).ConfigureAwait(false))
        {
            (_, code) = await AskAsync(() => client.RestoreSecretAsync(new RestoreSecretRequest { SecretId = name }, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (code.Length == 0)
            {
                put.SecretBinary?.Seek(0, SeekOrigin.Begin);
                (_, code) = await AskAsync(() => client.PutSecretValueAsync(put, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
        }

        if (code.Length > 0)
        {
            throw Error(code, writing: true);
        }
    }

    public async Task DeleteAsync(string name, CallOptions options, CancellationToken cancellationToken)
    {
        var client = Connect();
        var (_, code) = await AskAsync(() => client.DeleteSecretAsync(new DeleteSecretRequest { SecretId = name }, cancellationToken), cancellationToken).ConfigureAwait(false);

        // Already gone; or, as real AWS refuses where AWS Emulator does not, already awaiting deletion.
        if (code == "ResourceNotFoundException"
            || (code == "InvalidRequestException" && await AwaitsDeletionAsync(client, name, cancellationToken).ConfigureAwait(false)))
        {
            return;
        }

        if (code.Length > 0)
        {
            throw Error(code, writing: true);
        }
    }

    public async Task<IReadOnlyList<string>> ListAsync(string prefix, CallOptions options, CancellationToken cancellationToken)
    {
        // A prefix no AWS name can begin with, and AWS would refuse the filter.
        if (!Nameable().IsMatch(prefix))
        {
            return [];
        }

        var client = Connect();
        var names = new List<string>();
        string? token = null;
        do
        {
            var request = new ListSecretsRequest { MaxResults = 100, NextToken = token };
            if (prefix.Length > 0)
            {
                request.Filters = [new Filter { Key = FilterNameStringType.Name, Values = [prefix] }];
            }

            var (page, code) = await AskAsync(() => client.ListSecretsAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
            if (page is null)
            {
                throw Error(code);
            }

            names.AddRange((page.SecretList ?? []).Select(secret => secret.Name));
            token = page.NextToken;
        }
        while (!string.IsNullOrEmpty(token));

        return names;
    }

    // Every prefix of an AWS name, which is at most 512 characters; checking first also keeps a leading ! from negating the filter.
    [GeneratedRegex("^[A-Za-z0-9/_+=.@-]{0,512}$")]
    private static partial Regex Nameable();

    private static KleidouchosException Error(string code, bool writing = false)
    {
        // set and delete have already dealt with a secret awaiting deletion: if InvalidRequestException
        // stands, the secret exists and the store refused for a reason of its own.
        if (NotFoundCodes.Contains(code) && !(writing && code == "InvalidRequestException"))
        {
            return new KleidouchosException(ErrorKind.NotFound, "no secret has that name");
        }

        return DeniedCodes.Contains(code)
            ? new KleidouchosException(ErrorKind.Denied, $"the store refused the caller ({code})")
            : new KleidouchosException(ErrorKind.Unavailable, $"the store answered with {code}");
    }

    /// <summary>
    /// Made by the first call, never by Open: the SDK looks up credentials when it makes a client, which can be a
    /// network call.
    /// </summary>
    private AmazonSecretsManagerClient Connect()
    {
        lock (_making)
        {
            if (_client is not null)
            {
                return _client;
            }

            try
            {
                var settings = new AmazonSecretsManagerConfig();
                if (_region is not null)
                {
                    settings.RegionEndpoint = RegionEndpoint.GetBySystemName(_region);
                }

                if (EndpointOverride is not null)
                {
                    settings.ServiceURL = EndpointOverride;
                }

                _client = new AmazonSecretsManagerClient(settings);
                return _client;
            }
            catch (AmazonClientException)
            {
                // No credentials found to call it with: nothing from the SDK is kept, as it may hold the store's answer.
            }
        }

        throw new KleidouchosException(ErrorKind.Unavailable, "no credentials were found to call the store with");
    }

    private async Task<Secret> ReadAsync(string name, string? stage, CancellationToken cancellationToken)
    {
        var client = Connect();

        // Without a stage, AWS reads AWSCURRENT.
        var request = new GetSecretValueRequest { SecretId = name, VersionStage = stage };
        var (answer, code) = await AskAsync(() => client.GetSecretValueAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
        if (answer is null)
        {
            throw Error(code);
        }

        return answer.SecretString is not null
            ? new Secret(Encoding.UTF8.GetBytes(answer.SecretString))
            : new Secret(answer.SecretBinary?.ToArray() ?? []);
    }

    private static async Task<bool> AwaitsDeletionAsync(AmazonSecretsManagerClient client, string name, CancellationToken cancellationToken)
    {
        var (described, _) = await AskAsync(() => client.DescribeSecretAsync(new DescribeSecretRequest { SecretId = name }, cancellationToken), cancellationToken).ConfigureAwait(false);
        return described?.DeletedDate is not null;
    }

    /// <summary>
    /// The call's answer and no code, or no answer and the code of the error the store answered with. A call that
    /// could not reach the store is <see cref="ErrorKind.Unavailable"/>; the SDK's exception, which can carry the
    /// store's answer, is never kept.
    /// </summary>
    private static async Task<(T? Answer, string Code)> AskAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        string? failure;
        try
        {
            return (await call().ConfigureAwait(false), string.Empty);
        }
        catch (AmazonServiceException error) when (!string.IsNullOrEmpty(error.ErrorCode))
        {
            return (default, error.ErrorCode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is AmazonClientException or HttpRequestException or IOException or OperationCanceledException)
        {
            failure = error.GetType().Name;
        }

        throw new KleidouchosException(ErrorKind.Unavailable, $"the store could not be reached ({failure})");
    }
}
