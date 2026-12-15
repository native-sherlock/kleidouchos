using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kleidouchos.Tests.Conformance;

/// <summary>What a store's fixture gives a run: its settings, its code-only values, and the levers its steps pull.</summary>
internal sealed class Fixture
{
    /// <summary>The settings to open, before the case's own <c>config</c> is laid over them.</summary>
    public required JsonObject Settings { get; init; }

    /// <summary>The values only code can give, by setting name.</summary>
    public Dictionary<string, object> Code { get; } = [];

    /// <summary>Changes the store between calls, as an operator would, not through kleidouchos.</summary>
    public required Func<JsonObject, Task> OperatorSet { get; init; }

    /// <summary>Makes the store refuse the token the provider last sent; null when the store has none.</summary>
    public Func<Task>? RevokeToken { get; init; }

    /// <summary>The number of sign-ins the store saw since the case began; null when the store has none.</summary>
    public Func<int>? Signins { get; init; }

    /// <summary>Deletes a secret in the store as an operator would; null when the store cannot.</summary>
    public Func<string, Task>? OperatorDelete { get; init; }

    /// <summary>The permission bits of a path in <c>dir</c>, in octal; null when the store has no files.</summary>
    public Func<string, string>? FileMode { get; init; }

    /// <summary>The case's own place in a shared store, put before every name.</summary>
    public string Namespace { get; init; } = string.Empty;
}

/// <summary>Runs one case's steps and checks what they expect, as <c>conformance/README.md</c> says.</summary>
internal static partial class Runner
{
    private static readonly string[] Calls = ["get", "set", "delete", "list"];
    private static readonly string[] Watching = ["watch", "next", "stop_watch"];

    [GeneratedRegex("SENTINEL-(value|token)")]
    private static partial Regex Marker();

    /// <summary>Lays a case's config over the fixture's: objects merge, null removes a setting at any depth.</summary>
    internal static JsonObject Merge(JsonObject baseSettings, JsonObject over)
    {
        var merged = (JsonObject)baseSettings.DeepClone();
        foreach (var (key, value) in over)
        {
            if (value is null)
            {
                merged.Remove(key);
            }
            else if (value is JsonObject inner)
            {
                merged[key] = Merge(merged[key] as JsonObject ?? [], inner);
            }
            else
            {
                merged[key] = value.DeepClone();
            }
        }

        return merged;
    }

    /// <summary>Checks an error, and every error chained to it, for a marker in its text or its data.</summary>
    internal static void AssertNoSecret(Exception? error)
    {
        while (error is not null)
        {
            Assert.False(Marker().IsMatch(error.Message), "an error's message holds a secret");
            Assert.False(Marker().IsMatch(error.ToString()), "an error holds a secret");
            foreach (var datum in error.Data.Values)
            {
                Assert.False(Marker().IsMatch(datum?.ToString() ?? string.Empty), "an error's data holds a secret");
            }

            if (error is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    AssertNoSecret(inner);
                }
            }

            error = error.InnerException;
        }
    }

    internal static async Task Run(JsonObject c, JsonObject settings, Fixture fx)
    {
        var config = new Config(settings);
        foreach (var (key, value) in fx.Code)
        {
            config.With(key, value);
        }

        SecretStore store;
        try
        {
            store = SecretStore.Open(config);
            if (c["cached"] is JsonObject cached)
            {
                store = SecretStore.Cached(store, TimeSpan.FromMilliseconds((long)cached["ttlMs"]!));
            }
        }
        catch (KleidouchosException error)
        {
            AssertNoSecret(error);
            Assert.Equal((string?)c["expectOpen"]?["error"], error.Kind.Id());
            return;
        }

        Assert.False(c.ContainsKey("expectOpen"), "open should have failed");
        await using var watch = new WatchedSecret();
        foreach (var step in c["steps"]!.AsArray().Select(s => s!.AsObject()))
        {
            var expect = (step["expect"] ?? step["next"])?.AsObject() ?? [];
            if (step["operator_set"] is JsonObject changed)
            {
                await fx.OperatorSet(changed);
            }
            else if (step["revoke_token"] is not null && fx.RevokeToken is not null)
            {
                await fx.RevokeToken();
            }
            else if (step["operator_delete"] is JsonNode deleted && fx.OperatorDelete is not null)
            {
                await fx.OperatorDelete((string)deleted!);
            }
            else if (step["fileMode"] is JsonNode path && fx.FileMode is not null)
            {
                Assert.Equal((string?)expect["mode"], fx.FileMode((string)path!));
            }
            else if (!step.Any(p => Calls.Contains(p.Key) || Watching.Contains(p.Key)))
            {
                Assert.Skip($"the fixture has no {step.First().Key}");
            }
            else if (expect.ContainsKey("signins") && fx.Signins is null)
            {
                Assert.Skip("the store has no sign-ins");
            }
            else if (step["watch"] is JsonNode watched)
            {
                var name = (string)watched!;
                watch.Start(store, name.Length == 0 ? name : fx.Namespace + name, TimeSpan.FromMilliseconds((long)step["intervalMs"]!));
            }
            else if (step.ContainsKey("next"))
            {
                await watch.Next(expect, TimeSpan.FromMilliseconds((long?)step["withinMs"] ?? 5000));
            }
            else if (step.ContainsKey("stop_watch"))
            {
                await watch.Stop();
            }
            else
            {
                var count = (int?)step["concurrent"] ?? 1;
                await Task.WhenAll(Enumerable.Range(0, count).Select(_ => Call(store, step, fx.Namespace)));
            }

            if (fx.Signins is { } signins && expect.ContainsKey("signins"))
            {
                Assert.Equal((int)expect["signins"]!, signins());
            }
        }
    }

    /// <summary>Checks a value against the expect's bytes, base64, fields or fieldsError, if it has one.</summary>
    internal static void CheckSecret(Secret result, JsonObject expect)
    {
        if (expect["bytes"] is JsonNode text)
        {
            Assert.Equal(Encoding.UTF8.GetBytes((string)text!), result.Bytes.ToArray());
        }

        if (expect["base64"] is JsonNode base64)
        {
            Assert.Equal(Convert.FromBase64String((string)base64!), result.Bytes.ToArray());
        }

        if (expect["fields"] is JsonObject fields)
        {
            var want = fields.ToDictionary(p => p.Key, p => (string)p.Value!);
            Assert.Equal(want.OrderBy(p => p.Key, StringComparer.Ordinal), result.Fields().OrderBy(p => p.Key, StringComparer.Ordinal));
        }

        if (expect["fieldsError"] is JsonNode kind)
        {
            var raised = Assert.Throws<KleidouchosException>(() => result.Fields());
            AssertNoSecret(raised);
            Assert.Equal((string)kind!, raised.Kind.Id());
        }
    }

    /// <summary>Makes the step's call, in the case's namespace, and checks what it gives.</summary>
    private static async Task Call(SecretStore store, JsonObject step, string ns)
    {
        var expect = step["expect"]!.AsObject();
        TimeSpan? timeout = step["limitMs"] is JsonNode limit ? TimeSpan.FromMilliseconds((long)limit!) : null;
        using var cancelled = new CancellationTokenSource();
        if ((string?)step["signal"] == "cancelled")
        {
            await cancelled.CancelAsync();
        }

        var token = cancelled.Token;
        var call = new CallOptions { Timeout = timeout };
        var started = Stopwatch.GetTimestamp();
        object? result = null;
        try
        {
            if (step["get"] is JsonNode get)
            {
                var options = new GetOptions
                {
                    Fresh = (bool?)step["fresh"] ?? false,
                    Version = (string?)step["version"] == "previous" ? SecretVersion.Previous : SecretVersion.Current,
                    Timeout = timeout,
                };
                result = await store.GetAsync(Named(ns, get), options, token);
            }
            else if (step["set"] is JsonNode set)
            {
                var name = Named(ns, set);
                var value = step["value"]!;
                if (value is JsonObject { } o && o["fields"] is JsonObject fields)
                {
                    await store.SetAsync(name, fields.ToDictionary(p => p.Key, p => (string)p.Value!), call, token);
                }
                else
                {
                    await store.SetAsync(name, Cases.BytesOf(value), call, token);
                }
            }
            else if (step["delete"] is JsonNode delete)
            {
                await store.DeleteAsync(Named(ns, delete), call, token);
            }
            else
            {
                result = await store.ListAsync(ns + (string)step["list"]!, call, token);
            }
        }
        catch (KleidouchosException error)
        {
            AssertNoSecret(error);
            Assert.True(expect.ContainsKey("error"), $"unexpected error: {error.Message}");
            Assert.Equal((string)expect["error"]!, error.Kind.Id());
            return;
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException)
        {
            AssertNoSecret(error);
            Assert.True(expect["stopped"] is not null, $"unexpected stop: {error.GetType().Name}");
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (expect["elapsedMs"] is JsonObject bounds)
            {
                Assert.InRange(elapsed, (double)bounds["min"]!, (double)bounds["max"]!);
            }

            return;
        }

        Assert.False(expect["stopped"] is not null, "the call should have stopped");
        Assert.False(expect.ContainsKey("error"), $"want error {(string?)expect["error"]}");
        if ((bool?)expect["ok"] == true)
        {
            Assert.Null(result);
        }

        if (expect["names"] is JsonArray names)
        {
            var got = ((IReadOnlyList<string>)result!).Select(n => n.StartsWith(ns, StringComparison.Ordinal) ? n[ns.Length..] : n);
            Assert.Equal(names.Select(n => (string)n!), got);
        }

        if (result is Secret secret)
        {
            CheckSecret(secret, expect);
        }
    }

    private static string Named(string ns, JsonNode name)
    {
        var text = (string)name!;
        return text.Length == 0 ? text : ns + text;
    }
}
