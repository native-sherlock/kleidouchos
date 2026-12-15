namespace Kleidouchos;

/// <summary>Which of a secret's values a read gives.</summary>
public enum SecretVersion
{
    /// <summary>The value the secret has now.</summary>
    Current,

    /// <summary>
    /// The value the secret had before its last change, so a reader can try the old value while a
    /// rotation hands over to the new one. A secret with no earlier value, or whose earlier value the
    /// store no longer holds, is <see cref="ErrorKind.NotFound"/>. No cache holds it: it always reads
    /// the store.
    /// </summary>
    Previous,
}

/// <summary>The optional settings of one read.</summary>
public sealed record GetOptions
{
    /// <summary>Skips any cache, as after a failed login, to read the current value.</summary>
    public bool Fresh { get; init; }

    /// <summary>Which value to read: the current one, or the one before it.</summary>
    public SecretVersion Version { get; init; }

    /// <summary>
    /// The caller's own limit, in place of the 10 seconds a read gives up after; a read that runs out
    /// of time ends with a <see cref="TimeoutException"/>. Cancelling the token only cancels: it does not
    /// remove the 10 seconds.
    /// </summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>The optional settings of a set, delete or list.</summary>
public sealed record CallOptions
{
    /// <summary>
    /// The caller's own limit, in place of the 10 seconds a call gives up after; a call that runs out
    /// of time ends with a <see cref="TimeoutException"/>.
    /// </summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>The optional settings of a watch.</summary>
public sealed record WatchOptions
{
    /// <summary>How long after one read ends the next begins; zero or less means 60 seconds.</summary>
    public TimeSpan Interval { get; init; }
}
