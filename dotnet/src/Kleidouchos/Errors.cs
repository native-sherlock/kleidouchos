namespace Kleidouchos;

/// <summary>Tells errors apart without reading their messages.</summary>
public enum ErrorKind
{
    /// <summary>The store has no secret by that name, or the name is not one the store accepts.</summary>
    NotFound,

    /// <summary>The store refused the caller, after one fresh sign-in.</summary>
    Denied,

    /// <summary>
    /// The store could not be reached, or answered with an error of its own, or no credentials were
    /// found to call it with.
    /// </summary>
    Unavailable,

    /// <summary>
    /// <see cref="Secret.Fields"/> was asked of a value that is not a UTF-8 JSON object of strings,
    /// or a set was given a value the store cannot hold.
    /// </summary>
    InvalidValue,

    /// <summary>The provider does not do this call, such as a list on a <c>file</c> store with <c>fileFor</c>.</summary>
    Unsupported,

    /// <summary>The configuration names a provider that is not registered.</summary>
    UnknownProvider,

    /// <summary>The configuration is missing a setting or has a wrong one.</summary>
    InvalidConfig,
}

/// <summary>
/// Every failure kleidouchos reports, but a call that stopped: that ends with an
/// <see cref="OperationCanceledException"/> when the caller cancelled it, and with a
/// <see cref="TimeoutException"/> when it ran out of time. The message and the inner exception never
/// hold a secret's value or a token.
/// </summary>
public sealed class KleidouchosException : Exception
{
    /// <summary>Makes an error. The message must not hold a value or a token.</summary>
    public KleidouchosException(ErrorKind kind, string message)
        : this(kind, message, null)
    {
    }

    /// <summary>
    /// Makes an error that keeps <paramref name="inner"/> as its cause. The cause must not hold a
    /// value or a token either.
    /// </summary>
    public KleidouchosException(ErrorKind kind, string message, Exception? inner)
        : base($"{kind.Id()}: {message}", inner)
    {
        Kind = kind;
    }

    /// <summary>The error's kind.</summary>
    public ErrorKind Kind { get; }
}

internal static class ErrorKinds
{
    /// <summary>The kind's id, such as <c>not_found</c>.</summary>
    internal static string Id(this ErrorKind kind) => kind switch
    {
        ErrorKind.NotFound => "not_found",
        ErrorKind.Denied => "denied",
        ErrorKind.Unavailable => "unavailable",
        ErrorKind.InvalidValue => "invalid_value",
        ErrorKind.Unsupported => "unsupported",
        ErrorKind.UnknownProvider => "unknown_provider",
        ErrorKind.InvalidConfig => "invalid_config",
        _ => "unknown",
    };
}
