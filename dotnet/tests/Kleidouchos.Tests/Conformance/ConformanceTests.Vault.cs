using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Kleidouchos.Tests.Conformance;

public partial class ConformanceTests(Stores stores)
{
    public static IEnumerable<TheoryDataRow<string>> VaultCases() => Cases.For("vault");

    public static IEnumerable<TheoryDataRow<string>> OpenBaoCases() => Cases.For("openbao");

    [Theory]
    [MemberData(nameof(VaultCases))]
    public Task Vault(string name) => RunVault("vault", name);

    [Theory]
    [MemberData(nameof(OpenBaoCases))]
    public Task OpenBao(string name) => RunVault("openbao", name);

    /// <summary>Each case opens provider vault, unless its config says openbao.</summary>
    private async Task RunVault(string which, string name)
    {
        var c = Cases.Named(name);
        var address = (await stores.Addresses())[which];
        var tmp = Directory.CreateTempSubdirectory("kleidouchos-vault-").FullName;
        using var http = new HttpClient();
        try
        {
            await using var fx = await VaultFixture.Create(http, address, c, tmp, stores.Reviewer);
            var fixture = fx.Fixture();
            await Runner.Run(c, Runner.Merge(fixture.Settings, c["config"]?.AsObject() ?? []), fixture);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    /// <summary>One case's store: the config to open, its seeds, and the levers its steps pull.</summary>
    private sealed class VaultFixture : IAsyncDisposable
    {
        private readonly HttpClient _http;
        private readonly string _address;
        private readonly string _mount;
        private readonly Reviewer _reviewer;
        private readonly int _base;
        private readonly JsonObject _settings;
        private readonly Dictionary<string, object> _code = [];
        private TcpListener? _hangs;

        private VaultFixture(HttpClient http, string address, JsonObject c, string tmp, Reviewer reviewer)
        {
            _http = http;
            _address = address;
            _mount = ((string?)c["config"]?["mount"] ?? "secret").Trim('/');
            _reviewer = reviewer;
            _base = reviewer.Reviews;
            var tokenFile = Path.Join(tmp, "token");
            var method = (string?)c["config"]?["auth"]?["method"];
            System.IO.File.WriteAllText(tokenFile, (string?)c["token"] ?? (method == "token" ? Stores.RootToken : Jwt.Token));
            var role = (string?)c["store"] == "refuses" ? "myapp-denied" : "myapp";
            _settings = new JsonObject
            {
                ["provider"] = "vault",
                ["address"] = address,
                ["auth"] = new JsonObject { ["method"] = "kubernetes", ["role"] = role, ["tokenFile"] = tokenFile },
            };
            switch ((string?)c["store"])
            {
                case "down":
                    _settings["address"] = $"http://127.0.0.1:{Stores.FreePort()}";
                    break;
                case "hangs":
                    // The system accepts the connection; nothing ever reads it or answers.
                    _hangs = new TcpListener(IPAddress.Loopback, 0);
                    _hangs.Start();
                    _settings["address"] = $"http://127.0.0.1:{((IPEndPoint)_hangs.LocalEndpoint).Port}";
                    break;
                case "errors":
                    _code["httpClient"] = new HttpClient(new Errors(_mount));
                    break;
                default:
                    break;
            }
        }

        internal static async Task<VaultFixture> Create(HttpClient http, string address, JsonObject c, string tmp, Reviewer reviewer)
        {
            var fixture = new VaultFixture(http, address, c, tmp, reviewer);
            foreach (var mount in Stores.Mounts)
            {
                foreach (var name in await fixture.Names(mount, string.Empty))
                {
                    _ = await Stores.Api(http, address, "DELETE", $"{mount}/metadata/{Escape(name)}");
                }
            }

            await fixture.Set(c["seed"]?.AsObject() ?? []);
            return fixture;
        }

        internal Fixture Fixture()
        {
            var fixture = new Fixture
            {
                Settings = (JsonObject)_settings.DeepClone(),
                OperatorSet = Set,
                RevokeToken = RevokeToken,
                Signins = () => _reviewer.Reviews - _base,
            };
            foreach (var (key, value) in _code)
            {
                fixture.Code[key] = value;
            }

            return fixture;
        }

        public ValueTask DisposeAsync()
        {
            _hangs?.Stop();
            if (_code.TryGetValue("httpClient", out var client))
            {
                ((HttpClient)client).Dispose();
            }

            return ValueTask.CompletedTask;
        }

        private static string Escape(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

        /// <summary>Every name in the folder and below it, as root.</summary>
        private async Task<List<string>> Names(string mount, string folder)
        {
            JsonNode? answer;
            try
            {
                answer = await Stores.Api(_http, _address, "LIST", $"{mount}/metadata/{Escape(folder)}");
            }
            catch (Stores.VaultApiException error) when (error.Status == HttpStatusCode.NotFound)
            {
                // An empty folder.
                return [];
            }

            var names = new List<string>();
            foreach (var key in answer!["data"]!["keys"]!.AsArray().Select(k => (string)k!))
            {
                if (key.EndsWith('/'))
                {
                    names.AddRange(await Names(mount, folder + key));
                }
                else
                {
                    names.Add(folder + key);
                }
            }

            return names;
        }

        private async Task Set(JsonObject values)
        {
            foreach (var (name, value) in values)
            {
                // A key-value store holds fields only, so a case that seeds anything else lists no vault.
                var fields = JsonNode.Parse(Encoding.UTF8.GetString(Cases.BytesOf(value!))) as JsonObject
                    ?? throw new InvalidOperationException($"the seed of {name} is not a JSON object");
                _ = await Stores.Api(_http, _address, "POST", $"{_mount}/data/{Escape(name)}", new JsonObject { ["data"] = fields });
            }
        }

        /// <summary>Revokes every token the kubernetes method gave, as if it had expired.</summary>
        private async Task RevokeToken()
        {
            var accessors = await Stores.Api(_http, _address, "LIST", "auth/token/accessors");
            foreach (var accessor in accessors!["data"]!["keys"]!.AsArray().Select(a => (string)a!))
            {
                var body = new JsonObject { ["accessor"] = accessor };
                var token = await Stores.Api(_http, _address, "POST", "auth/token/lookup-accessor", body);
                if (((string?)token!["data"]!["display_name"])?.StartsWith("kubernetes-", StringComparison.Ordinal) == true)
                {
                    _ = await Stores.Api(_http, _address, "POST", "auth/token/revoke-accessor", new JsonObject { ["accessor"] = accessor });
                }
            }
        }
    }

    /// <summary>A store that answers every call on the mount with an error of its own, and signs in as usual.</summary>
    private sealed class Errors : DelegatingHandler
    {
        private readonly string _path;

        public Errors(string mount)
            : base(new SocketsHttpHandler())
        {
            _path = $"/v1/{mount}/";
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.StartsWith(_path, StringComparison.Ordinal))
            {
                var answer = new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"errors":["internal error SENTINEL-value"]}""", Encoding.UTF8, "application/json"),
                };
                return Task.FromResult(answer);
            }

            return base.SendAsync(request, cancellationToken);
        }
    }
}
