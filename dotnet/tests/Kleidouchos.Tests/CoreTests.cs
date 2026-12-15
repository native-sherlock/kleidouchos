using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Kleidouchos.Tests;

public class CoreTests
{
    private static readonly TimeSpan TenSeconds = TimeSpan.FromSeconds(10);

    private static SecretStore Over(IProvider provider, FakeTimeProvider? time = null) =>
        new(provider, time ?? new FakeTimeProvider());

    private static Config Memory() => new(new JsonObject { ["provider"] = "memory" });

    [Fact]
    public async Task ARegisteredProviderIsOpenedByItsId()
    {
        var id = "registered-" + Guid.NewGuid();
        SecretStore.Register(id, _ => new Scripted { OnGet = (_, _, _) => Task.FromResult(Scripted.Value("v")) });

        var store = SecretStore.Open(new Config(new JsonObject { ["provider"] = id }));

        Assert.Equal("v", Encoding.UTF8.GetString((await store.GetAsync("a")).Bytes.Span));
    }

    // This replacement still opens memory's store, so tests running alongside see no change.
    [Fact]
    public void RegisteringAnIdAgainReplacesItsProviderABuiltInsToo()
    {
        var opened = false;
        SecretStore.Register("memory", config =>
        {
            opened = true;
            return MemoryProvider.Create(config);
        });

        SecretStore.Open(Memory());

        Assert.True(opened);
    }

    [Theory]
    [InlineData(null, ErrorKind.InvalidConfig)]
    [InlineData("", ErrorKind.InvalidConfig)]
    [InlineData("no-such-store", ErrorKind.UnknownProvider)]
    public void OpenRefusesAMissingOrUnknownProvider(string? provider, ErrorKind kind)
    {
        var settings = new JsonObject { ["provider"] = provider };

        var error = Assert.Throws<KleidouchosException>(() => SecretStore.Open(new Config(settings)));

        Assert.Equal(kind, error.Kind);
    }

    [Fact]
    public void AProviderThatIsNotAStringIsInvalidConfig()
    {
        var error = Assert.Throws<KleidouchosException>(() => SecretStore.Open(new Config(new JsonObject { ["provider"] = 3 })));

        Assert.Equal(ErrorKind.InvalidConfig, error.Kind);
    }

    // A value given in code is cast to one type, so a near miss must fail loudly.
    [Fact]
    public void ACodeOnlySettingGivenWrongIsInvalidConfig()
    {
        var wrongType = Memory().With("values", new Dictionary<string, string>());
        var asData = new Config(new JsonObject { ["provider"] = "memory", ["values"] = new JsonObject() });

        foreach (var config in new[] { wrongType, asData })
        {
            var error = Assert.Throws<KleidouchosException>(() => SecretStore.Open(config));
            Assert.Equal(ErrorKind.InvalidConfig, error.Kind);
        }
    }

    [Fact]
    public void ConfigParseTakesAJsonObjectOnly()
    {
        Assert.Equal("memory", Config.Parse("""{"provider":"memory"}""").GetString("provider"));
        foreach (var text in new[] { "[]", "3", "null", "{", "" })
        {
            var error = Assert.Throws<KleidouchosException>(() => Config.Parse(text));
            Assert.Equal(ErrorKind.InvalidConfig, error.Kind);
        }
    }

    [Fact]
    public void ConfigCopiesItsSettings()
    {
        var settings = new JsonObject { ["provider"] = "memory" };
        var config = new Config(settings);

        settings["provider"] = "other";

        Assert.Equal("memory", config.GetString("provider"));
    }

    [Fact]
    public async Task AStoreIsAProviderSoItCanBeRegisteredAsAnothers()
    {
        var id = "wrapped-" + Guid.NewGuid();
        var inner = SecretStore.Open(Memory());
        SecretStore.Register(id, _ => inner);

        var outer = SecretStore.Open(new Config(new JsonObject { ["provider"] = id }));
        await outer.SetAsync("a", "v"u8.ToArray());

        Assert.Equal("v", Encoding.UTF8.GetString((await inner.GetAsync("a")).Bytes.Span));
    }

    [Fact]
    public async Task AnEmptyNameIsNotFoundWithoutAskingTheProvider()
    {
        var provider = new Scripted { OnSet = (_, _) => Task.CompletedTask, OnDelete = (_, _) => Task.CompletedTask, OnPrevious = (_, _) => Task.FromResult(Scripted.Value("v")) };
        var store = Over(provider);

        var errors = new[]
        {
            await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync(string.Empty)),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync(string.Empty, new GetOptions { Version = SecretVersion.Previous })),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync(string.Empty, new byte[] { 1 })),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync(string.Empty, new Dictionary<string, string>())),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.DeleteAsync(string.Empty)),
        };

        Assert.All(errors, e => Assert.Equal(ErrorKind.NotFound, e.Kind));
        Assert.Equal(0, provider.Reads);
    }

    [Fact]
    public async Task APreviousReadCallsTheProvidersPreviousNeverItsGet()
    {
        var provider = new Scripted { OnPrevious = (_, _) => Task.FromResult(Scripted.Value("old")) };
        var store = Over(provider);

        var secret = await store.GetAsync("a", new GetOptions { Version = SecretVersion.Previous });

        Assert.Equal("old", Encoding.UTF8.GetString(secret.Bytes.Span));
        Assert.Equal(0, provider.Reads);
    }

    [Fact]
    public async Task AProviderWithoutAPreviousValueAnswersUnsupportedNotTheCurrentOne()
    {
        var store = Over(new Scripted { OnGet = (_, _, _) => Task.FromResult(Scripted.Value("current")) });

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a", new GetOptions { Version = SecretVersion.Previous }));

        Assert.Equal(ErrorKind.Unsupported, error.Kind);
    }

    [Fact]
    public async Task AVersionOtherThanCurrentOrPreviousIsUnsupported()
    {
        var store = Over(new Scripted());

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a", new GetOptions { Version = (SecretVersion)7 }));

        Assert.Equal(ErrorKind.Unsupported, error.Kind);
    }

    [Fact]
    public async Task AProviderLeavesOutCallsItCannotDoAndTheyAreUnsupported()
    {
        var store = Over(new Scripted());

        var errors = new[]
        {
            await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("a", new byte[] { 1 })),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("a", new Dictionary<string, string> { ["k"] = "v" })),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.DeleteAsync("a")),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.ListAsync()),
        };

        Assert.All(errors, e => Assert.Equal(ErrorKind.Unsupported, e.Kind));
    }

    [Fact]
    public async Task SettingFieldsGivesAProviderTheirCompactJsonObject()
    {
        byte[]? stored = null;
        var provider = new RecordingSetter(value => stored = value);
        var store = Over(provider);

        await store.SetAsync("a", new Dictionary<string, string> { ["user"] = "app", ["note"] = "é\"" });

        Assert.Equal("{\"user\":\"app\",\"note\":\"é\\\"\"}", Encoding.UTF8.GetString(stored!));
        Assert.Equal(new Dictionary<string, string> { ["user"] = "app", ["note"] = "é\"" }, new Secret(stored!).Fields());
    }

    [Fact]
    public async Task FieldsHoldingTextThatCannotBeStoredAreInvalidValue()
    {
        var store = Over(new RecordingSetter(_ => { }));

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("a", new Dictionary<string, string> { ["k"] = "\ud800" }));

        Assert.Equal(ErrorKind.InvalidValue, error.Kind);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task ListKeepsNamesThatBeginWithThePrefixExactlyAndSortsThemByUtf8Bytes()
    {
        var store = Over(new Lister("b/2", "App/x", "app/y", "app/\uff5e", "app/\U0001F511", "app/a"));

        var names = await store.ListAsync("app/");

        // U+FF5E is a single UTF-16 unit above the surrogates, U+1F511 a pair: by code point, U+FF5E first.
        Assert.Equal(["app/a", "app/y", "app/\uff5e", "app/\U0001F511"], names);
    }

    [Fact]
    public async Task AReadTheStoreNeverAnswersStopsAfterTenSeconds()
    {
        var time = new FakeTimeProvider();
        var store = Over(new Scripted { OnGet = (_, _, token) => Task.Delay(Timeout.Infinite, token).ContinueWith<Secret>(_ => throw new InvalidOperationException(), TaskScheduler.Default) }, time);

        var read = store.GetAsync("a");
        time.Advance(TenSeconds - TimeSpan.FromMilliseconds(1));
        Assert.False(read.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(1));

        await Assert.ThrowsAsync<TimeoutException>(() => read);
    }

    [Fact]
    public async Task ACallersOwnLimitReplacesTheTenSeconds()
    {
        var time = new FakeTimeProvider();
        var store = Over(new Scripted { OnGet = (_, _, _) => new TaskCompletionSource<Secret>().Task }, time);

        var read = store.GetAsync("a", new GetOptions { Timeout = TimeSpan.FromMilliseconds(500) });
        time.Advance(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAsync<TimeoutException>(() => read);
    }

    [Fact]
    public async Task ATokenThatOnlyCancelsDoesNotRemoveTheTenSeconds()
    {
        var time = new FakeTimeProvider();
        var store = Over(new Scripted { OnGet = (_, _, _) => new TaskCompletionSource<Secret>().Task }, time);
        using var idle = new CancellationTokenSource();

        var read = store.GetAsync("a", cancellationToken: idle.Token);
        time.Advance(TenSeconds);

        await Assert.ThrowsAsync<TimeoutException>(() => read);
    }

    [Fact]
    public async Task ACancelledCallerStopsTheReadWithACancellationNotATimeout()
    {
        var store = Over(new Scripted { OnGet = (_, _, _) => new TaskCompletionSource<Secret>().Task });
        using var cancel = new CancellationTokenSource();

        var read = store.GetAsync("a", cancellationToken: cancel.Token);
        await cancel.CancelAsync();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.IsNotType<TimeoutException>(error);
    }

    [Fact]
    public async Task ATokenCancelledBeforeTheCallStopsItWithoutAskingTheProvider()
    {
        var provider = new Scripted();
        var store = Over(provider);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.GetAsync("a", cancellationToken: cancel.Token));

        Assert.Equal(0, provider.Reads);
    }

    [Fact]
    public async Task EveryCallStopsAtItsLimit()
    {
        var time = new FakeTimeProvider();
        var store = Over(new NeverAnswers(), time);
        var limit = new CallOptions { Timeout = TimeSpan.FromMilliseconds(500) };

        var calls = new Task[]
        {
            store.GetAsync("a", new GetOptions { Version = SecretVersion.Previous, Timeout = limit.Timeout }),
            store.SetAsync("a", new byte[] { 1 }, limit),
            store.SetAsync("a", new Dictionary<string, string>(), limit),
            store.DeleteAsync("a", limit),
            store.ListAsync(string.Empty, limit),
        };
        time.Advance(TimeSpan.FromMilliseconds(500));

        foreach (var call in calls)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        }
    }

    [Fact]
    public async Task ANegativeLimitIsRefusedAndZeroIsAlreadyOutOfTime()
    {
        var store = Over(new Scripted { OnGet = (_, _, _) => new TaskCompletionSource<Secret>().Task });

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.GetAsync("a", new GetOptions { Timeout = TimeSpan.FromMilliseconds(-5) }));
        await Assert.ThrowsAsync<TimeoutException>(() => store.GetAsync("a", new GetOptions { Timeout = TimeSpan.Zero }));
    }

    [Fact]
    public async Task AProviderThatFailsAfterTheCallWasStoppedLeavesNothingUnobserved()
    {
        var time = new FakeTimeProvider();
        var failing = new TaskCompletionSource<Secret>();
        var store = Over(new Scripted { OnGet = (_, _, _) => failing.Task }, time);

        var read = store.GetAsync("a");
        time.Advance(TenSeconds);
        await Assert.ThrowsAsync<TimeoutException>(() => read);
        failing.SetException(new InvalidOperationException("late"));

        await Wait.Until(() => failing.Task.IsFaulted);
    }

    [Fact]
    public void ASecretShowsNoValue()
    {
        var secret = new Secret(Encoding.UTF8.GetBytes("""{"password":"SENTINEL-value"}"""));

        Assert.DoesNotContain("SENTINEL", secret.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("SENTINEL", $"{secret}", StringComparison.Ordinal);
        Assert.Equal($"Secret({secret.Bytes.Length} bytes)", secret.ToString());
    }

    [Fact]
    public void ASecretCopiesItsBytes()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var secret = new Secret(bytes);

        bytes[0] = 9;

        Assert.Equal(new byte[] { 1, 2, 3 }, secret.Bytes.ToArray());
    }

    [Theory]
    [InlineData("""{"a":"1","a":"2"}""", "2")]
    public void AKeyGivenTwiceKeepsItsLastValue(string json, string last)
    {
        var fields = new Secret(Encoding.UTF8.GetBytes(json)).Fields();

        Assert.Equal(last, Assert.Single(fields).Value);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"a":1}""")]
    [InlineData("""{"a":null}""")]
    [InlineData("""{"a":{"b":"c"}}""")]
    [InlineData("""{"a":"b"} x""")]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("\"\\ud800\"")]
    public void FieldsOfAValueThatIsNotAnObjectOfStringsAreInvalidValueWithNoCause(string text)
    {
        var error = Assert.Throws<KleidouchosException>(() => new Secret(Encoding.UTF8.GetBytes(text)).Fields());

        Assert.Equal(ErrorKind.InvalidValue, error.Kind);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(text.Length > 0 ? text : "\0", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void FieldsOfBytesThatAreNotUtf8AreInvalidValue()
    {
        var error = Assert.Throws<KleidouchosException>(() => new Secret(new byte[] { 0x7b, 0x22, 0xff, 0x22, 0x7d }).Fields());

        Assert.Equal(ErrorKind.InvalidValue, error.Kind);
    }

    [Fact]
    public async Task AMemorySetOfANameTheMapNoLongerHoldsClearsItsPreviousValue()
    {
        var values = new ConcurrentDictionary<string, byte[]>();
        var store = SecretStore.Open(Memory().With("values", values));
        await store.SetAsync("a", "one"u8.ToArray());
        await store.SetAsync("a", "two"u8.ToArray());
        Assert.Equal("one", Encoding.UTF8.GetString((await store.GetPreviousAsync("a")).Bytes.Span));

        values.TryRemove("a", out _);
        await store.SetAsync("a", "three"u8.ToArray());

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetPreviousAsync("a"));
        Assert.Equal(ErrorKind.NotFound, error.Kind);
    }

    [Fact]
    public async Task AMemoryStoreSeesChangesToItsMapAndTheMapSeesTheStoresChanges()
    {
        var values = new ConcurrentDictionary<string, byte[]>();
        var store = SecretStore.Open(Memory().With("values", values));

        values["a"] = "direct"u8.ToArray();
        await store.SetAsync("b", "through"u8.ToArray());

        Assert.Equal("direct", Encoding.UTF8.GetString((await store.GetAsync("a")).Bytes.Span));
        Assert.Equal("through", Encoding.UTF8.GetString(values["b"]));
        Assert.Equal(["a", "b"], await store.ListAsync());
    }

    [Fact]
    public async Task AMemoryStoreWithNoValuesIsEmpty()
    {
        var store = SecretStore.Open(Memory());

        Assert.Empty(await store.ListAsync());
        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));
        Assert.Equal(ErrorKind.NotFound, error.Kind);
    }

    [Fact]
    public void TheCorePackageNeedsNoPackage()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "src", "Kleidouchos", "Kleidouchos.csproj")))
        {
            folder = folder.Parent;
        }

        Assert.NotNull(folder);
        var project = File.ReadAllText(Path.Combine(folder.FullName, "src", "Kleidouchos", "Kleidouchos.csproj"));
        Assert.DoesNotContain("PackageReference", project, StringComparison.Ordinal);
        Assert.DoesNotContain("ProjectReference", project, StringComparison.Ordinal);
    }

    private sealed class RecordingSetter(Action<byte[]> record) : IProvider
    {
        public Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken) =>
            Task.FromException<Secret>(new KleidouchosException(ErrorKind.NotFound, "none"));

        public Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken)
        {
            record(value.ToArray());
            return Task.CompletedTask;
        }
    }

    private sealed class Lister(params string[] names) : IProvider
    {
        public Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken) =>
            Task.FromException<Secret>(new KleidouchosException(ErrorKind.NotFound, "none"));

        public Task<IReadOnlyList<string>> ListAsync(string prefix, CallOptions options, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>(names);
    }

    private sealed class NeverAnswers : IProvider
    {
        public Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken) => Never<Secret>();

        public Task<Secret> GetPreviousAsync(string name, CancellationToken cancellationToken) => Never<Secret>();

        public Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken) => Never<bool>();

        public Task SetAsync(string name, IReadOnlyDictionary<string, string> fields, CallOptions options, CancellationToken cancellationToken) => Never<bool>();

        public Task DeleteAsync(string name, CallOptions options, CancellationToken cancellationToken) => Never<bool>();

        public Task<IReadOnlyList<string>> ListAsync(string prefix, CallOptions options, CancellationToken cancellationToken) => Never<IReadOnlyList<string>>();

        private static Task<T> Never<T>() => new TaskCompletionSource<T>().Task;
    }
}
