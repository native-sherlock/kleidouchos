using System.Collections.Concurrent;

namespace Kleidouchos;

/// <summary>
/// The <c>memory</c> provider, for tests: a map of names to values. The setting <c>values</c>, given in
/// code as an <c>IDictionary&lt;string, byte[]&gt;</c>, is optional: without it, the store is empty. Changes
/// to the map are seen, and so are the store's own changes in the map. A caller that changes the map
/// directly while the store is in use guards it itself, as a <see cref="ConcurrentDictionary{TKey, TValue}"/> does.
/// Its previous value of a name is the value the last set through the store replaced; a delete drops it,
/// a value the map held from the start has none, and a change made to the map directly records none.
/// </summary>
internal sealed class MemoryProvider : IProvider
{
    private readonly IDictionary<string, byte[]> _values;

    // For each name, the value the last set replaced. Changed only with the lock held.
    private readonly Dictionary<string, byte[]> _previous = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    private MemoryProvider(IDictionary<string, byte[]> values)
    {
        _values = values;
    }

    internal static IProvider Create(Config config) =>
        new MemoryProvider(config.GetCode<IDictionary<string, byte[]>>("values") ?? new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal));

    public Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken)
    {
        // This store is reached only through the core, which routes a previous value to GetPreviousAsync.
        byte[]? found;
        lock (_gate)
        {
            _values.TryGetValue(name, out found);
        }

        return found is null
            ? Task.FromException<Secret>(new KleidouchosException(ErrorKind.NotFound, $"no secret \"{name}\""))
            : Task.FromResult(new Secret(found));
    }

    public Task<Secret> GetPreviousAsync(string name, CancellationToken cancellationToken)
    {
        byte[]? found;
        lock (_gate)
        {
            _previous.TryGetValue(name, out found);
        }

        return found is null
            ? Task.FromException<Secret>(new KleidouchosException(ErrorKind.NotFound, $"no previous value of \"{name}\""))
            : Task.FromResult(new Secret(found));
    }

    public Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_values.TryGetValue(name, out var replaced))
            {
                _previous[name] = replaced;
            }
            else
            {
                _previous.Remove(name);
            }

            _values[name] = value.ToArray();
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(string name, CallOptions options, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _previous.Remove(name);
            _values.Remove(name);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CallOptions options, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<string>>([.. _values.Keys]);
        }
    }
}
