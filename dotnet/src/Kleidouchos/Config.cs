using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kleidouchos;

/// <summary>
/// A configuration: plain data, a JSON object whose <c>provider</c> picks the provider and whose
/// other settings are the provider's own, and the values only code can give, such as a function or an
/// HTTP client, added with <see cref="With"/>.
/// </summary>
public sealed class Config
{
    private readonly JsonObject _settings;
    private readonly Dictionary<string, object> _code = new(StringComparer.Ordinal);

    /// <summary>Makes a configuration from plain-data settings, which it copies.</summary>
    public Config(JsonObject settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = (JsonObject)settings.DeepClone();
    }

    /// <summary>Reads a configuration from JSON text.</summary>
    /// <exception cref="KleidouchosException">The text is not a JSON object (<see cref="ErrorKind.InvalidConfig"/>).</exception>
    public static Config Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonNode? node = null;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            // Dropped on purpose: the parser's error can quote the text.
        }

        return node is JsonObject settings
            ? new Config(settings)
            : throw new KleidouchosException(ErrorKind.InvalidConfig, "the configuration is not a JSON object");
    }

    /// <summary>The plain-data setting <paramref name="key"/>, null when absent or null.</summary>
    public JsonNode? this[string key] => _settings.TryGetPropertyValue(key, out var node) ? node : null;

    /// <summary>Adds a value that only code can give, of the type the provider documents for <paramref name="key"/>. Returns this.</summary>
    public Config With(string key, object value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        _code[key] = value;
        return this;
    }

    /// <summary>
    /// The setting <paramref name="key"/> as a string: null when absent or null, and an
    /// <see cref="ErrorKind.InvalidConfig"/> error when it is not a string.
    /// </summary>
    public string? GetString(string key)
    {
        var node = this[key];
        if (node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        throw new KleidouchosException(ErrorKind.InvalidConfig, $"setting \"{key}\" must be a string");
    }

    /// <summary>
    /// The value given with <see cref="With"/> for <paramref name="key"/>: null when absent, and an
    /// <see cref="ErrorKind.InvalidConfig"/> error when it is not a <typeparamref name="T"/>, or when the
    /// plain data holds <paramref name="key"/> instead, which it cannot hold as a <typeparamref name="T"/>.
    /// </summary>
    public T? GetCode<T>(string key)
        where T : class
    {
        if (_code.TryGetValue(key, out var value))
        {
            return value as T ?? throw Wrong(key, typeof(T));
        }

        return this[key] is null ? null : throw Wrong(key, typeof(T));
    }

    private static KleidouchosException Wrong(string key, Type type) =>
        new(ErrorKind.InvalidConfig, $"setting \"{key}\" must be given in code as a {type.Name}");
}
