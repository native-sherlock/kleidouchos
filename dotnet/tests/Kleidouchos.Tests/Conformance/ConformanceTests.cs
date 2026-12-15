using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Kleidouchos.Tests.Conformance;

/// <summary>
/// Runs the cases in <c>conformance/</c>. They all run in this one class, so one at a time, as the other
/// languages' harnesses run them: the sign-ins a store counts, and the stores themselves, are shared.
/// </summary>
public partial class ConformanceTests
{
    public static IEnumerable<TheoryDataRow<string>> MemoryCases() => Cases.For("memory");

    public static IEnumerable<TheoryDataRow<string>> MemoryReadOnlyCases() => Cases.For("memory-read-only");

    [Theory]
    [MemberData(nameof(MemoryCases))]
    public Task Memory(string name) => RunMemory("memory", name);

    [Theory]
    [MemberData(nameof(MemoryReadOnlyCases))]
    public Task MemoryReadOnly(string name) => RunMemory("memory-read-only", name);

    private static Task RunMemory(string provider, string name)
    {
        SecretStore.Register("memory-read-only", config => new ReadOnlyProvider(config));
        var c = Cases.Named(name);
        var values = new ConcurrentDictionary<string, byte[]>(
            (c["seed"]?.AsObject() ?? []).Select(p => KeyValuePair.Create(p.Key, Cases.BytesOf(p.Value!))),
            StringComparer.Ordinal);
        var fixture = new Fixture
        {
            Settings = new JsonObject { ["provider"] = provider },
            OperatorSet = changed =>
            {
                foreach (var (key, value) in changed)
                {
                    values[key] = Cases.BytesOf(value!);
                }

                return Task.CompletedTask;
            },
        };
        fixture.Code["values"] = values;
        return Runner.Run(c, Runner.Merge(fixture.Settings, c["config"]?.AsObject() ?? []), fixture);
    }

    /// <summary>memory-read-only: memory's map, through a provider written for reading only.</summary>
    private sealed class ReadOnlyProvider(Config config) : IProvider
    {
        private readonly IDictionary<string, byte[]> _values = config.GetCode<IDictionary<string, byte[]>>("values") ?? new Dictionary<string, byte[]>();

        public Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken) =>
            _values.TryGetValue(name, out var value)
                ? Task.FromResult(new Secret(value))
                : Task.FromException<Secret>(new KleidouchosException(ErrorKind.NotFound, "no secret has that name"));
    }
}
