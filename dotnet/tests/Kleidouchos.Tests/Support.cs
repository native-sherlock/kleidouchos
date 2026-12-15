using System.Collections.Concurrent;

namespace Kleidouchos.Tests;

/// <summary>A provider scripted by the test: each call is answered by a function, or fails as unsupported.</summary>
internal sealed class Scripted : IProvider
{
    private int _reads;

    internal Func<string, GetOptions, CancellationToken, Task<Secret>> OnGet { get; set; } =
        (_, _, _) => Task.FromException<Secret>(new KleidouchosException(ErrorKind.NotFound, "none"));

    internal Func<string, CancellationToken, Task<Secret>>? OnPrevious { get; set; }

    internal Func<string, CancellationToken, Task>? OnSet { get; set; }

    internal Func<string, CancellationToken, Task>? OnDelete { get; set; }

    internal ConcurrentQueue<(string Name, GetOptions Options)> Gets { get; } = new();

    /// <summary>How many reads have begun.</summary>
    internal int Reads => Volatile.Read(ref _reads);

    public Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken)
    {
        Gets.Enqueue((name, options));
        Interlocked.Increment(ref _reads);
        return OnGet(name, options, cancellationToken);
    }

    public Task<Secret> GetPreviousAsync(string name, CancellationToken cancellationToken) =>
        OnPrevious is { } previous ? previous(name, cancellationToken) : Unsupported.Call<Secret>("previous");

    public Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken) =>
        OnSet is { } set ? set(name, cancellationToken) : Unsupported.Call("set");

    public Task DeleteAsync(string name, CallOptions options, CancellationToken cancellationToken) =>
        OnDelete is { } delete ? delete(name, cancellationToken) : Unsupported.Call("delete");

    internal static Secret Value(string text) => new(System.Text.Encoding.UTF8.GetBytes(text));
}

internal static class Wait
{
    /// <summary>Waits, in real time, until the condition holds: for a task that runs on a fake clock to reach its next await.</summary>
    internal static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("the condition never held");
            }

            await Task.Delay(2);
        }
    }
}
