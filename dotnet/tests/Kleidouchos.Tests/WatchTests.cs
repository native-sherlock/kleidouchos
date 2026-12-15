using System.Text;
using Microsoft.Extensions.Time.Testing;

namespace Kleidouchos.Tests;

public class WatchTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private static string? Text(Secret? secret) => secret is null ? null : Encoding.UTF8.GetString(secret.Bytes.Span);

    private static IAsyncEnumerator<Secret?> Watch(Scripted provider, FakeTimeProvider time, TimeSpan interval, CancellationToken token = default) =>
        SecretStore.Watch(new SecretStore(provider, time), "a", new WatchOptions { Interval = interval }, token).GetAsyncEnumerator(token);

    // Moves the fake clock on until the task ends: each step lets the loop reach its next await.
    private static async Task<T> Drive<T>(FakeTimeProvider time, Task<T> task, TimeSpan step)
    {
        for (var i = 0; i < 2000 && !task.IsCompleted; i++)
        {
            await Task.Delay(1);
            time.Advance(step);
        }

        return await task;
    }

    // Lets a loop that waits on the fake clock reach its wait.
    private static Task Settle() => Task.Delay(50);

    [Fact]
    public async Task ItReadsFreshAtOnceThenGivesEachChangeAndNotARewriteOfTheSameValue()
    {
        var time = new FakeTimeProvider();
        var values = new Queue<string>(["one", "one", "two"]);
        var provider = new Scripted { OnGet = (_, _, _) => Task.FromResult(Scripted.Value(values.Dequeue())) };
        await using var events = Watch(provider, time, Interval);

        Assert.True(await events.MoveNextAsync());
        Assert.Equal("one", Text(events.Current));
        Assert.True(provider.Gets.TryPeek(out var first));
        Assert.True(first.Options.Fresh);
        Assert.True(await Drive(time, events.MoveNextAsync().AsTask(), Interval));

        Assert.Equal("two", Text(events.Current));
        Assert.Equal(3, provider.Reads);
    }

    [Fact]
    public async Task TheNextReadStartsAnIntervalAfterTheLastOneEnded()
    {
        var time = new FakeTimeProvider();
        var release = new TaskCompletionSource();
        var reads = 0;
        var provider = new Scripted
        {
            OnGet = async (_, _, _) =>
            {
                switch (Interlocked.Increment(ref reads))
                {
                    case 1:
                        return Scripted.Value("one");
                    case 2:
                        await release.Task;
                        return Scripted.Value("two");
                    default:
                        return Scripted.Value("three");
                }
            },
        };
        await using var events = Watch(provider, time, Interval);
        Assert.True(await events.MoveNextAsync());
        var second = events.MoveNextAsync().AsTask();
        await Settle();
        time.Advance(Interval);
        await Wait.Until(() => provider.Reads == 2);

        // The second read takes five seconds, and ends at 15 seconds.
        time.Advance(TimeSpan.FromSeconds(5));
        release.SetResult();
        Assert.True(await second);
        Assert.Equal("two", Text(events.Current));

        var third = events.MoveNextAsync().AsTask();
        await Settle();
        time.Advance(Interval - TimeSpan.FromMilliseconds(1));
        await Settle();
        Assert.Equal(2, provider.Reads);
        time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.True(await third.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("three", Text(events.Current));
    }

    [Fact]
    public async Task AMissingSecretIsGivenOnceAsNullAndAValueThatComesBackIsAChangeAgain()
    {
        var time = new FakeTimeProvider();
        var script = new Queue<Func<Task<Secret>>>();
        script.Enqueue(() => Task.FromResult(Scripted.Value("one")));
        script.Enqueue(() => Task.FromException<Secret>(new KleidouchosException(ErrorKind.NotFound, "gone")));
        script.Enqueue(() => Task.FromException<Secret>(new KleidouchosException(ErrorKind.NotFound, "gone")));
        script.Enqueue(() => Task.FromResult(Scripted.Value("one")));
        var provider = new Scripted { OnGet = (_, _, _) => script.Dequeue()() };
        await using var events = Watch(provider, time, Interval);

        var seen = new List<string?>();
        for (var i = 0; i < 3; i++)
        {
            Assert.True(await Drive(time, events.MoveNextAsync().AsTask(), Interval));
            seen.Add(Text(events.Current));
        }

        Assert.Equal(["one", null, "one"], seen);
        Assert.Equal(4, provider.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadThatIsUnavailableOrOutOfTimeGivesNothingAndTheNextIntervalReadsAgain(bool outOfTime)
    {
        var time = new FakeTimeProvider();
        var reads = 0;
        var provider = new Scripted
        {
            OnGet = (_, _, _) => Interlocked.Increment(ref reads) switch
            {
                1 when outOfTime => new TaskCompletionSource<Secret>().Task,
                1 => Task.FromException<Secret>(new KleidouchosException(ErrorKind.Unavailable, "down")),
                _ => Task.FromResult(Scripted.Value("v")),
            },
        };
        await using var events = Watch(provider, time, Interval);

        Assert.True(await Drive(time, events.MoveNextAsync().AsTask(), TimeSpan.FromSeconds(1)));

        Assert.Equal("v", Text(events.Current));
        Assert.Equal(2, provider.Reads);
    }

    [Fact]
    public async Task AnyOtherErrorEndsTheWatchWithThatError()
    {
        var time = new FakeTimeProvider();
        var provider = new Scripted { OnGet = (_, _, _) => Task.FromException<Secret>(new KleidouchosException(ErrorKind.Denied, "no")) };
        await using var events = Watch(provider, time, Interval);

        var error = await Assert.ThrowsAsync<KleidouchosException>(async () => await events.MoveNextAsync());

        Assert.Equal(ErrorKind.Denied, error.Kind);
        Assert.False(await events.MoveNextAsync());
        Assert.Equal(1, provider.Reads);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ZeroOrNegativeMeansSixtySeconds(int seconds)
    {
        var time = new FakeTimeProvider();
        var provider = new Scripted { OnGet = (_, _, _) => Task.FromResult(Scripted.Value("v" + Random.Shared.Next())) };
        await using var events = Watch(provider, time, TimeSpan.FromSeconds(seconds));
        Assert.True(await events.MoveNextAsync());
        var next = events.MoveNextAsync().AsTask();
        await Settle();

        time.Advance(TimeSpan.FromSeconds(59));
        await Settle();
        Assert.Equal(1, provider.Reads);
        time.Advance(TimeSpan.FromSeconds(1));

        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, provider.Reads);
    }

    [Fact]
    public async Task CancellingTheTokenEndsTheWatchWithoutAnExceptionWhileItWaits()
    {
        var time = new FakeTimeProvider();
        var provider = new Scripted { OnGet = (_, _, _) => Task.FromResult(Scripted.Value("v")) };
        using var stop = new CancellationTokenSource();
        await using var events = Watch(provider, time, Interval, stop.Token);
        Assert.True(await events.MoveNextAsync());
        var next = events.MoveNextAsync().AsTask();
        await Settle();

        await stop.CancelAsync();

        Assert.False(await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, provider.Reads);
    }

    [Fact]
    public async Task CancellingTheTokenEndsTheWatchWithoutAnExceptionWhileItReads()
    {
        var time = new FakeTimeProvider();
        var provider = new Scripted { OnGet = (_, _, _) => new TaskCompletionSource<Secret>().Task };
        using var stop = new CancellationTokenSource();
        await using var events = Watch(provider, time, Interval, stop.Token);
        var next = events.MoveNextAsync().AsTask();
        await Wait.Until(() => provider.Reads == 1);

        await stop.CancelAsync();

        Assert.False(await next.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task ItReadsOnlyWhileItsCallerWaitsForTheNextItem()
    {
        var time = new FakeTimeProvider();
        var provider = new Scripted { OnGet = (_, _, _) => Task.FromResult(Scripted.Value("v")) };
        var enumerable = SecretStore.Watch(new SecretStore(provider, time), "a", new WatchOptions { Interval = TimeSpan.FromMilliseconds(1) });

        time.Advance(TimeSpan.FromMinutes(5));
        await Settle();

        Assert.Equal(0, provider.Reads);
        await using var events = enumerable.GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(1, provider.Reads);
    }
}
