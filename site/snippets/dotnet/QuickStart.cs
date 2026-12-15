using System.Text.Json.Nodes;
using Kleidouchos;

public static class QuickStart
{
    public static async Task<IReadOnlyDictionary<string, string>> ReadSecret()
    {
        var store = SecretStore.Open(new Config(new JsonObject
        {
            ["provider"] = "vault", // also "openbao"
            ["address"] = "https://vault.example:8200",
            ["auth"] = new JsonObject
            {
                ["method"] = "kubernetes",
                ["role"] = "myapp",
                ["tokenFile"] = "/var/run/secrets/vault/token",
            },
        }));
        return (await store.GetAsync("myapp/db")).Fields();
    }
}
