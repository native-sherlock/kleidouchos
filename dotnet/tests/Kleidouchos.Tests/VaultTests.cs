using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Kleidouchos.Tests;

public sealed class VaultTests : IDisposable
{
    private const string Answer = """{"data":{"data":{"password":"p"},"metadata":{"version":1}}}""";

    private readonly string _tmp = Directory.CreateTempSubdirectory("kleidouchos-vault-").FullName;
    private readonly FakeVault _vault = new();

    private string TokenFile => Path.Join(_tmp, "token");

    public void Dispose()
    {
        _vault.Dispose();
        Directory.Delete(_tmp, recursive: true);
    }

    private Config Settings(string method = "kubernetes", string address = "http://vault.example", string? mount = null)
    {
        File.WriteAllText(TokenFile, method == "token" ? "SENTINEL-token-file\n" : "jwt");
        var auth = new JsonObject { ["method"] = method, ["tokenFile"] = TokenFile };
        if (method == "kubernetes")
        {
            auth["role"] = "myapp";
        }

        var settings = new JsonObject { ["provider"] = "vault", ["address"] = address, ["auth"] = auth };
        if (mount is not null)
        {
            settings["mount"] = mount;
        }

        return new Config(settings).With("httpClient", new HttpClient(_vault) { Timeout = Timeout.InfiniteTimeSpan });
    }

    private static string Answer8(string letter, int length) =>
        "{\"data\":{\"data\":{\"k\":\"" + new string(letter[0], length) + "\"},\"metadata\":{\"version\":1}}}";

    private SecretStore Open(Config? config = null, FakeTimeProvider? time = null) =>
        new(VaultProvider.Create(config ?? Settings()), time ?? new FakeTimeProvider());

    [Fact]
    public async Task VaultAndOpenbaoOpenTheSameProvider()
    {
        _vault.Data = _ => (HttpStatusCode.OK, Answer);

        foreach (var id in new[] { "vault", "openbao" })
        {
            var settings = new JsonObject { ["provider"] = id, ["address"] = "http://vault.example", ["auth"] = new JsonObject { ["method"] = "token", ["tokenFile"] = TokenFile } };
            File.WriteAllText(TokenFile, "t");
            var store = SecretStore.Open(new Config(settings).With("httpClient", new HttpClient(_vault)));

            Assert.Equal("p", (await store.GetAsync("a")).Fields()["password"]);
        }
    }

    [Fact]
    public async Task KubernetesSignsInWithItsRoleAndJwtThenSendsTheTokenItWasGiven()
    {
        _vault.Data = _ => (HttpStatusCode.OK, Answer);
        var store = Open();

        _ = await store.GetAsync("a");

        var login = _vault.Requests.First();
        Assert.Equal(("POST", "/v1/auth/kubernetes/login"), (login.Method, login.Path));
        Assert.Equal("""{"role":"myapp","jwt":"jwt"}""", login.Body);
        Assert.Null(login.Token);
        var read = _vault.Requests.Last();
        Assert.Equal(("GET", "/v1/secret/data/a", "SENTINEL-token-1"), (read.Method, read.Path, read.Token));
    }

    [Fact]
    public async Task ATokenMethodSendsTheTokenFileAsItIsAndReadsItAtEachSignIn()
    {
        var tokens = new List<string?>();
        _vault.Data = request =>
        {
            tokens.Add(request.Token);

            // The first token is refused; the file is read again for the fresh sign-in.
            File.WriteAllText(TokenFile, "second");
            return request.Token == "second" ? (HttpStatusCode.OK, Answer) : (HttpStatusCode.Forbidden, "{}");
        };
        var store = Open(Settings("token"));

        Assert.Equal("p", (await store.GetAsync("a")).Fields()["password"]);
        Assert.Equal(["SENTINEL-token-file", "second"], tokens);
        Assert.DoesNotContain(_vault.Requests, r => r.Path.Contains("/auth/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATokenTheStoreRefusesSignsInOnceMoreAndARefusalAfterThatIsDenied()
    {
        _vault.Data = _ => (HttpStatusCode.Forbidden, "{}");
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.Denied, error.Kind);
        Assert.Equal(2, _vault.Logins);
        Assert.Equal(2, _vault.Requests.Count(r => r.Path.EndsWith("/data/a", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, ErrorKind.Denied)]
    [InlineData(HttpStatusCode.Forbidden, ErrorKind.Denied)]
    [InlineData(HttpStatusCode.InternalServerError, ErrorKind.Unavailable)]
    public async Task AFailedSignInIsDeniedOrUnavailableByItsStatus(HttpStatusCode status, ErrorKind kind)
    {
        _vault.Login = () => (status, "{}");
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(kind, error.Kind);
    }

    [Fact]
    public async Task ASignInThatGivesNoTokenIsUnavailable()
    {
        _vault.Login = () => (HttpStatusCode.OK, """{"auth":{}}""");
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
    }

    [Fact]
    public async Task ATokenFileThatCannotBeReadOrIsEmptyIsInvalidConfig()
    {
        var store = Open(Settings("token"));
        File.Delete(TokenFile);
        var missing = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));
        await File.WriteAllTextAsync(TokenFile, "  \n");
        var empty = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.InvalidConfig, missing.Kind);
        Assert.Equal(ErrorKind.InvalidConfig, empty.Kind);
        Assert.Empty(_vault.Requests);
    }

    [Fact]
    public async Task ConcurrentCallsShareOneSignInAndEachKeepsItsOwnLimit()
    {
        var gate = new TaskCompletionSource();
        _vault.LoginGate = gate.Task;
        _vault.Data = _ => (HttpStatusCode.OK, Answer);
        var time = new FakeTimeProvider();
        var store = Open(time: time);

        var shared = store.GetAsync("a");
        await Wait.Until(() => _vault.Logins == 1);
        var limited = store.GetAsync("a", new GetOptions { Timeout = TimeSpan.FromMilliseconds(500) });
        var other = store.GetAsync("b");
        time.Advance(TimeSpan.FromMilliseconds(500));

        // The call that gave up while it waited for the sign-in does not fail the others.
        await Assert.ThrowsAsync<TimeoutException>(() => limited);
        gate.SetResult();
        Assert.Equal("p", (await shared).Fields()["password"]);
        Assert.Equal("p", (await other).Fields()["password"]);
        Assert.Equal(1, _vault.Logins);
    }

    [Fact]
    public async Task ACallStoppedMidSignInFailsNoOtherAndTheNextOneSignsInItself()
    {
        _vault.Data = _ => (HttpStatusCode.OK, Answer);
        var gate = new TaskCompletionSource();
        _vault.LoginGate = gate.Task;
        var store = Open();
        using var cancel = new CancellationTokenSource();

        var stopped = store.GetAsync("a", cancellationToken: cancel.Token);
        await Wait.Until(() => _vault.Logins == 1);
        var waiting = store.GetAsync("a");

        // The next sign-in waits for nothing.
        _vault.LoginGate = null;
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);

        Assert.Equal("p", (await waiting).Fields()["password"]);
        Assert.Equal(2, _vault.Logins);
        gate.SetResult();
    }

    [Fact]
    public async Task ASuppliedClientWhoseOwnTimeLimitFiresIsUnavailableNotACancellation()
    {
        _vault.Data = _ => (HttpStatusCode.OK, Answer);
        _vault.Delay = TimeSpan.FromSeconds(30);
        var config = Settings().With("httpClient", new HttpClient(_vault) { Timeout = TimeSpan.FromMilliseconds(100) });
        var store = Open(config, new FakeTimeProvider());

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
    }

    [Fact]
    public async Task AnAnswerOver8MiBIsUnavailable()
    {
        var within = Answer8("x", 8 * 1024 * 1024 - 100);
        _vault.Data = _ => (HttpStatusCode.OK, within);
        var store = Open();
        Assert.Equal(8 * 1024 * 1024 - 100, (await store.GetAsync("a")).Fields()["k"].Length);

        var over = Answer8("x", 8 * 1024 * 1024);
        _vault.Data = _ => (HttpStatusCode.OK, over);
        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
    }

    [Theory]
    [InlineData("""{"data":{"data":{"a":"b"},"metadata":{}}}""")]
    [InlineData("""{"data":{"data":{"a":"b"}}}""")]
    [InlineData("""{"data":{"data":{"a":"b"},"metadata":{"version":0}}}""")]
    [InlineData("""{"data":{"data":{"a":"b"},"metadata":{"version":-1}}}""")]
    [InlineData("""{"data":{"data":{"a":"b"},"metadata":{"version":"3"}}}""")]
    [InlineData("""{"data":{"data":{"a":"b"},"metadata":{"version":2.5}}}""")]
    [InlineData("""{"data":{"data":{"a":"b"},"metadata":{"version":true}}}""")]
    [InlineData("""not json""")]
    public async Task APreviousReadWhoseCurrentAnswerHasNoUsableVersionIsUnavailable(string answer)
    {
        _vault.Data = _ => (HttpStatusCode.OK, answer);
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetPreviousAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
        Assert.DoesNotContain("not json", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task APreviousReadReadsTheVersionBeforeTheCurrentOne()
    {
        _vault.Data = request => request.Query == "?version=2"
            ? (HttpStatusCode.OK, """{"data":{"data":{"password":"old"},"metadata":{"version":2}}}""")
            : (HttpStatusCode.OK, """{"data":{"data":{"password":"new"},"metadata":{"version":3}}}""");
        var store = Open();

        Assert.Equal("old", (await store.GetPreviousAsync("a")).Fields()["password"]);
    }

    [Fact]
    public async Task NoPreviousValueIsNotFoundAtVersionOneAndWhenTheVersionIsGone()
    {
        string Current(int version) => """{"data":{"data":{"a":"b"},"metadata":{"version":""" + version.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}}";
        _vault.Data = request => request.Query == "?version=1"
            ? (HttpStatusCode.NotFound, "{}")
            : (HttpStatusCode.OK, Current(request.Path.EndsWith("/one", StringComparison.Ordinal) ? 1 : 2));
        var store = Open();

        var first = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetPreviousAsync("one"));
        var destroyed = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetPreviousAsync("two"));

        Assert.Equal(ErrorKind.NotFound, first.Kind);
        Assert.Equal(ErrorKind.NotFound, destroyed.Kind);
    }

    [Fact]
    public async Task ADeletedCurrentVersionIsNotFoundAndAnAnswerOfAnotherShapeIsUnavailable()
    {
        var store = Open();
        _vault.Data = _ => (HttpStatusCode.OK, """{"data":{"data":null,"metadata":{"version":2,"deletion_time":"x"}}}""");
        var deleted = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));
        _vault.Data = _ => (HttpStatusCode.OK, """{"data":["password"]}""");
        var v1 = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.NotFound, deleted.Kind);
        Assert.Equal(ErrorKind.Unavailable, v1.Kind);
    }

    [Fact]
    public async Task ANameKeepsItsQuestionMarkHashAndPercentSignEncodedInTheRequest()
    {
        _vault.Data = _ => (HttpStatusCode.OK, Answer);
        var store = Open();

        _ = await store.GetAsync("a?b#c%d/e f");

        Assert.Equal("/v1/secret/data/a%3Fb%23c%25d/e%20f", _vault.Requests.Last().Path);
        Assert.Equal(string.Empty, _vault.Requests.Last().Query);
    }

    [Theory]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("a/../b")]
    [InlineData("/a")]
    [InlineData("a/")]
    public async Task ANameWithAnEmptyOrDotPartIsNotFoundForEveryCallAndAsksNothing(string name)
    {
        var store = Open();

        var errors = new[]
        {
            await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync(name)),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.GetPreviousAsync(name)),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync(name, """{"a":"b"}"""u8.ToArray())),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.DeleteAsync(name)),
        };

        Assert.All(errors, e => Assert.Equal(ErrorKind.NotFound, e.Kind));
        Assert.Empty(_vault.Requests);
    }

    [Fact]
    public async Task ASetOfBytesThatAreNotAnObjectOfStringsIsInvalidValueBeforeAnyRequest()
    {
        var store = Open();

        foreach (var value in new[] { "[]", """{"a":1}""", "plain", string.Empty })
        {
            var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("a", Encoding.UTF8.GetBytes(value)));
            Assert.Equal(ErrorKind.InvalidValue, error.Kind);
        }

        Assert.Empty(_vault.Requests);
    }

    [Fact]
    public async Task ASetPostsTheFieldsAndADeleteRemovesEveryVersionAt404ItIsDone()
    {
        _vault.Data = request => request.Method == "DELETE" ? (HttpStatusCode.NotFound, "{}") : (HttpStatusCode.NoContent, string.Empty);
        var store = Open();

        await store.SetAsync("a/b", new Dictionary<string, string> { ["k"] = "v" });
        await store.DeleteAsync("a/b");

        var set = _vault.Requests.Single(r => r.Method == "POST" && r.Path.Contains("/data/", StringComparison.Ordinal));
        Assert.Equal("/v1/secret/data/a/b", set.Path);
        Assert.Equal("""{"data":{"k":"v"}}""", set.Body);
        Assert.Equal("/v1/secret/metadata/a/b", _vault.Requests.Single(r => r.Method == "DELETE").Path);
    }

    [Fact]
    public async Task AListWalksFolderByFolderAndOnlyDescendsIntoFoldersThatCanHoldAMatch()
    {
        _vault.Data = request => request.Path switch
        {
            "/v1/secret/metadata/a/b/" => (HttpStatusCode.OK, """{"data":{"keys":["c/","cx","z/","y"]}}"""),
            "/v1/secret/metadata/a/b/c/" => (HttpStatusCode.OK, """{"data":{"keys":["d","e/"]}}"""),
            "/v1/secret/metadata/a/b/c/e/" => (HttpStatusCode.NotFound, "{}"),
            _ => (HttpStatusCode.InternalServerError, "{}"),
        };
        var store = Open();

        var names = await store.ListAsync("a/b/c");

        Assert.Equal(["a/b/c/d", "a/b/cx"], names);
        Assert.Equal(
            ["/v1/secret/metadata/a/b/", "/v1/secret/metadata/a/b/c/", "/v1/secret/metadata/a/b/c/e/"],
            _vault.Requests.Where(r => r.Method == "LIST").Select(r => r.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AFolderWithAnEmptyOrDotPartInAPrefixGivesAnEmptyListWithoutAsking()
    {
        var store = Open();

        Assert.Empty(await store.ListAsync("a//b/c"));
        Assert.Empty(await store.ListAsync("a/../b/c"));
        Assert.DoesNotContain(_vault.Requests, r => r.Method == "LIST");
    }

    [Fact]
    public async Task AMountOtherThanTheDefaultAndAnAddressWithAPathAreUsedAsGiven()
    {
        _vault.Data = _ => (HttpStatusCode.OK, Answer);
        var store = Open(Settings(address: "http://vault.example/prefix//", mount: "/kv v2/team/"));

        _ = await store.GetAsync("a");

        Assert.Equal("/prefix/v1/kv%20v2/team/data/a", _vault.Requests.Last().Path);
    }

    [Theory]
    [InlineData("address", "")]
    [InlineData("address", "vault.example")]
    [InlineData("address", "file:///tmp")]
    [InlineData("address", "http://vault.example?")]
    [InlineData("address", "http://vault.example#")]
    [InlineData("mount", "a//b")]
    [InlineData("mount", "a/./b")]
    [InlineData("mount", "100%")]
    public void ASettingThatIsWrongIsInvalidConfig(string key, string value)
    {
        var settings = new JsonObject
        {
            ["provider"] = "vault",
            ["address"] = "http://vault.example",
            ["auth"] = new JsonObject { ["method"] = "token", ["tokenFile"] = "/x" },
        };
        settings[key] = value;

        var error = Assert.Throws<KleidouchosException>(() => SecretStore.Open(new Config(settings)));

        Assert.Equal(ErrorKind.InvalidConfig, error.Kind);
    }

    [Fact]
    public void AnHttpClientThatIsNotOneAndAnAuthThatIsNotAnObjectAreInvalidConfig()
    {
        var wrong = new Config(new JsonObject { ["provider"] = "vault", ["address"] = "http://v", ["auth"] = new JsonObject { ["method"] = "token", ["tokenFile"] = "/x" } })
            .With("httpClient", new object());
        var asData = new Config(new JsonObject { ["provider"] = "vault", ["address"] = "http://v", ["auth"] = new JsonObject { ["method"] = "token", ["tokenFile"] = "/x" }, ["httpClient"] = "x" });
        var auth = new Config(new JsonObject { ["provider"] = "vault", ["address"] = "http://v", ["auth"] = "token" });

        foreach (var config in new[] { wrong, asData, auth })
        {
            var error = Assert.Throws<KleidouchosException>(() => SecretStore.Open(config));
            Assert.Equal(ErrorKind.InvalidConfig, error.Kind);
        }
    }

    [Fact]
    public async Task ANetworkFailureIsUnavailableAndHoldsNeitherTheTokenNorAValue()
    {
        _vault.Data = _ => throw new HttpRequestException("connection refused");
        var store = Open();

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
        Assert.DoesNotContain("SENTINEL", error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>A stand-in for Vault's HTTP API: answers sign-ins with tokens of its own and the rest as the test says.</summary>
    private sealed class FakeVault : HttpMessageHandler
    {
        private int _logins;

        internal ConcurrentQueue<Seen> Requests { get; } = new();

        internal int Logins => Volatile.Read(ref _logins);

        internal Func<Seen, (HttpStatusCode Status, string Body)> Data { get; set; } = _ => (HttpStatusCode.NotFound, "{}");

        internal Func<(HttpStatusCode Status, string Body)>? Login { get; set; }

        internal Task? LoginGate { get; set; }

        internal TimeSpan Delay { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var seen = new Seen(
                request.Method.Method,
                request.RequestUri!.AbsolutePath,
                request.RequestUri.Query,
                request.Headers.TryGetValues("X-Vault-Token", out var values) ? values.Single() : null,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Enqueue(seen);
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            if (seen.Path.EndsWith("/login", StringComparison.Ordinal))
            {
                var number = Interlocked.Increment(ref _logins);
                if (LoginGate is { } gate)
                {
                    await gate.WaitAsync(cancellationToken);
                }

                var (status, body) = Login?.Invoke() ?? (HttpStatusCode.OK, $$$"""{"auth":{"client_token":"SENTINEL-token-{{{number}}}"}}""");
                return Reply(status, body);
            }

            var (dataStatus, dataBody) = Data(seen);
            return Reply(dataStatus, dataBody);
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    internal sealed record Seen(string Method, string Path, string Query, string? Token, string? Body);
}
