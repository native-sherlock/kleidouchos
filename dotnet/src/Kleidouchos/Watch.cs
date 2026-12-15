using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Kleidouchos;

internal static class Watching
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The loop of <see cref="SecretStore.Watch"/>. It reads only while its caller waits for the next item,
    /// so no task runs in the background, and leaving the loop leaves nothing running.
    /// </summary>
    internal static async IAsyncEnumerable<Secret?> Run(
        SecretStore store,
        string name,
        TimeSpan interval,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var time = store.Time;
        if (interval <= TimeSpan.Zero)
        {
            interval = DefaultInterval;
        }

        // The last outcome given: a value's bytes, or null for not_found. Before the first, nothing was given.
        var given = false;
        byte[]? last = null;
        long? readEnded = null;
        var fresh = new GetOptions { Fresh = true };
        while (!cancellationToken.IsCancellationRequested)
        {
            if (readEnded is { } ended)
            {
                var wait = interval - time.GetElapsedTime(ended);
                if (wait > TimeSpan.Zero && !await Sleep(wait, time, cancellationToken).ConfigureAwait(false))
                {
                    yield break;
                }
            }

            var (secret, error) = await Read(store, name, fresh, cancellationToken).ConfigureAwait(false);
            readEnded = time.GetTimestamp();
            if (error is not null)
            {
                if (cancellationToken.IsCancellationRequested && error is OperationCanceledException)
                {
                    yield break;
                }

                if (error is TimeoutException or KleidouchosException { Kind: ErrorKind.Unavailable })
                {
                    continue;
                }

                if (error is not KleidouchosException { Kind: ErrorKind.NotFound })
                {
                    ExceptionDispatchInfo.Capture(error).Throw();
                }
            }

            var bytes = secret?.Bytes.ToArray();
            if (!given || !SameOutcome(last, bytes))
            {
                given = true;
                last = bytes;
                yield return secret;
            }
        }
    }

    // A read's secret or its error, since an iterator cannot yield inside a try that catches.
    private static async Task<(Secret? Secret, Exception? Error)> Read(SecretStore store, string name, GetOptions options, CancellationToken cancellationToken)
    {
        try
        {
            return (await store.GetAsync(name, options, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    // False when cancelled while waiting.
    private static async Task<bool> Sleep(TimeSpan wait, TimeProvider time, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static bool SameOutcome(byte[]? a, byte[]? b) =>
        a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
}
