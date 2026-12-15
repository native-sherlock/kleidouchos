using System.Text;

namespace Kleidouchos;

internal static class Utf8Order
{
    /// <summary>
    /// The names sorted by their UTF-8 bytes, which is code point order. Not <c>string.CompareOrdinal</c>,
    /// which compares UTF-16 units and puts a character outside the Basic Multilingual Plane before one
    /// from U+E000 up.
    /// </summary>
    internal static string[] Sort(IEnumerable<string> names)
    {
        var keyed = names.Select(name => (Name: name, Key: Encoding.UTF8.GetBytes(name))).ToArray();
        Array.Sort(keyed, static (a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));
        return [.. keyed.Select(item => item.Name)];
    }
}
