# kleidouchos

Read, write, delete and list secrets through one small interface, in the store your configuration names: HashiCorp Vault (and OpenBao), AWS Secrets Manager, a folder of files, or a store you register yourself.

```sh
cargo add kleidouchos --features vault
cargo add serde_json
cargo add tokio --features macros,rt-multi-thread
```

```rust
use kleidouchos::{Config, GetOptions, open};
use serde_json::json;

#[tokio::main]
async fn main() -> Result<(), kleidouchos::Error> {
    let store = open(Config::new(json!({
        "provider": "vault",
        "address": "https://vault.example:8200",
        "auth": { "method": "kubernetes", "role": "myapp", "tokenFile": "/var/run/secrets/vault/token" },
    })))?;
    let db = store.get("myapp/db", GetOptions::default()).await?.fields()?;
    println!("signed in as {}", db["username"]);
    Ok(())
}
```

Writing, deleting and listing take a `CallOptions`, whose `timeout` replaces the 10 seconds a call gives up after:

```rust
let options = CallOptions::default();
store.set_fields("myapp/db", &fields, options).await?; // or set, with bytes
store.delete("myapp/old", options).await?;
let names = store.list("myapp/", options).await?; // every name that begins with "myapp/", sorted
```

A provider answers `unsupported` to a call it does not do: for now, `vault` and `aws-secrets-manager` only read.

`file` and `memory` are always in; `vault` (also accepted as `openbao`) and `aws-secrets-manager` are features, off by default. Async, on tokio; Rust 1.88 and newer. Both features reach their store over rustls with aws-lc-rs, which needs a C compiler to build.

The specification, the other languages and the licence (MIT) are at <https://github.com/native-sherlock/kleidouchos>.
