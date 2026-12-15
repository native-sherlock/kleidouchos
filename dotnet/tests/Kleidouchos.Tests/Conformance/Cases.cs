using System.Text;
using System.Text.Json.Nodes;

namespace Kleidouchos.Tests.Conformance;

/// <summary>The conformance cases: every <c>*.json</c> in the repository's <c>conformance/</c> folder.</summary>
internal static class Cases
{
    internal static readonly IReadOnlyList<JsonObject> All = Load();

    /// <summary>The rows of a theory for one provider, shown as <c>provider: case name</c>.</summary>
    internal static IEnumerable<TheoryDataRow<string>> For(string provider) =>
        All.Where(c => c["providers"]!.AsArray().Any(p => (string?)p == provider))
            .Select(c => new TheoryDataRow<string>((string)c["name"]!) { TestDisplayName = $"{provider}: {(string)c["name"]!}" });

    internal static JsonObject Named(string name) => All.Single(c => (string)c["name"]! == name);

    /// <summary>A value as bytes: a string as its UTF-8, <c>{ "base64": "..." }</c> as what it holds.</summary>
    internal static byte[] BytesOf(JsonNode value) =>
        value is JsonObject o
            ? Convert.FromBase64String((string)o["base64"]!)
            : Encoding.UTF8.GetBytes((string)value!);

    private static List<JsonObject> Load()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "conformance")))
        {
            folder = folder.Parent;
        }

        if (folder is null)
        {
            throw new DirectoryNotFoundException("no conformance folder above " + AppContext.BaseDirectory);
        }

        var cases = new List<JsonObject>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(folder.FullName, "conformance"), "*.json").Order(StringComparer.Ordinal))
        {
            foreach (var c in JsonNode.Parse(File.ReadAllText(path))!["cases"]!.AsArray())
            {
                cases.Add(c!.AsObject());
            }
        }

        return cases;
    }
}
