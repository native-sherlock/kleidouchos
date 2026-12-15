# Kleidouchos for .NET

One small interface for your secrets, whichever store holds them. Your code asks for a secret by name; plain configuration says which store to ask. Moving from one store to another changes the configuration, not the code.

For .NET 10 and newer. The same library exists for TypeScript, Go, Rust and Python, built to one [specification](https://github.com/native-sherlock/kleidouchos/blob/main/docs/specification.md) and tested against the same conformance cases.

## Install

```sh
dotnet add package Kleidouchos                        # the core, vault (also openbao), file and memory
dotnet add package Kleidouchos.AwsSecretsManager      # only for AWS Secrets Manager
```

`Kleidouchos` needs nothing beyond the .NET runtime. `Kleidouchos.AwsSecretsManager` brings in AWS's SDK, so using the other stores never installs it.

## Quick start

An app reads its database login, `myapp/db`, from Vault, signing in with its Kubernetes service account.

```csharp
using System.Text.Json.Nodes;
using Kleidouchos;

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

var fields = (await store.GetAsync("myapp/db")).Fields(); // IReadOnlyDictionary<string, string>
```

For AWS Secrets Manager, register the provider once, then open it the same way:

```csharp
using Kleidouchos.AwsSecretsManager;

AwsSecretsManager.Register();
var store = SecretStore.Open(Config.Parse("""{ "provider": "aws-secrets-manager", "region": "eu-west-1" }"""));
```

Writing, deleting and listing are `SetAsync`, `DeleteAsync` and `ListAsync`. `GetAsync(name, new GetOptions { Version = SecretVersion.Previous })` reads the value before the last change, and `SecretStore.Watch` follows a secret. Every call takes a `CancellationToken`, and gives up after 10 seconds unless its options set another limit.

## Documentation

- [Usage guide](https://native-sherlock.github.io/kleidouchos/)
- [Specification](https://github.com/native-sherlock/kleidouchos/blob/main/docs/specification.md)
- [Changelog](https://github.com/native-sherlock/kleidouchos/blob/main/CHANGELOG.md)

MIT licence.
