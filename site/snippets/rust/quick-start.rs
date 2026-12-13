use kleidouchos::{open, Config, GetOptions};
use serde_json::json;

#[tokio::main(flavor = "current_thread")]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let store = open(Config::new(json!({
        "provider": "vault",
        "address": "https://vault.example:8200",
        "auth": { "method": "kubernetes", "role": "myapp", "tokenFile": "/var/run/secrets/vault/token" },
    })))?;
    let fields = store.get("myapp/db", GetOptions::default()).await?.fields()?;
    let _ = fields;
    Ok(())
}
