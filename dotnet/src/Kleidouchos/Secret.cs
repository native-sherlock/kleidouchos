using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kleidouchos;

/// <summary>A value read from a store. Nothing on it prints the value.</summary>
public sealed class Secret
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly byte[] _bytes;

    /// <summary>Makes a secret, for providers. The bytes are copied.</summary>
    public Secret(ReadOnlyMemory<byte> bytes)
    {
        _bytes = bytes.ToArray();
    }

    /// <summary>The value as stored.</summary>
    public ReadOnlyMemory<byte> Bytes => _bytes;

    /// <summary>
    /// The value as a map of strings: it must be strict UTF-8 JSON, an object whose fields are all
    /// strings, else the error is <see cref="ErrorKind.InvalidValue"/>, never an empty map. A key given
    /// twice keeps its last value.
    /// </summary>
    /// <exception cref="KleidouchosException">The value is not a UTF-8 JSON object of strings.</exception>
    public IReadOnlyDictionary<string, string> Fields()
    {
        var fields = ParseFields(_bytes);
        return fields ?? throw new KleidouchosException(ErrorKind.InvalidValue, "the value is not a JSON object of strings");
    }

    /// <summary>Shows the length only, never the value.</summary>
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"Secret({_bytes.Length} bytes)");

    // Returns null rather than throwing, so no exception that can quote the value is chained.
    private static Dictionary<string, string>? ParseFields(byte[] bytes)
    {
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                fields[property.Name] = property.Value.GetString()!;
            }

            return fields;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // A string the JSON text writes with an unpaired surrogate cannot be read back.
            return null;
        }
    }
}
