namespace Kleidouchos;

/// <summary>The caching wrapper <see cref="SecretStore.Cached(SecretStore, TimeSpan)"/> makes.</summary>
internal sealed class CachedProvider(SecretStore store, TimeSpan ttl, TimeProvider time) : IProvider
{
    private readonly Lock _gate = new();

    // Each name's secret, and when it was read.
    private readonly Dictionary<string, (Secret Secret, long ReadAt)> _entries = new(StringComparer.Ordinal);

    // The sets and deletes that have ended, so a read can tell one ended while it ran.
    private ulong _writes;

    public async Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken)
    {
        ulong started;
        lock (_gate)
        {
            if (!options.Fresh && _entries.TryGetValue(name, out var entry) && time.GetElapsedTime(entry.ReadAt) < ttl)
            {
                return entry.Secret;
            }

            started = _writes;
        }

        var secret = await store.GetAsync(name, options, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            // A set or delete that ended meanwhile may have replaced what this read got.
            if (_writes == started)
            {
                _entries[name] = (secret, time.GetTimestamp());
            }
        }

        return secret;
    }

    public Task<Secret> GetPreviousAsync(string name, CancellationToken cancellationToken) =>
        store.GetPreviousAsync(name, cancellationToken);

    public Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken) =>
        ThenForget(name, store.SetAsync(name, value, options, cancellationToken));

    public Task SetAsync(string name, IReadOnlyDictionary<string, string> fields, CallOptions options, CancellationToken cancellationToken) =>
        ThenForget(name, store.SetAsync(name, fields, options, cancellationToken));

    public Task DeleteAsync(string name, CallOptions options, CancellationToken cancellationToken) =>
        ThenForget(name, store.DeleteAsync(name, options, cancellationToken));

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CallOptions options, CancellationToken cancellationToken) =>
        store.ListAsync(prefix, options, cancellationToken);

    // Counts a set or delete and drops its name when it ends, however it ends: it may have reached the store.
    private async Task ThenForget(string name, Task call)
    {
        try
        {
            await call.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _writes++;
                _entries.Remove(name);
            }
        }
    }
}
