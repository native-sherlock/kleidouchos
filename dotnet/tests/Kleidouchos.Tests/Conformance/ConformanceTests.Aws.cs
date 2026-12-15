using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using AwsRegistration = Kleidouchos.AwsSecretsManager.AwsSecretsManager;

namespace Kleidouchos.Tests.Conformance;

public partial class ConformanceTests
{
    // One namespace per case, since AWS Emulator cannot recreate a secret under a name an earlier case deleted.
    private static int _awsCases;

    public static IEnumerable<TheoryDataRow<string>> AwsCases() => Cases.For("aws-secrets-manager");

    [Theory]
    [MemberData(nameof(AwsCases))]
    public async Task AwsSecretsManager(string name)
    {
        AwsRegistration.Register();
        var c = Cases.Named(name);
        using var client = new AmazonSecretsManagerClient();
        await using var fx = await AwsFixture.Create(client, c);
        var fixture = new Fixture
        {
            Settings = new JsonObject { ["provider"] = "aws-secrets-manager" },
            OperatorSet = fx.Set,
            OperatorDelete = fx.Delete,
            Namespace = fx.Prefix,
        };
        await Runner.Run(c, Runner.Merge(fixture.Settings, c["config"]?.AsObject() ?? []), fixture);
    }

    /// <summary>One case's secrets in the emulator, and the stand-in store its fault needs.</summary>
    private sealed class AwsFixture : IAsyncDisposable
    {
        private readonly AmazonSecretsManagerClient _client;
        private readonly HashSet<string> _seeded = [];
        private TcpListener? _hangs;
        private HttpListener? _errors;

        private AwsFixture(AmazonSecretsManagerClient client)
        {
            _client = client;
            Prefix = $"case{Interlocked.Increment(ref _awsCases)}-{Environment.ProcessId}/";
        }

        internal string Prefix { get; }

        internal static async Task<AwsFixture> Create(AmazonSecretsManagerClient client, JsonObject c)
        {
            var fixture = new AwsFixture(client);
            switch ((string?)c["store"])
            {
                case "down":
                    SetEndpoint($"http://127.0.0.1:{Stores.FreePort()}");
                    break;
                case "hangs":
                    // The system accepts the connection; nothing ever reads it or answers.
                    fixture._hangs = new TcpListener(IPAddress.Loopback, 0);
                    fixture._hangs.Start();
                    SetEndpoint($"http://127.0.0.1:{((IPEndPoint)fixture._hangs.LocalEndpoint).Port}");
                    break;
                case "errors":
                    var port = Stores.FreePort();
                    fixture._errors = new HttpListener();
                    fixture._errors.Prefixes.Add($"http://127.0.0.1:{port}/");
                    fixture._errors.Start();
                    _ = Task.Run(() => ServeErrors(fixture._errors));
                    SetEndpoint($"http://127.0.0.1:{port}");
                    break;
                default:
                    break;
            }

            await fixture.Set(c["seed"]?.AsObject() ?? []);
            return fixture;
        }

        internal async Task Set(JsonObject values)
        {
            foreach (var (name, value) in values)
            {
                var qualified = Prefix + name;
                var text = value is JsonObject ? null : (string)value!;
                var binary = value is JsonObject ? new MemoryStream(Cases.BytesOf(value)) : null;
                if (_seeded.Contains(qualified))
                {
                    _ = await _client.PutSecretValueAsync(new PutSecretValueRequest { SecretId = qualified, SecretString = text, SecretBinary = binary });
                }
                else
                {
                    _ = await _client.CreateSecretAsync(new CreateSecretRequest { Name = qualified, SecretString = text, SecretBinary = binary });
                }

                _ = _seeded.Add(qualified);
            }
        }

        /// <summary>Schedules the secret for deletion, with the default recovery window.</summary>
        internal async Task Delete(string name) =>
            _ = await _client.DeleteSecretAsync(new DeleteSecretRequest { SecretId = Prefix + name });

        /// <summary>Removes every secret of the case, those its set steps made and those awaiting deletion too.</summary>
        public async ValueTask DisposeAsync()
        {
            SetEndpoint(null);
            string? token = null;
            do
            {
                var page = await _client.ListSecretsAsync(new ListSecretsRequest
                {
                    Filters = [new Filter { Key = FilterNameStringType.Name, Values = [Prefix] }],
                    IncludePlannedDeletion = true,
                    NextToken = token,
                });
                foreach (var secret in page.SecretList ?? [])
                {
                    _ = await _client.DeleteSecretAsync(new DeleteSecretRequest { SecretId = secret.Name, ForceDeleteWithoutRecovery = true });
                }

                token = page.NextToken;
            }
            while (!string.IsNullOrEmpty(token));

            _hangs?.Stop();
            _errors?.Close();
        }

        private static void SetEndpoint(string? endpoint) => Kleidouchos.AwsSecretsManager.SecretsManagerProvider.EndpointOverride = endpoint;

        /// <summary>A store that answers every call with an error of its own.</summary>
        private static async Task ServeErrors(HttpListener listener)
        {
            while (listener.IsListening)
            {
                try
                {
                    var context = await listener.GetContextAsync();
                    using (var body = new StreamReader(context.Request.InputStream))
                    {
                        _ = await body.ReadToEndAsync();
                    }

                    var answer = Encoding.UTF8.GetBytes("""{"__type":"InternalServiceError","message":"SENTINEL-value"}""");
                    context.Response.StatusCode = 500;
                    context.Response.ContentType = "application/x-amz-json-1.1";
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
}
