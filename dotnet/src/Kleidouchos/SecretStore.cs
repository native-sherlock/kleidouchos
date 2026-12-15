namespace Kleidouchos;

/// <summary>
/// Reads, writes, deletes and lists secrets by name, in the store a configuration names. A call gives
/// up after 10 seconds unless its options set another limit. It ends with an
/// <see cref="OperationCanceledException"/> when the caller cancels it and with a
/// <see cref="TimeoutException"/> when it runs out of time; every other failure is a
/// <see cref="KleidouchosException"/>. An empty name is <see cref="ErrorKind.NotFound"/> without asking
/// the provider.
/// </summary>
public sealed class SecretStore : IProvider
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, Func<Config, IProvider>> Registered = new(StringComparer.Ordinal);

    private readonly IProvider _provider;

    internal SecretStore(IProvider provider, TimeProvider time)
    {
        _provider = provider;
        Time = time;
    }

    internal TimeProvider Time { get; }

    /// <summary>
    /// Adds a provider, so another store can be supported without changing kleidouchos. Registering an id
    /// again replaces its provider, a built-in's too, so a test can put its own in its place.
    /// </summary>
    public static void Register(string id, Func<Config, IProvider> factory)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(factory);
        lock (Gate)
        {
            Registered[id] = factory;
        }
    }

    /// <summary>
    /// Builds the store the configuration's <c>provider</c> names. It makes no network call: a provider that
    /// must load something does it on its first call.
    /// </summary>
    /// <exception cref="KleidouchosException">
    /// <see cref="ErrorKind.InvalidConfig"/> when <c>provider</c> is missing or a setting is wrong,
    /// <see cref="ErrorKind.UnknownProvider"/> when no provider has that id.
    /// </exception>
    public static SecretStore Open(Config config) => Open(config, TimeProvider.System);

    /// <summary>
    /// Wraps <paramref name="store"/> so a read within <paramref name="ttl"/> of an earlier one is served from
    /// memory. A read with <see cref="GetOptions.Fresh"/> skips the cache and refreshes it. Errors are not
    /// kept. A set and a delete pass through and then drop the name, so this process reads back what it wrote:
    /// a read that was under way when one ended does not fill the cache. A list and a read of
    /// <see cref="SecretVersion.Previous"/> pass through.
    /// </summary>
    public static SecretStore Cached(SecretStore store, TimeSpan ttl) => Cached(store, ttl, store?.Time ?? TimeProvider.System);

    /// <summary>
    /// Follows the secret <paramref name="name"/> in <paramref name="store"/>. It reads it at once, then again
    /// every <see cref="WatchOptions.Interval"/> (60 seconds by default), each read fresh, so no cache hides a
    /// change. It gives the current value first, then each value whose bytes differ from the last one it gave.
    /// A secret the store does not hold is given once as null, and the watch goes on. A read that is
    /// <see cref="ErrorKind.Unavailable"/>, or that runs out of time, gives nothing. Any other error is thrown
    /// by the loop, and ends it. Cancelling the token, or leaving the loop, stops it without an error.
    /// </summary>
    public static IAsyncEnumerable<Secret?> Watch(
        SecretStore store,
        string name,
        WatchOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(name);
        return Watching.Run(store, name, options?.Interval ?? TimeSpan.Zero, cancellationToken);
    }

    /// <summary>Reads the secret <paramref name="name"/>.</summary>
    public async Task<Secret> GetAsync(string name, GetOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        options ??= new GetOptions();
        Named(name);
        if (options.Version is not (SecretVersion.Current or SecretVersion.Previous))
        {
            throw new KleidouchosException(ErrorKind.Unsupported, "version must be current or previous");
        }

        return await Within(
            options.Timeout,
            token => options.Version == SecretVersion.Current
                ? _provider.GetAsync(name, options, token)

                // Its own call, never get's: a provider written before previous existed answers unsupported.
                : _provider.GetPreviousAsync(name, token),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads the value the secret <paramref name="name"/> had before its last change.</summary>
    public Task<Secret> GetPreviousAsync(string name, CancellationToken cancellationToken = default) =>
        GetAsync(name, new GetOptions { Version = SecretVersion.Previous }, cancellationToken);

    /// <summary>Stores <paramref name="value"/> under <paramref name="name"/>, creating the secret or replacing its value.</summary>
    public async Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        options ??= new CallOptions();
        Named(name);
        await Within(options.Timeout, token => _provider.SetAsync(name, value, options, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stores <paramref name="fields"/> under <paramref name="name"/> as their JSON object, which <see cref="Secret.Fields"/> reads back.</summary>
    public async Task SetAsync(string name, IReadOnlyDictionary<string, string> fields, CallOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(fields);
        options ??= new CallOptions();
        Named(name);
        await Within(options.Timeout, token => _provider.SetAsync(name, fields, options, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes the secret <paramref name="name"/>. Removing one the store does not hold is not an error.</summary>
    public async Task DeleteAsync(string name, CallOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        options ??= new CallOptions();
        Named(name);
        await Within(options.Timeout, token => _provider.DeleteAsync(name, options, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every name the store holds that begins with <paramref name="prefix"/>, sorted by their UTF-8 bytes.</summary>
    public async Task<IReadOnlyList<string>> ListAsync(string prefix = "", CallOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        options ??= new CallOptions();
        var names = await Within(options.Timeout, token => _provider.ListAsync(prefix, options, token), cancellationToken).ConfigureAwait(false);
        return Utf8Order.Sort(names.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)));
    }

    // The registry first, so a built-in's id can be replaced, then the built-ins.
    internal static SecretStore Open(Config config, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(config);
        var id = config.GetString("provider");
        if (string.IsNullOrEmpty(id))
        {
            throw new KleidouchosException(ErrorKind.InvalidConfig, "missing setting \"provider\"");
        }

        Func<Config, IProvider>? factory;
        lock (Gate)
        {
            Registered.TryGetValue(id, out factory);
        }

        // A factory runs without the lock held.
        factory ??= Builtin(id) ?? throw new KleidouchosException(ErrorKind.UnknownProvider, $"no provider \"{id}\" is registered");
        return new SecretStore(factory(config), time);
    }

    internal static SecretStore Cached(SecretStore store, TimeSpan ttl, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        return new SecretStore(new CachedProvider(store, ttl, time), time);
    }

    private static Func<Config, IProvider>? Builtin(string id) => id switch
    {
        "memory" => MemoryProvider.Create,
        "file" => FileProvider.Create,
        "vault" or "openbao" => VaultProvider.Create,
        _ => null,
    };

    private static void Named(string name)
    {
        if (name.Length == 0)
        {
            throw new KleidouchosException(ErrorKind.NotFound, "a secret's name is empty");
        }
    }

    /// <summary>
    /// Stops the call at its limit or when the caller cancels it. The caller's token only cancels: the limit
    /// stays 10 seconds unless the options set another. A provider that does not heed its token is stopped
    /// too: its call is left to end on its own, and its error, if any, is never seen.
    /// </summary>
    private async Task<T> Within<T>(TimeSpan? limit, Func<CancellationToken, Task<T>> call, CancellationToken caller)
    {
        var span = limit ?? DefaultTimeout;
        ArgumentOutOfRangeException.ThrowIfLessThan(span, TimeSpan.Zero, nameof(limit));
        caller.ThrowIfCancellationRequested();
        using var timer = new CancellationTokenSource(span, Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller, timer.Token);
        var running = call(linked.Token);
        try
        {
            return await running.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested && timer.IsCancellationRequested)
        {
            Abandon(running);
            throw new TimeoutException($"the call ran out of time after {span}");
        }
        catch (OperationCanceledException)
        {
            Abandon(running);
            throw;
        }
    }

    private async Task Within(TimeSpan? limit, Func<CancellationToken, Task> call, CancellationToken caller) =>
        await Within(
            limit,
            async token =>
            {
                await call(token).ConfigureAwait(false);
                return true;
            },
            caller).ConfigureAwait(false);

    // Reads an abandoned call's error, so that nothing is left unobserved.
    private static void Abandon(Task running)
    {
        if (!running.IsCompleted)
        {
            _ = running.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
