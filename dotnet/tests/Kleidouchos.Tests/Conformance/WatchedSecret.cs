using System.Text.Json.Nodes;

namespace Kleidouchos.Tests.Conformance;

/// <summary>The case's one watch, and the read of its next event, which a <c>none</c> step leaves pending.</summary>
internal sealed class WatchedSecret : IAsyncDisposable
{
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _stop = new();
    private IAsyncEnumerator<Secret?>? _events;
    private Task<bool>? _pending;

    public void Start(SecretStore store, string name, TimeSpan interval)
    {
        _events = SecretStore.Watch(store, name, new WatchOptions { Interval = interval }, _stop.Token).GetAsyncEnumerator();
    }

    public async Task Next(JsonObject expect, TimeSpan within)
    {
        var events = _events ?? throw new InvalidOperationException("no watch has started");
        var task = _pending ??= events.MoveNextAsync().AsTask();
        bool moved;
        try
        {
            moved = await task.WaitAsync(within);
        }
        catch (TimeoutException) when (!task.IsCompleted)
        {
            Assert.True(expect["none"] is not null, $"no event within {within}");
            return;
        }
        catch (KleidouchosException error)
        {
            _pending = null;
            Runner.AssertNoSecret(error);
            Assert.Equal((string?)expect["ended"], error.Kind.Id());
            Assert.False(await events.MoveNextAsync().AsTask().WaitAsync(OneSecond), "the watch went on after its error");
            return;
        }

        _pending = null;
        Assert.False(expect["none"] is not null, "the watch gave an event");
        Assert.True(moved, "the watch ended");
        Assert.False(expect.ContainsKey("ended"), "the watch should have ended");
        var secret = events.Current;
        if (expect.ContainsKey("error"))
        {
            // not_found, which the watch gives as null.
            Assert.Null(secret);
        }
        else
        {
            Assert.NotNull(secret);
            Runner.CheckSecret(secret, expect);
        }
    }

    /// <summary>Stops the watch as its caller would, by cancelling its token, and checks that it ends without an error within one second.</summary>
    public async Task Stop()
    {
        var events = _events ?? throw new InvalidOperationException("no watch has started");
        await _stop.CancelAsync();
        var task = _pending ?? events.MoveNextAsync().AsTask();
        _pending = null;
        if (await task.WaitAsync(OneSecond))
        {
            // An event that came in the same instant: the watch still ends at the next call.
            Assert.False(await events.MoveNextAsync().AsTask().WaitAsync(OneSecond), "the watch did not end");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_pending is not null)
        {
            try
            {
                await _pending.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
                // Whatever the pending read ended with, the case is over.
            }
        }

        if (_events is not null)
        {
            await _events.DisposeAsync();
        }

        _stop.Dispose();
    }
}
