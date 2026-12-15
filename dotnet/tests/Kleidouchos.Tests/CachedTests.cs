using System.Text;
using Microsoft.Extensions.Time.Testing;

namespace Kleidouchos.Tests;

public class CachedTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    private static string Text(Secret secret) => Encoding.UTF8.GetString(secret.Bytes.Span);

    private static (SecretStore Cached, Scripted Provider, FakeTimeProvider Time) Make()
    {
        var time = new FakeTimeProvider();
        var reads = 0;
        var provider = new Scripted
        {
            OnGet = (_, _, _) => Task.FromResult(Scripted.Value("v" + Interlocked.Increment(ref reads))),
            OnPrevious = (_, _) => Task.FromResult(Scripted.Value("old" + Interlocked.Increment(ref reads))),
            OnSet = (_, _) => Task.CompletedTask,
            OnDelete = (_, _) => Task.CompletedTask,
        };
        var cached = SecretStore.Cached(new SecretStore(provider, time), Ttl, time);
        return (cached, provider, time);
    }

    [Fact]
    public async Task AReadWithinTheTtlIsServedFromMemoryAndOnePastItReadsAgain()
    {
        var (cached, provider, time) = Make();

        Assert.Equal("v1", Text(await cached.GetAsync("a")));
        time.Advance(Ttl - TimeSpan.FromMilliseconds(1));
        Assert.Equal("v1", Text(await cached.GetAsync("a")));
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal("v2", Text(await cached.GetAsync("a")));

        Assert.Equal(2, provider.Reads);
    }

    [Fact]
    public async Task AFreshReadPassesThroughAndRefreshesTheEntry()
    {
        var (cached, _, _) = Make();
        await cached.GetAsync("a");

        Assert.Equal("v2", Text(await cached.GetAsync("a", new GetOptions { Fresh = true })));
        Assert.Equal("v2", Text(await cached.GetAsync("a")));
    }

    [Fact]
    public async Task APreviousReadAlwaysReadsTheStoreAndIsNeverKept()
    {
        var (cached, provider, _) = Make();
        var previous = new GetOptions { Version = SecretVersion.Previous };

        Assert.Equal("old1", Text(await cached.GetAsync("a", previous)));
        Assert.Equal("old2", Text(await cached.GetAsync("a", previous)));
        Assert.Equal("v3", Text(await cached.GetAsync("a")));

        Assert.Equal(1, provider.Reads);
    }

    [Fact]
    public async Task ASetOrDeleteDropsTheNameSoTheProcessReadsBackWhatItWrote()
    {
        var (cached, _, _) = Make();
        await cached.GetAsync("a");
        await cached.SetAsync("a", new byte[] { 1 });
        Assert.Equal("v2", Text(await cached.GetAsync("a")));

        await cached.SetAsync("a", new Dictionary<string, string>());
        Assert.Equal("v3", Text(await cached.GetAsync("a")));

        await cached.DeleteAsync("a");
        Assert.Equal("v4", Text(await cached.GetAsync("a")));
    }

    [Fact]
    public async Task AFailedWriteDropsTheNameToo()
    {
        var (cached, provider, _) = Make();
        provider.OnSet = (_, _) => Task.FromException(new KleidouchosException(ErrorKind.Unavailable, "down"));
        await cached.GetAsync("a");

        await Assert.ThrowsAsync<KleidouchosException>(() => cached.SetAsync("a", new byte[] { 1 }));

        Assert.Equal("v2", Text(await cached.GetAsync("a")));
    }

    [Fact]
    public async Task AReadASetOvertookStoresNothing()
    {
        var time = new FakeTimeProvider();
        var release = new TaskCompletionSource();
        var reads = 0;
        var provider = new Scripted
        {
            OnGet = async (_, _, _) =>
            {
                var read = Interlocked.Increment(ref reads);
                if (read == 1)
                {
                    await release.Task;
                    return Scripted.Value("old");
                }

                return Scripted.Value("new");
            },
            OnSet = (_, _) => Task.CompletedTask,
        };
        var cached = SecretStore.Cached(new SecretStore(provider, time), Ttl, time);

        var slow = cached.GetAsync("a");
        await Wait.Until(() => provider.Reads == 1);
        await cached.SetAsync("a", new byte[] { 1 });
        release.SetResult();
        Assert.Equal("old", Text(await slow));

        // Had the slow read kept its value, this would be "old" from the cache.
        Assert.Equal("new", Text(await cached.GetAsync("a")));
    }

    [Fact]
    public async Task AListPassesThroughAndErrorsAreNotKept()
    {
        var (cached, provider, _) = Make();
        var fails = true;
        provider.OnGet = (_, _, _) => fails
            ? Task.FromException<Secret>(new KleidouchosException(ErrorKind.Unavailable, "down"))
            : Task.FromResult(Scripted.Value("v"));

        await Assert.ThrowsAsync<KleidouchosException>(() => cached.GetAsync("a"));
        fails = false;

        Assert.Equal("v", Text(await cached.GetAsync("a")));
        var error = await Assert.ThrowsAsync<KleidouchosException>(() => cached.ListAsync());
        Assert.Equal(ErrorKind.Unsupported, error.Kind);
    }
}
