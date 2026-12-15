using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Kleidouchos;

/// <summary>
/// What a provider implements, and what <see cref="SecretStore"/> is. Only <see cref="GetAsync"/> is
/// required: a provider that cannot do another call leaves it out, and its default body answers
/// <see cref="ErrorKind.Unsupported"/>. Every call takes the token that stops it: a provider must let an
/// <see cref="OperationCanceledException"/> through when its token is cancelled, never turn it into an
/// error of its own.
/// </summary>
public interface IProvider
{
    /// <summary>
    /// Reads the secret <paramref name="name"/>. The store <see cref="SecretStore.Open"/> returns never asks
    /// a provider for <see cref="SecretVersion.Previous"/> here: it calls <see cref="GetPreviousAsync"/> instead.
    /// </summary>
    Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken);

    /// <summary>Reads the value the secret <paramref name="name"/> had before its last change.</summary>
    Task<Secret> GetPreviousAsync(string name, CancellationToken cancellationToken) =>
        Unsupported.Call<Secret>("previous");

    /// <summary>Stores <paramref name="value"/> under <paramref name="name"/>, creating the secret or replacing its value.</summary>
    Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken) =>
        Unsupported.Call("set");

    /// <summary>
    /// Stores <paramref name="fields"/> under <paramref name="name"/> as their JSON object, which
    /// <see cref="Secret.Fields"/> reads back. By default, a <see cref="SetAsync(string, ReadOnlyMemory{byte}, CallOptions, CancellationToken)"/>
    /// of that JSON.
    /// </summary>
    Task SetAsync(string name, IReadOnlyDictionary<string, string> fields, CallOptions options, CancellationToken cancellationToken) =>
        SetAsync(name, FieldsJson.Encode(fields), options, cancellationToken);

    /// <summary>Removes the secret <paramref name="name"/>. Removing one the store does not hold is not an error.</summary>
    Task DeleteAsync(string name, CallOptions options, CancellationToken cancellationToken) =>
        Unsupported.Call("delete");

    /// <summary>
    /// Every name the store holds that begins with <paramref name="prefix"/>. A provider may give more names,
    /// in any order: the store <see cref="SecretStore.Open"/> returns keeps those that begin with the prefix,
    /// exactly, and sorts them by their UTF-8 bytes.
    /// </summary>
    Task<IReadOnlyList<string>> ListAsync(string prefix, CallOptions options, CancellationToken cancellationToken) =>
        Unsupported.Call<IReadOnlyList<string>>("list");
}

internal static class Unsupported
{
    internal static Task Call(string call) => Task.FromException(Error(call));

    internal static Task<T> Call<T>(string call) => Task.FromException<T>(Error(call));

    private static KleidouchosException Error(string call) =>
        new(ErrorKind.Unsupported, $"the provider does not do {call}");
}

internal static class FieldsJson
{
    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Throws for text with an unpaired surrogate, which no UTF-8 holds; the writer would replace it.
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>The fields as a compact JSON object, with text left as it is, not escaped.</summary>
    internal static byte[] Encode(IReadOnlyDictionary<string, string> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var buffer = new ArrayBufferWriter<byte>();
        var written = false;
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, Options))
            {
                writer.WriteStartObject();
                foreach (var (key, value) in fields)
                {
                    _ = Strict.GetByteCount(key);
                    _ = Strict.GetByteCount(value);
                    writer.WriteString(key, value);
                }

                writer.WriteEndObject();
            }

            written = true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Dropped on purpose: the error can quote the text. EncoderFallbackException is an ArgumentException.
        }

        return written ? buffer.WrittenSpan.ToArray() : throw new KleidouchosException(ErrorKind.InvalidValue, "the fields are not valid text");
    }
}
