using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kleidouchos.AwsSecretsManager;
using AwsRegistration = Kleidouchos.AwsSecretsManager.AwsSecretsManager;

namespace Kleidouchos.Tests;

/// <summary>What the cases cannot check, against a stand-in for AWS's API: AWS's own answers that AWS Emulator does not give.</summary>
public sealed class AwsTests : IDisposable
{
    private readonly StandIn _aws = new();

    public void Dispose() => _aws.Dispose();

    private static SecretStore Open(string? region = null)
    {
        AwsRegistration.Register();
        var settings = new JsonObject { ["provider"] = "aws-secrets-manager" };
        if (region is not null)
        {
            settings["region"] = region;
        }

        return SecretStore.Open(new Config(settings));
    }

    private static (HttpStatusCode, string) Fault(string type) => (HttpStatusCode.BadRequest, $$$"""{"__type":"{{{type}}}","message":"SENTINEL-value"}""");

    [Fact]
    public void RegisteringTwiceIsHarmlessAndOpenMakesNoClient()
    {
        AwsRegistration.Register();
        AwsRegistration.Register();

        var provider = (SecretsManagerProvider)SecretsManagerProvider.Create(new Config(new JsonObject { ["provider"] = "aws-secrets-manager" }));

        Assert.False(provider.HasClient);
        Assert.NotNull(Open());
    }

    [Fact]
    public void ARegionThatIsNotAStringIsInvalidConfig()
    {
        AwsRegistration.Register();

        var error = Assert.Throws<KleidouchosException>(() => SecretStore.Open(new Config(new JsonObject { ["provider"] = "aws-secrets-manager", ["region"] = 3 })));

        Assert.Equal(ErrorKind.InvalidConfig, error.Kind);
    }

    [Fact]
    public async Task AReadMakesTheClientAndGivesSecretStringBeforeSecretBinary()
    {
        _aws.Respond = (target, _) => target == "GetSecretValue"
            ? (HttpStatusCode.OK, """{"Name":"a","SecretString":"text","SecretBinary":"AQID"}""")
            : Fault("ResourceNotFoundException");
        var store = Open();

        var secret = await store.GetAsync("a");

        Assert.Equal("text", Encoding.UTF8.GetString(secret.Bytes.Span));
    }

    [Fact]
    public async Task APreviousReadAsksForTheStageAwsPrevious()
    {
        _aws.Respond = (_, _) => (HttpStatusCode.OK, """{"Name":"a","SecretBinary":"AQID"}""");
        var store = Open();

        var secret = await store.GetPreviousAsync("a");

        Assert.Equal(new byte[] { 1, 2, 3 }, secret.Bytes.ToArray());
        Assert.Equal("AWSPREVIOUS", (string?)_aws.Calls.Single().Body["VersionStage"]);
    }

    [Theory]
    [InlineData("ResourceNotFoundException", ErrorKind.NotFound)]
    [InlineData("InvalidRequestException", ErrorKind.NotFound)]
    [InlineData("AccessDeniedException", ErrorKind.Denied)]
    [InlineData("ExpiredTokenException", ErrorKind.Denied)]
    [InlineData("InternalServiceError", ErrorKind.Unavailable)]
    [InlineData("ThrottlingException", ErrorKind.Unavailable)]
    public async Task AnErrorOfTheStoreIsMappedByItsCodeAndHoldsNothingItSaid(string code, ErrorKind kind)
    {
        _aws.Respond = (_, _) => Fault(code);
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(kind, error.Kind);
        Assert.DoesNotContain("SENTINEL", error.ToString(), StringComparison.Ordinal);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task ASetOfTextIsSecretStringAndOfOtherBytesSecretBinary()
    {
        _aws.Respond = (_, _) => (HttpStatusCode.OK, "{}");
        var store = Open();

        await store.SetAsync("a", "héllo"u8.ToArray());
        await store.SetAsync("b", new byte[] { 0xff, 0xfe, 0x00 });

        var calls = _aws.Calls.ToArray();
        Assert.Equal("héllo", (string?)calls[0].Body["SecretString"]);
        Assert.Null(calls[0].Body["SecretBinary"]);
        Assert.Equal(Convert.ToBase64String(new byte[] { 0xff, 0xfe, 0x00 }), (string?)calls[1].Body["SecretBinary"]);
        Assert.Null(calls[1].Body["SecretString"]);
    }

    [Fact]
    public async Task AValueOver65536BytesIsInvalidValueAndAsksNothing()
    {
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("a", new byte[65_537]));
        await store.SetAsync("a", new byte[65_536]);

        Assert.Equal(ErrorKind.InvalidValue, error.Kind);
        Assert.Equal(["PutSecretValue"], _aws.Calls.Select(c => c.Target));
    }

    [Fact]
    public async Task ASetOfAMissingSecretCreatesItAndOneThatLosesTheRaceToCreateItPutsAgain()
    {
        var puts = 0;
        _aws.Respond = (target, _) => target switch
        {
            "PutSecretValue" when Interlocked.Increment(ref puts) == 1 => Fault("ResourceNotFoundException"),
            "CreateSecret" => Fault("ResourceExistsException"),
            _ => (HttpStatusCode.OK, "{}"),
        };
        var store = Open();

        await store.SetAsync("a", "v"u8.ToArray());

        Assert.Equal(["PutSecretValue", "CreateSecret", "PutSecretValue"], _aws.Calls.Select(c => c.Target));
    }

    [Fact]
    public async Task ASetOfASecretAwaitingDeletionRestoresItFirst()
    {
        var puts = 0;
        _aws.Respond = (target, _) => target switch
        {
            "PutSecretValue" when Interlocked.Increment(ref puts) == 1 => Fault("InvalidRequestException"),
            "DescribeSecret" => (HttpStatusCode.OK, """{"Name":"a","DeletedDate":1700000000}"""),
            _ => (HttpStatusCode.OK, "{}"),
        };
        var store = Open();

        await store.SetAsync("a", "v"u8.ToArray());

        Assert.Equal(["PutSecretValue", "DescribeSecret", "RestoreSecret", "PutSecretValue"], _aws.Calls.Select(c => c.Target));
    }

    [Fact]
    public async Task ARefusedPutThatIsNotAnAwaitedDeletionIsUnavailable()
    {
        _aws.Respond = (target, _) => target == "DescribeSecret" ? (HttpStatusCode.OK, """{"Name":"a"}""") : Fault("InvalidRequestException");
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("a", "v"u8.ToArray()));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
    }

    [Fact]
    public async Task ADeleteOfASecretAlreadyAwaitingDeletionSucceedsAndAnyOtherRefusalDoesNot()
    {
        _aws.Respond = (target, _) => target == "DescribeSecret" ? (HttpStatusCode.OK, """{"Name":"a","DeletedDate":1700000000}""") : Fault("InvalidRequestException");
        var store = Open();
        await store.DeleteAsync("a");

        _aws.Respond = (target, _) => target == "DescribeSecret" ? (HttpStatusCode.OK, """{"Name":"a"}""") : Fault("InvalidRequestException");
        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.DeleteAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
    }

    [Fact]
    public async Task ADeleteOfAMissingSecretSucceedsAndKeepsAwsDefaultRecoveryWindow()
    {
        _aws.Respond = (_, _) => Fault("ResourceNotFoundException");
        var store = Open();

        await store.DeleteAsync("a");

        Assert.Null(_aws.Calls.Single().Body["RecoveryWindowInDays"]);
        Assert.Null(_aws.Calls.Single().Body["ForceDeleteWithoutRecovery"]);
    }

    [Fact]
    public async Task AListFollowsEveryPageAsksForOneHundredAndChecksTheCaseAgain()
    {
        _aws.Respond = (_, body) => (string?)body["NextToken"] is null
            ? (HttpStatusCode.OK, """{"SecretList":[{"Name":"app/b"},{"Name":"App/x"}],"NextToken":"more"}""")
            : (HttpStatusCode.OK, """{"SecretList":[{"Name":"app/a"}]}""");
        var store = Open();

        var names = await store.ListAsync("app/");

        // AWS's filter ignores case, so App/x is left out, and the names are sorted.
        Assert.Equal(["app/a", "app/b"], names);
        Assert.Equal(2, _aws.Calls.Count);
        Assert.All(_aws.Calls, c => Assert.Equal(100, (int?)c.Body["MaxResults"]));
        Assert.Equal("more", (string?)_aws.Calls.Last().Body["NextToken"]);
        Assert.Equal("app/", (string?)_aws.Calls.First().Body["Filters"]![0]!["Values"]![0]);
    }

    [Fact]
    public async Task TheEmptyPrefixSendsNoFilter()
    {
        _aws.Respond = (_, _) => (HttpStatusCode.OK, """{"SecretList":[{"Name":"a"}]}""");
        var store = Open();

        _ = await store.ListAsync();

        Assert.Null(_aws.Calls.Single().Body["Filters"]);
    }

    [Theory]
    [InlineData("has space/")]
    [InlineData("!negated")]
    [InlineData("é")]
    public async Task APrefixNoAwsNameCanBeginWithGivesAnEmptyListWithoutAsking(string prefix)
    {
        var store = Open();

        Assert.Empty(await store.ListAsync(prefix));
        Assert.Empty(await store.ListAsync(new string('a', 513)));
        Assert.Empty(_aws.Calls);
    }

    [Fact]
    public async Task ANetworkFailureIsUnavailableWithNoCauseThatCouldHoldAnAnswer()
    {
        SecretsManagerProvider.EndpointOverride = $"http://127.0.0.1:{Conformance.Stores.FreePort()}";
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task NoCredentialsIsUnavailable()
    {
        StandIn.WithoutCredentials();
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
    }

    internal sealed record Call(string Target, JsonObject Body);

    /// <summary>A stand-in for AWS's API on a free port, which the provider's endpoint hook points at, with credentials of its own in the environment.</summary>
    private sealed class StandIn : IDisposable
    {
        private static readonly string[] Variables =
        [
            "AWS_ACCESS_KEY_ID",
            "AWS_SECRET_ACCESS_KEY",
            "AWS_SESSION_TOKEN",
            "AWS_SHARED_CREDENTIALS_FILE",
            "AWS_PROFILE",
            "AWS_REGION",
            "AWS_ENDPOINT_URL",
            "AWS_EC2_METADATA_DISABLED",
        ];

        private readonly Dictionary<string, string?> _saved = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
        private readonly HttpListener _listener = new();

        internal StandIn()
        {
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "test");
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "test");
            Environment.SetEnvironmentVariable("AWS_REGION", "us-east-1");
            Environment.SetEnvironmentVariable("AWS_ENDPOINT_URL", null);

            var port = Conformance.Stores.FreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            SecretsManagerProvider.EndpointOverride = $"http://127.0.0.1:{port}";
            _ = Task.Run(Serve);
        }

        internal ConcurrentQueue<Call> Calls { get; } = new();

        internal Func<string, JsonObject, (HttpStatusCode Status, string Body)> Respond { get; set; } = (_, _) => (HttpStatusCode.OK, "{}");

        internal static void WithoutCredentials()
        {
            foreach (var name in new[] { "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN" })
            {
                Environment.SetEnvironmentVariable(name, null);
            }

            Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", "/kleidouchos-no-such-file");
            Environment.SetEnvironmentVariable("AWS_PROFILE", "kleidouchos-no-such-profile");
            Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "true");
        }

        public void Dispose()
        {
            SecretsManagerProvider.EndpointOverride = null;
            _listener.Close();
            foreach (var (name, value) in _saved)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

        }

        private async Task Serve()
        {
            while (_listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync();
                    string text;
                    using (var reader = new StreamReader(context.Request.InputStream))
                    {
                        text = await reader.ReadToEndAsync();
                    }

                    var target = (context.Request.Headers["X-Amz-Target"] ?? string.Empty).Split('.').Last();
                    var body = JsonNode.Parse(text.Length == 0 ? "{}" : text)!.AsObject();
                    Calls.Enqueue(new Call(target, body));
                    var (status, answer) = Respond(target, body);
                    var bytes = Encoding.UTF8.GetBytes(answer);
                    context.Response.StatusCode = (int)status;
                    context.Response.ContentType = "application/x-amz-json-1.1";
                    context.Response.ContentLength64 = bytes.Length;
                    await context.Response.OutputStream.WriteAsync(bytes);
                    context.Response.Close();
                }
                catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    // The listener was closed, or a client went away.
                }
            }
        }
    }
}
