//! Runs the cases in ../conformance against the memory and file providers, with
//! the `vault` feature against a real Vault and a real OpenBao in Docker, and with
//! the `aws-secrets-manager` feature against AWS Emulator, as conformance/README.md
//! describes.

use std::collections::HashMap;
use std::fs;
use std::os::unix::fs::{MetadataExt, PermissionsExt};
use std::path::{Path, PathBuf};
use std::sync::{Arc, RwLock};
use std::time::{Duration, Instant};

use kleidouchos::{
    BoxFuture, CallOptions, Config, Error, GetOptions, Secret, Store, Version, Watch, WatchOptions,
    cached, file, memory, open, register, watch,
};
use serde_json::{Value, json};
use tokio::task::JoinSet;

const MARKERS: [&str; 2] = ["SENTINEL-value", "SENTINEL-token"];

/// One case's store, seeded.
enum Fixture {
    /// The map, and the provider that reads it: `memory` or `memory-read-only`.
    Memory(memory::Values, String),
    File {
        dir: PathBuf,
        file_for: Option<HashMap<String, String>>,
    },
    #[cfg(feature = "vault")]
    Vault(vault::Fixture),
    #[cfg(feature = "aws-secrets-manager")]
    Aws(aws::Fixture),
}

impl Fixture {
    fn memory(provider: &str) -> Self {
        Fixture::Memory(Arc::new(RwLock::new(HashMap::new())), provider.to_owned())
    }

    fn file(case: &Value, index: usize) -> Self {
        let root = Path::new(env!("CARGO_TARGET_TMPDIR"))
            .join("conformance-file")
            .join(index.to_string());
        set_modes(&root, 0o755);
        let _ = fs::remove_dir_all(&root);
        let dir = root.join("dir");
        fs::create_dir_all(&dir).unwrap();
        let file_for = case["fileFor"].as_object().map(|m| {
            m.iter()
                .map(|(k, v)| (k.clone(), v.as_str().unwrap().to_owned()))
                .collect()
        });
        for (link, target) in case["symlinks"].as_object().into_iter().flatten() {
            std::os::unix::fs::symlink(target.as_str().unwrap(), dir.join(link)).unwrap();
        }
        for (name, v) in entries(&case["outside"]) {
            write(&root.join(name), &v);
        }
        Fixture::File { dir, file_for }
    }

    /// The fixture's own settings with the case's merged over them, then the code-only values.
    fn config(&self, over: &Value) -> Config {
        let mut settings = match self {
            Fixture::Memory(_, provider) => json!({ "provider": provider }),
            Fixture::File { dir, .. } => json!({ "provider": "file", "dir": dir }),
            #[cfg(feature = "vault")]
            Fixture::Vault(v) => v.settings(),
            #[cfg(feature = "aws-secrets-manager")]
            Fixture::Aws(_) => json!({ "provider": "aws-secrets-manager" }),
        };
        merge(&mut settings, over);
        #[cfg(feature = "vault")]
        if let Fixture::Vault(v) = self {
            v.prepare(&mut settings);
        }
        let config = Config::new(settings);
        match self {
            // A case's null removes a setting, the code-only ones too.
            Fixture::Memory(..) if over.get("values").is_some_and(Value::is_null) => config,
            Fixture::Memory(values, _) => config.with("values", values.clone()),
            Fixture::File {
                file_for: Some(map),
                ..
            } => {
                let map = map.clone();
                let file_for: file::FileFor =
                    Arc::new(move |n: &str| map.get(n).cloned().unwrap_or_else(|| n.to_owned()));
                config.with("fileFor", file_for)
            }
            #[cfg(feature = "aws-secrets-manager")]
            Fixture::Aws(a) => config.with("httpClient", a.client.clone()),
            _ => config,
        }
    }

    async fn set(&self, name: &str, value: Vec<u8>) {
        match self {
            Fixture::Memory(values, _) => {
                values.write().unwrap().insert(name.to_owned(), value);
            }
            Fixture::File { dir, .. } => write(&dir.join(name), &value),
            #[cfg(feature = "vault")]
            Fixture::Vault(v) => v.set(name, value).await,
            #[cfg(feature = "aws-secrets-manager")]
            Fixture::Aws(a) => a.set(name, value).await,
        }
    }

    /// The name a case's `name` is read by: its own, unless the store keeps each case's names apart.
    fn qualify(&self, name: &str) -> String {
        match self {
            #[cfg(feature = "aws-secrets-manager")]
            Fixture::Aws(a) => a.qualify(name),
            _ => name.to_owned(),
        }
    }

    /// The prefix that keeps the case's names apart in the store; empty where none does.
    fn namespace(&self) -> &str {
        match self {
            #[cfg(feature = "aws-secrets-manager")]
            Fixture::Aws(a) => &a.prefix,
            _ => "",
        }
    }

    /// Sign-ins the store saw since the case began; None where nothing signs in.
    fn signins(&self) -> Option<u64> {
        match self {
            #[cfg(feature = "vault")]
            Fixture::Vault(v) => Some(v.signins()),
            _ => None,
        }
    }
}

fn write(path: &Path, value: &[u8]) {
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    // A new file renamed into place, as an operator or Kubernetes does, so a watch
    // never reads it half-written.
    let name = path.file_name().unwrap().to_string_lossy();
    let temp = path.with_file_name(format!("..operator-{name}"));
    fs::write(&temp, value).unwrap();
    fs::rename(&temp, path).unwrap();
}

/// Sets the mode of `dir` and of every folder in it, following no symlink.
fn set_modes(dir: &Path, mode: u32) {
    let _ = fs::set_permissions(dir, fs::Permissions::from_mode(mode));
    for entry in fs::read_dir(dir).into_iter().flatten().flatten() {
        if entry.file_type().is_ok_and(|t| t.is_dir()) {
            set_modes(&entry.path(), mode);
        }
    }
}

/// The files under `root` but outside `dir`, by their path from `root`.
fn outside(root: &Path, dir: &Path, into: &mut HashMap<String, Vec<u8>>) {
    for entry in fs::read_dir(root).unwrap().flatten() {
        let path = entry.path();
        let kind = entry.file_type().unwrap();
        if kind.is_dir() && path != dir {
            outside(&path, dir, into);
        } else if !kind.is_dir() {
            let name = path.strip_prefix(dir.parent().unwrap()).unwrap();
            into.insert(name.to_str().unwrap().to_owned(), fs::read(&path).unwrap());
        }
    }
}

/// The provider `memory-read-only`: memory's `get`, over the same map, and no other
/// call, the previous value included.
struct ReadOnly(Box<dyn Store>);

impl Store for ReadOnly {
    fn get<'a>(
        &'a self,
        name: &'a str,
        options: GetOptions,
    ) -> BoxFuture<'a, Result<Secret, Error>> {
        self.0.get(name, options)
    }
}

/// A seed-like object's entries: name to a string, or `{"base64": "..."}` for bytes.
fn entries(v: &Value) -> Vec<(String, Vec<u8>)> {
    v.as_object()
        .into_iter()
        .flatten()
        .map(|(k, v)| (k.clone(), bytes_of(v)))
        .collect()
}

fn bytes_of(v: &Value) -> Vec<u8> {
    match v {
        Value::String(s) => s.clone().into_bytes(),
        _ => base64(v["base64"].as_str().unwrap()),
    }
}

/// Standard base64, enough for the cases' few values.
fn base64(s: &str) -> Vec<u8> {
    const ALPHABET: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let sextets: Vec<u32> = s
        .bytes()
        .filter(|&b| b != b'=')
        .map(|b| ALPHABET.iter().position(|&a| a == b).unwrap() as u32)
        .collect();
    let mut out = Vec::new();
    for chunk in sextets.chunks(4) {
        let n = chunk
            .iter()
            .enumerate()
            .fold(0, |n, (i, &x)| n | x << (18 - 6 * i));
        out.extend(&n.to_be_bytes()[1..chunk.len()]);
    }
    out
}

/// Lays `over` on `base`: objects merge, null removes, anything else replaces.
fn merge(base: &mut Value, over: &Value) {
    for (k, v) in over.as_object().into_iter().flatten() {
        let Some(base) = base.as_object_mut() else {
            return;
        };
        match v {
            Value::Null => {
                base.remove(k);
            }
            Value::Object(_) => {
                let slot = base.entry(k).or_insert_with(|| json!({}));
                if !slot.is_object() {
                    *slot = json!({});
                }
                merge(slot, v);
            }
            _ => {
                base.insert(k.clone(), v.clone());
            }
        }
    }
}

enum Outcome {
    Passed,
    Skipped(String),
    Failed(String),
}

async fn run(provider: &str) {
    let dir = Path::new(env!("CARGO_MANIFEST_DIR")).join("../conformance");
    let mut paths: Vec<_> = fs::read_dir(&dir)
        .unwrap()
        .map(|e| e.unwrap().path())
        .filter(|p| p.extension().is_some_and(|x| x == "json"))
        .collect();
    paths.sort();
    let cases: Vec<Value> = paths
        .iter()
        .flat_map(|p| {
            let doc: Value = serde_json::from_slice(&fs::read(p).unwrap()).unwrap();
            doc["cases"].as_array().unwrap().clone()
        })
        .filter(|c| {
            c["providers"]
                .as_array()
                .unwrap()
                .contains(&json!(provider))
        })
        .collect();
    assert!(!cases.is_empty(), "no case lists {provider}");

    #[cfg(feature = "vault")]
    let dev = match provider {
        "vault" | "openbao" if std::env::var_os("KLEIDOUCHOS_NO_DOCKER").is_some() => {
            eprintln!(
                "{provider}: {} skipped, KLEIDOUCHOS_NO_DOCKER is set",
                cases.len()
            );
            return;
        }
        "vault" | "openbao" => Some(Arc::new(vault::Dev::start(provider).await)),
        _ => None,
    };

    #[cfg(feature = "aws-secrets-manager")]
    if provider == "aws-secrets-manager" && !aws::emulator() {
        eprintln!(
            "{provider}: {} skipped, KLEIDOUCHOS_NO_DOCKER is set",
            cases.len()
        );
        return;
    }

    register("memory-read-only", |config| {
        let values = config.code::<memory::Values>("values")?.cloned();
        let read_only = ReadOnly(memory::new(values.unwrap_or_default()));
        Ok(Box::new(read_only))
    });

    let (mut passed, mut skipped, mut failed) = (0, Vec::new(), Vec::new());
    for (i, case) in cases.iter().enumerate() {
        let fx = match provider {
            "memory" | "memory-read-only" => Fixture::memory(provider),
            #[cfg(feature = "vault")]
            "vault" | "openbao" => {
                Fixture::Vault(vault::Fixture::new(dev.clone().unwrap(), case, i).await)
            }
            #[cfg(feature = "aws-secrets-manager")]
            "aws-secrets-manager" => Fixture::Aws(aws::Fixture::new(case, i).await),
            _ => Fixture::file(case, i),
        };
        for (name, v) in entries(&case["seed"]) {
            fx.set(&name, v).await;
        }
        let name = case["name"].as_str().unwrap();
        let read_only = match &fx {
            Fixture::File { dir, .. } if case["readOnly"] == true => Some(dir),
            _ => None,
        };
        // Permissions do not stop root.
        if read_only.is_some_and(|dir| fs::metadata(dir).unwrap().uid() == 0) {
            skipped.push(format!(
                "{name}: run as root, which a read-only dir does not stop"
            ));
            continue;
        }
        if let Some(dir) = read_only {
            set_modes(dir, 0o555);
        }
        let mut result = run_case(case, &fx).await;
        if let Some(dir) = read_only {
            set_modes(dir, 0o755);
        }
        if let (Outcome::Passed, Fixture::File { dir, .. }) = (&result, &fx) {
            let mut found = HashMap::new();
            outside(dir.parent().unwrap(), dir, &mut found);
            let want: HashMap<_, _> = entries(&case["outside"]).into_iter().collect();
            if found != want {
                let mut names: Vec<_> = found.keys().collect();
                names.sort();
                result = Outcome::Failed(format!("the files outside dir changed: {names:?}"));
            }
        }
        match result {
            Outcome::Passed => passed += 1,
            Outcome::Skipped(why) => skipped.push(format!("{name}: {why}")),
            Outcome::Failed(why) => failed.push(format!("{name}: {why}")),
        }
        #[cfg(feature = "aws-secrets-manager")]
        if let Fixture::Aws(a) = &fx {
            a.clean().await;
        }
    }
    eprintln!(
        "{provider}: {} ran, {passed} passed, {} skipped, {} failed",
        cases.len(),
        skipped.len(),
        failed.len()
    );
    for s in &skipped {
        eprintln!("  skipped {s}");
    }
    assert!(
        failed.is_empty(),
        "{provider}: failed cases:\n{}",
        failed.join("\n")
    );
}

async fn run_case(case: &Value, fx: &Fixture) -> Outcome {
    let config = fx.config(&case["config"]);
    let opened = open(config);
    if let Some(kind) = case["expectOpen"]["error"].as_str() {
        return match opened {
            Ok(_) => Outcome::Failed("open should have failed".into()),
            Err(e) => outcome(want_kind(&e, kind)),
        };
    }
    let mut store = match opened {
        Ok(s) => s,
        Err(e) => return Outcome::Failed(format!("open: {e}")),
    };
    if let Some(ms) = case["cached"]["ttlMs"].as_u64() {
        store = cached(store, Duration::from_millis(ms));
    }
    let store: Arc<dyn Store> = store.into();
    // The case's watch, inside the pull of its next event, which a `none` step leaves
    // waiting for the next `next` step. Dropped, and so stopped, when the case ends.
    let mut watching: Option<Pull> = None;
    for (i, step) in case["steps"].as_array().into_iter().flatten().enumerate() {
        let options = CallOptions {
            timeout: step["limitMs"].as_u64().map(Duration::from_millis),
        };
        let checked = if let Some(set) = step.get("operator_set") {
            for (name, v) in entries(set) {
                fx.set(&name, v).await;
            }
            Ok(())
        } else if let Some(name) = step["operator_delete"].as_str() {
            match fx {
                #[cfg(feature = "aws-secrets-manager")]
                Fixture::Aws(a) => {
                    a.delete(name).await;
                    Ok(())
                }
                _ => {
                    let _ = name;
                    return Outcome::Skipped(format!("step {i}: the fixture cannot delete"));
                }
            }
        } else if let Some(name) = step["set"].as_str() {
            let name = fx.qualify(name);
            let value = &step["value"];
            let set = match value.get("fields") {
                Some(fields) => {
                    let fields = serde_json::from_value(fields.clone()).unwrap();
                    settle(step, store.set_fields(&name, &fields, options)).await
                }
                None => settle(step, store.set(&name, &bytes_of(value), options)).await,
            };
            set.map(drop)
        } else if let Some(name) = step["delete"].as_str() {
            let name = fx.qualify(name);
            settle(step, store.delete(&name, options)).await.map(drop)
        } else if let Some(prefix) = step["list"].as_str() {
            let (want, space) = (&step["expect"]["names"], fx.namespace());
            let prefix = format!("{space}{prefix}");
            match settle(step, store.list(&prefix, options)).await {
                Ok(Some(names)) => {
                    let names: Vec<_> = names
                        .iter()
                        .map(|n| n.strip_prefix(space).unwrap_or(n))
                        .collect();
                    match json!(names) == *want {
                        true => Ok(()),
                        false => Err(format!("listed {names:?}, want {want}")),
                    }
                }
                listed => listed.map(drop),
            }
        } else if let Some(path) = step["fileMode"].as_str() {
            let Fixture::File { dir, .. } = fx else {
                return Outcome::Skipped(format!("step {i}: the fixture holds no files"));
            };
            let want = step["expect"]["mode"].as_str().unwrap();
            match fs::symlink_metadata(dir.join(path)) {
                Ok(m) if format!("{:04o}", m.mode() & 0o777) == want => Ok(()),
                Ok(m) => Err(format!(
                    "{path} has mode {:04o}, want {want}",
                    m.mode() & 0o777
                )),
                Err(e) => Err(format!("{path}: {e}")),
            }
        } else if step.get("revoke_token").is_some() {
            match fx {
                #[cfg(feature = "vault")]
                Fixture::Vault(v) => {
                    v.revoke_token().await;
                    Ok(())
                }
                _ => return Outcome::Skipped(format!("step {i}: the fixture holds no token")),
            }
        } else if let Some(name) = step["get"].as_str() {
            let name = fx.qualify(name);
            let n = step["concurrent"].as_u64().unwrap_or(1);
            let mut reads = JoinSet::new();
            for _ in 0..n {
                let (store, name, step) = (store.clone(), name.clone(), step.clone());
                reads.spawn(async move { read(&*store, &name, &step).await });
            }
            reads.join_all().await.into_iter().collect()
        } else if let Some(name) = step["watch"].as_str() {
            let interval = Duration::from_millis(step["intervalMs"].as_u64().unwrap_or(0));
            let options = WatchOptions { interval };
            watching = Some(pull(watch(&store, &fx.qualify(name), options)));
            Ok(())
        } else if let Some(expect) = step.get("next") {
            let Some(pending) = watching.as_mut() else {
                return Outcome::Failed(format!("step {i}: no watch is running"));
            };
            let within = Duration::from_millis(step["withinMs"].as_u64().unwrap_or(5000));
            match tokio::time::timeout(within, pending).await {
                Err(_) if expect["none"] == true => Ok(()),
                Err(_) => Err(format!("no event within {within:?}")),
                Ok((mut w, event)) => {
                    let checked = want_event(expect, event, &mut w).await;
                    watching = Some(pull(w));
                    checked
                }
            }
        } else if step.get("stop_watch").is_some() {
            let Some(pending) = watching.take() else {
                return Outcome::Failed(format!("step {i}: no watch is running"));
            };
            // Rust stops a watch by dropping it, which gives no error.
            let start = Instant::now();
            drop(pending);
            match start.elapsed() < Duration::from_secs(1) {
                true => Ok(()),
                false => Err("the watch took over a second to stop".into()),
            }
        } else {
            Err(format!("unknown step {step}"))
        };
        if let Err(why) = checked {
            return Outcome::Failed(format!("step {i}: {why}"));
        }
        let signins = &step["expect"]["signins"];
        if let Some(want) = signins.as_u64().or(step["next"]["signins"].as_u64()) {
            match fx.signins() {
                Some(got) if got == want => {}
                Some(got) => {
                    return Outcome::Failed(format!("step {i}: {got} sign-ins, want {want}"));
                }
                None => {
                    return Outcome::Skipped(format!("step {i}: the fixture counts no sign-ins"));
                }
            }
        }
    }
    Outcome::Passed
}

fn outcome(r: Result<(), String>) -> Outcome {
    r.map_or_else(Outcome::Failed, |()| Outcome::Passed)
}

async fn read(store: &dyn Store, name: &str, step: &Value) -> Result<(), String> {
    let options = GetOptions {
        fresh: step["fresh"] == true,
        timeout: step["limitMs"].as_u64().map(Duration::from_millis),
        version: match step["version"].as_str() {
            None => Version::Current,
            Some("previous") => Version::Previous,
            Some(other) => return Err(format!("unknown version {other:?}")),
        },
    };
    let Some(secret) = settle(step, store.get(name, options)).await? else {
        return Ok(());
    };
    let expect = &step["expect"];
    if let Some(kind) = expect["fieldsError"].as_str() {
        return match secret.fields() {
            Ok(_) => Err(format!("want fields error {kind}, got fields")),
            Err(e) => want_kind(&e, kind),
        };
    }
    want_value(&secret, expect)
}

/// Checks a value against `expect`'s `bytes`, `base64` and `fields`.
fn want_value(secret: &Secret, expect: &Value) -> Result<(), String> {
    let want_bytes = match (&expect["bytes"], &expect["base64"]) {
        (Value::String(s), _) => Some(s.clone().into_bytes()),
        (_, Value::String(b)) => Some(base64(b)),
        _ => None,
    };
    if let Some(want) = want_bytes
        && secret.bytes() != want
    {
        return Err("bytes differ from the expected value".into());
    }
    if expect["fields"].is_object() {
        let got = secret.fields().map_err(|e| format!("fields: {e}"))?;
        if json!(got) != expect["fields"] {
            return Err("fields differ from the expected value".into());
        }
    }
    Ok(())
}

/// A watch's next event, with the watch handed back, so a pull left waiting can be finished later.
type Pull<'s> = BoxFuture<'s, (Watch<'s>, Option<Result<Secret, Error>>)>;

fn pull(mut watching: Watch<'_>) -> Pull<'_> {
    Box::pin(async move {
        let event = watching.next().await;
        (watching, event)
    })
}

/// Checks a watch's event against a `next` step's `expect`; for `ended`, also that the watch then ends.
async fn want_event(
    expect: &Value,
    event: Option<Result<Secret, Error>>,
    watching: &mut Watch<'_>,
) -> Result<(), String> {
    let event = event.ok_or("the watch ended")?;
    if expect["none"] == true {
        return Err("want no event, got one".into());
    }
    if let Some(kind) = expect["ended"].as_str() {
        let e = event.err().ok_or("want the watch ended, got a value")?;
        want_kind(&e, kind)?;
        return match tokio::time::timeout(Duration::from_secs(1), watching.next()).await {
            Ok(None) => Ok(()),
            _ => Err("the watch went on after its error".into()),
        };
    }
    match (event, expect["error"].as_str()) {
        (Err(e), Some(kind)) => want_kind(&e, kind),
        (Ok(_), Some(kind)) => Err(format!("want error {kind}, got a value")),
        (Err(e), None) => Err(format!("unexpected error: {e}")),
        (Ok(secret), None) => want_value(&secret, expect),
    }
}

/// Runs one call as the step says: dropped before it is polled for `signal:
/// "cancelled"`, else awaited. Checks `stopped` and `error`, and gives the call's
/// value, for the rest of `expect`, when there is more to check.
async fn settle<T>(
    step: &Value,
    call: BoxFuture<'_, Result<T, Error>>,
) -> Result<Option<T>, String> {
    let expect = &step["expect"];
    if step["signal"] == "cancelled" {
        // Rust cancels a call by dropping it; one dropped before it is polled never ran.
        drop(call);
        return if expect["stopped"] == true {
            Ok(None)
        } else {
            Err("a cancelled call cannot meet this expectation".into())
        };
    }
    let start = Instant::now();
    let result = call.await;
    let elapsed = start.elapsed();
    if expect["stopped"] == true {
        let e = result.err().ok_or("want the call stopped, got a result")?;
        no_secret(&e)?;
        if !e.is_timeout() {
            return Err(format!("want the call stopped, got {e}"));
        }
        let ms = elapsed.as_millis() as u64;
        let range = &expect["elapsedMs"];
        if range.is_object()
            && !(range["min"].as_u64() <= Some(ms) && Some(ms) <= range["max"].as_u64())
        {
            return Err(format!("stopped after {ms} ms, want {range}"));
        }
        return Ok(None);
    }
    if let Some(kind) = expect["error"].as_str() {
        return match result {
            Ok(_) => Err(format!("want error {kind}, got a result")),
            Err(e) => want_kind(&e, kind).map(|()| None),
        };
    }
    result
        .map(Some)
        .map_err(|e| format!("unexpected error: {e}"))
}

fn want_kind(e: &Error, want: &str) -> Result<(), String> {
    no_secret(e)?;
    match e.kind() {
        Some(k) if k.to_string() == want => Ok(()),
        _ => Err(format!("error {e}, want kind {want}")),
    }
}

/// Neither the error's Display, Debug, nor any source holds a value or a token.
fn no_secret(e: &Error) -> Result<(), String> {
    let mut text = format!("{e} {e:?}");
    let mut source = std::error::Error::source(e);
    while let Some(s) = source {
        text += &format!(" {s} {s:?}");
        source = s.source();
    }
    match MARKERS.iter().find(|m| text.contains(*m)) {
        Some(m) => Err(format!("the error holds {m}")),
        None => Ok(()),
    }
}

#[tokio::test]
async fn memory() {
    run("memory").await;
}

#[tokio::test]
async fn file() {
    run("file").await;
}

#[tokio::test]
async fn memory_read_only() {
    run("memory-read-only").await;
}

#[cfg(feature = "vault")]
#[tokio::test]
async fn vault() {
    run("vault").await;
}

#[cfg(feature = "vault")]
#[tokio::test]
async fn openbao() {
    run("openbao").await;
}

#[cfg(feature = "aws-secrets-manager")]
#[tokio::test]
async fn aws_secrets_manager() {
    run("aws-secrets-manager").await;
}

/// A real Vault or OpenBao in Docker for the `vault` provider's cases.
#[cfg(feature = "vault")]
mod vault {
    use std::path::{Path, PathBuf};
    use std::process::Command;
    use std::sync::Arc;
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::time::Duration;

    use reqwest::{Client, Method};
    use serde_json::{Value, json};

    use super::stand_in::{Request, free_port, serve};

    const ROOT_TOKEN: &str = "SENTINEL-token-root";

    const TOKEN_REVIEW: &str = r#"{"apiVersion":"authentication.k8s.io/v1","kind":"TokenReview","status":{"authenticated":true,"user":{"username":"system:serviceaccount:default:myapp","uid":"1","groups":["system:serviceaccounts"]}}}"#;

    // A sync caller may run each read on a runtime of its own: no pooled connection
    // may outlive the runtime that made it.
    #[test]
    fn a_store_serves_reads_from_separate_runtimes() {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        let address = format!("http://{}", listener.local_addr().unwrap());
        std::thread::spawn(move || {
            for conn in listener.incoming() {
                let Ok(mut conn) = conn else { continue };
                std::thread::spawn(move || {
                    use std::io::{Read, Write};
                    let body = r#"{"data":{"data":{"username":"app"}}}"#;
                    let mut buf = [0u8; 4096];
                    // Keep-alive: answer every request on the connection until the client closes it.
                    while matches!(conn.read(&mut buf), Ok(n) if n > 0) {
                        let answer = format!(
                            "HTTP/1.1 200 OK\r\nContent-Length: {}\r\n\r\n{body}",
                            body.len()
                        );
                        if conn.write_all(answer.as_bytes()).is_err() {
                            break;
                        }
                    }
                });
            }
        });
        let dir = Path::new(env!("CARGO_TARGET_TMPDIR")).join("separate-runtimes");
        std::fs::create_dir_all(&dir).unwrap();
        let token_file = dir.join("token");
        std::fs::write(&token_file, "SENTINEL-token-1").unwrap();
        let store = kleidouchos::open(kleidouchos::Config::new(json!({
            "provider": "vault",
            "address": address,
            "auth": { "method": "token", "tokenFile": token_file },
        })))
        .unwrap();
        for _ in 0..5 {
            let runtime = tokio::runtime::Builder::new_current_thread()
                .enable_all()
                .build()
                .unwrap();
            let secret = runtime
                .block_on(store.get("myapp/db", kleidouchos::GetOptions::default()))
                .unwrap();
            assert_eq!(secret.fields().unwrap()["username"], "app");
        }
    }

    // Rust cancels by dropping, which no case can express mid-sign-in: the sign-in
    // shared by every read must survive the read that started it being dropped, and
    // each read keeps its own limit, whether it signs in or waits on another's.
    #[tokio::test]
    async fn a_read_dropped_mid_sign_in_fails_no_other_read() {
        let logins = Arc::new(AtomicU64::new(0));
        let seen = logins.clone();
        let port = serve(move |req| {
            let login = req.path.ends_with("/login");
            let first = login && seen.fetch_add(1, Ordering::SeqCst) == 0;
            async move {
                if first {
                    std::future::pending::<()>().await;
                }
                let answer = match login {
                    true => r#"{"auth":{"client_token":"SENTINEL-token-2"}}"#,
                    false => r#"{"data":{"data":{"username":"app"}}}"#,
                };
                (200, answer.to_owned())
            }
        })
        .await;
        let dir = Path::new(env!("CARGO_TARGET_TMPDIR")).join("dropped-mid-sign-in");
        std::fs::create_dir_all(&dir).unwrap();
        let token_file = dir.join("token");
        std::fs::write(&token_file, "SENTINEL-token-1").unwrap();
        let store = kleidouchos::open(kleidouchos::Config::new(json!({
            "provider": "vault",
            "address": format!("http://127.0.0.1:{port}"),
            "auth": { "method": "kubernetes", "role": "myapp", "tokenFile": token_file },
        })))
        .unwrap();
        let limit = |ms| kleidouchos::GetOptions {
            timeout: Some(Duration::from_millis(ms)),
            ..Default::default()
        };

        // First polled in this order: the first read signs in, the others wait on it.
        let (signer, waiter, patient) = tokio::join!(
            store.get("myapp/db", limit(500)),
            store.get("myapp/db", limit(200)),
            store.get("myapp/db", limit(5000)),
        );
        for stopped in [signer.unwrap_err(), waiter.unwrap_err()] {
            assert!(stopped.is_timeout(), "{stopped}");
        }
        assert_eq!(patient.unwrap().fields().unwrap()["username"], "app");
        assert_eq!(logins.load(Ordering::SeqCst), 2);
    }

    // No store answers so, so no case can: a read with no usable version number is
    // unavailable; version 1 has no earlier one.
    #[tokio::test]
    async fn previous_without_a_version_number_is_unavailable() {
        use kleidouchos::Kind::{NotFound, Unavailable};
        let dir = Path::new(env!("CARGO_TARGET_TMPDIR")).join("previous-without-a-version");
        std::fs::create_dir_all(&dir).unwrap();
        let token_file = dir.join("token");
        std::fs::write(&token_file, "SENTINEL-token-1").unwrap();
        for (metadata, kind) in [
            (json!({}), Unavailable),
            (json!({ "version": null }), Unavailable),
            (json!({ "version": "2" }), Unavailable),
            (json!({ "version": 2.5 }), Unavailable),
            (json!({ "version": true }), Unavailable),
            (json!({ "version": 0 }), Unavailable),
            (json!({ "version": -1 }), Unavailable),
            (json!({ "version": 1 }), NotFound),
        ] {
            let answer = json!({ "data": { "data": {}, "metadata": metadata } });
            let answer = answer.to_string();
            let port = serve(move |_| std::future::ready((200, answer.clone()))).await;
            let store = kleidouchos::open(kleidouchos::Config::new(json!({
                "provider": "vault",
                "address": format!("http://127.0.0.1:{port}"),
                "auth": { "method": "token", "tokenFile": token_file },
            })))
            .unwrap();
            let previous = kleidouchos::GetOptions {
                version: kleidouchos::Version::Previous,
                ..Default::default()
            };
            let err = store.get("myapp/db", previous).await.unwrap_err();
            assert_eq!(err.kind(), Some(kind), "{metadata}: {err}");
        }
    }

    // No case can hand over a client: this one reaches the store only through its proxy.
    #[tokio::test]
    async fn a_supplied_http_client_is_used() {
        let answer = r#"{"data":{"data":{"username":"app"}}}"#;
        let port = serve(|_| std::future::ready((200, answer.to_owned()))).await;
        let proxy = reqwest::Proxy::http(format!("http://127.0.0.1:{port}")).unwrap();
        let client = kleidouchos::vault::HttpClient::builder()
            .proxy(proxy)
            .build()
            .unwrap();
        let dir = Path::new(env!("CARGO_TARGET_TMPDIR")).join("supplied-http-client");
        std::fs::create_dir_all(&dir).unwrap();
        let token_file = dir.join("token");
        std::fs::write(&token_file, "SENTINEL-token-1").unwrap();
        let config = kleidouchos::Config::new(json!({
            "provider": "vault",
            "address": "http://vault.invalid",
            "auth": { "method": "token", "tokenFile": token_file },
        }));
        let store = kleidouchos::open(config.with("httpClient", client)).unwrap();
        let secret = store.get("myapp/db", Default::default()).await.unwrap();
        assert_eq!(secret.fields().unwrap()["username"], "app");
    }

    /// The store in Docker on the host network, its Kubernetes method answered by
    /// a TokenReview stand-in of the test's own, which counts the sign-ins. The
    /// container is removed when this is dropped, pass or fail.
    pub struct Dev {
        container: String,
        address: String,
        reviews: Arc<AtomicU64>,
        http: Client,
    }

    impl Drop for Dev {
        fn drop(&mut self) {
            let _ = Command::new("docker")
                .args(["rm", "-f", &self.container])
                .output();
            let _ = std::fs::remove_dir_all(self.dir());
        }
    }

    impl Dev {
        pub async fn start(which: &str) -> Dev {
            let (image, env) = match which {
                "vault" => ("hashicorp/vault:latest", "VAULT"),
                _ => ("openbao/openbao:latest", "BAO"),
            };
            let reviews = Arc::new(AtomicU64::new(0));
            let counted = reviews.clone();
            let reviewer = serve(move |_| {
                counted.fetch_add(1, Ordering::SeqCst);
                std::future::ready((200, TOKEN_REVIEW.to_owned()))
            })
            .await;
            let port = free_port();
            let dev = Dev {
                container: format!("kleidouchos-rust-{which}-{}", std::process::id()),
                address: format!("http://127.0.0.1:{port}"),
                reviews,
                http: Client::new(),
            };
            let out = Command::new("docker")
                .args([
                    "run",
                    "-d",
                    "--rm",
                    "--name",
                    &dev.container,
                    "--network",
                    "host",
                ])
                .args(["-e", &format!("{env}_DEV_ROOT_TOKEN_ID={ROOT_TOKEN}")])
                .args(["-e", &format!("{env}_DEV_LISTEN_ADDRESS=127.0.0.1:{port}")])
                .args([image, "server", "-dev"])
                .output()
                .unwrap();
            assert!(
                out.status.success(),
                "docker run: {}",
                String::from_utf8_lossy(&out.stderr)
            );
            for i in 0.. {
                if dev.api("GET", "sys/health", None).await.0 == 200 {
                    break;
                }
                assert!(i < 150, "{which} did not come up");
                tokio::time::sleep(Duration::from_millis(200)).await;
            }
            let kv = json!({ "type": "kv", "options": { "version": "2" } });
            dev.must("POST", "sys/mounts/kv", kv).await;
            let policy: String = ["secret", "kv"]
                .map(|m| {
                    format!(
                        r#"path "{m}/data/*" {{ capabilities = ["create", "update", "read"] }}
path "{m}/metadata" {{ capabilities = ["delete", "list"] }}
path "{m}/metadata/*" {{ capabilities = ["delete", "list"] }}
"#
                    )
                })
                .concat();
            dev.must(
                "PUT",
                "sys/policies/acl/kv-write",
                json!({ "policy": policy }),
            )
            .await;
            dev.must(
                "POST",
                "sys/auth/kubernetes",
                json!({ "type": "kubernetes" }),
            )
            .await;
            // OpenBao wants a CA certificate even though the review is plain http.
            let config = json!({
                "kubernetes_host": format!("http://127.0.0.1:{reviewer}"),
                "token_reviewer_jwt": "x",
                "disable_local_ca_jwt": true,
                "disable_iss_validation": true,
                "kubernetes_ca_cert": ca_cert(&dev.container),
            });
            dev.must("POST", "auth/kubernetes/config", config).await;
            let role = json!({
                "bound_service_account_names": "myapp",
                "bound_service_account_namespaces": "default",
                "ttl": "1h",
            });
            let mut writing = role.clone();
            writing["policies"] = json!("kv-write");
            dev.must("POST", "auth/kubernetes/role/myapp", writing)
                .await;
            // Signs in, but may read, write or list nothing.
            dev.must("POST", "auth/kubernetes/role/myapp-denied", role)
                .await;
            dev
        }

        /// Where the cases' token files are kept.
        fn dir(&self) -> PathBuf {
            Path::new(env!("CARGO_TARGET_TMPDIR")).join(&self.container)
        }

        /// Calls the store directly, as root: the status, 0 when unreachable, and the JSON answer.
        async fn api(&self, method: &str, path: &str, body: Option<Value>) -> (u16, Value) {
            let method = Method::from_bytes(method.as_bytes()).unwrap();
            let mut req = self
                .http
                .request(method, format!("{}/v1/{path}", self.address))
                .header("X-Vault-Token", ROOT_TOKEN);
            if let Some(body) = body {
                req = req.body(body.to_string());
            }
            let Ok(resp) = req.send().await else {
                return (0, Value::Null);
            };
            let status = resp.status().as_u16();
            let body = resp.bytes().await.unwrap_or_default();
            (status, serde_json::from_slice(&body).unwrap_or(Value::Null))
        }

        /// Deletes every secret in the mounts `secret` and `kv`, so a case sees only its own.
        async fn empty(&self) {
            let mut folders = vec!["secret/metadata/".to_owned(), "kv/metadata/".to_owned()];
            while let Some(folder) = folders.pop() {
                let (_, listed) = self.api("LIST", &folder, None).await;
                let keys = listed["data"]["keys"].as_array().cloned();
                for key in keys.iter().flatten().filter_map(Value::as_str) {
                    // A name keeps its `%`, `?` and `#`, so they are encoded in the path.
                    let key = key
                        .replace('%', "%25")
                        .replace('?', "%3F")
                        .replace('#', "%23");
                    let path = format!("{folder}{key}");
                    match key.ends_with('/') {
                        true => folders.push(path),
                        false => _ = self.must("DELETE", &path, Value::Null).await,
                    }
                }
            }
        }

        async fn must(&self, method: &str, path: &str, body: Value) -> Value {
            let body = (!body.is_null()).then_some(body);
            let (status, answer) = self.api(method, path, body).await;
            assert!(
                (200..300).contains(&status),
                "{method} {path}: {status} {answer}"
            );
            answer
        }
    }

    /// One case's view of the store, emptied: its mount, its address (the store's,
    /// or a faulty one in front of it) and its token file.
    pub struct Fixture {
        dev: Arc<Dev>,
        mount: String,
        address: String,
        token_file: PathBuf,
        token: Option<String>,
        refuses: bool,
        base: u64,
    }

    impl Fixture {
        pub async fn new(dev: Arc<Dev>, case: &Value, index: usize) -> Fixture {
            dev.empty().await;
            let dir = dev.dir().join(index.to_string());
            std::fs::create_dir_all(&dir).unwrap();
            let mount = case["config"]["mount"].as_str().unwrap_or("secret");
            // Every request on the mount, data and metadata alike; not the sign-in.
            let secrets = format!("/v1/{}/", mount.trim_matches('/'));
            let address = match case["store"].as_str() {
                Some("down") => format!("http://127.0.0.1:{}", free_port()),
                Some("hangs") => {
                    let port = serve(|_| std::future::pending()).await;
                    format!("http://127.0.0.1:{port}")
                }
                Some("errors") => {
                    let (http, upstream) = (dev.http.clone(), dev.address.clone());
                    let port = serve(move |req| {
                        let (http, upstream) = (http.clone(), upstream.clone());
                        let fails = req.path.starts_with(&secrets);
                        async move {
                            if fails {
                                let error = r#"{"errors":["internal error SENTINEL-value"]}"#;
                                return (500, error.to_owned());
                            }
                            forward(&http, &upstream, req).await
                        }
                    })
                    .await;
                    format!("http://127.0.0.1:{port}")
                }
                _ => dev.address.clone(),
            };
            Fixture {
                mount: mount.to_owned(),
                address,
                token_file: dir.join("token"),
                token: case["token"].as_str().map(str::to_owned),
                refuses: case["store"] == "refuses",
                base: dev.reviews.load(Ordering::SeqCst),
                dev,
            }
        }

        pub fn settings(&self) -> Value {
            json!({
                "provider": "vault",
                "address": self.address,
                "auth": { "method": "kubernetes", "role": "myapp", "tokenFile": self.token_file },
            })
        }

        /// Fills the token file for the method the case ended up with: a
        /// service-account token for `kubernetes`, a store's token for `token`.
        pub fn prepare(&self, settings: &mut Value) {
            let kubernetes = settings["auth"]["method"] == "kubernetes";
            let token = match &self.token {
                Some(token) => token.clone(),
                None if kubernetes => fake_jwt(),
                None => ROOT_TOKEN.to_owned(),
            };
            if self.refuses && kubernetes {
                settings["auth"]["role"] = json!("myapp-denied");
            }
            std::fs::write(&self.token_file, token).unwrap();
        }

        /// A key-value store holds fields only, so a case seeds it with JSON objects only.
        pub async fn set(&self, name: &str, value: Vec<u8>) {
            let data = serde_json::from_slice(&value)
                .ok()
                .filter(Value::is_object)
                .unwrap_or_else(|| panic!("a vault seed must be a JSON object: {name:?}"));
            let path = format!("{}/data/{name}", self.mount);
            self.dev.must("POST", &path, json!({ "data": data })).await;
        }

        /// Makes the store refuse every token a Kubernetes sign-in gave, as if each had expired.
        pub async fn revoke_token(&self) {
            let listed = self
                .dev
                .must("LIST", "auth/token/accessors", Value::Null)
                .await;
            for accessor in listed["data"]["keys"].as_array().into_iter().flatten() {
                let body = json!({ "accessor": accessor });
                let token = self
                    .dev
                    .must("POST", "auth/token/lookup-accessor", body.clone())
                    .await;
                let name = token["data"]["display_name"].as_str().unwrap_or_default();
                if name.starts_with("kubernetes-") {
                    self.dev
                        .must("POST", "auth/token/revoke-accessor", body)
                        .await;
                }
            }
        }

        pub fn signins(&self) -> u64 {
            self.dev.reviews.load(Ordering::SeqCst) - self.base
        }
    }

    /// A self-signed certificate made by openssl; any will do.
    fn ca_cert(name: &str) -> String {
        let dir = Path::new(env!("CARGO_TARGET_TMPDIR")).join(format!("{name}-ca"));
        std::fs::create_dir_all(&dir).unwrap();
        let ok = Command::new("openssl")
            .args([
                "req",
                "-x509",
                "-newkey",
                "ec",
                "-pkeyopt",
                "ec_paramgen_curve:prime256v1",
            ])
            .args(["-nodes", "-subj", "/CN=test", "-days", "1", "-keyout"])
            .arg(dir.join("k"))
            .arg("-out")
            .arg(dir.join("c"))
            .output()
            .unwrap()
            .status
            .success();
        assert!(ok, "openssl could not make a certificate");
        let pem = std::fs::read_to_string(dir.join("c")).unwrap();
        std::fs::remove_dir_all(dir).unwrap();
        pem
    }

    /// A service-account token with the claims the Kubernetes method reads. The
    /// store checks it with the TokenReview stand-in, not by its signature.
    fn fake_jwt() -> String {
        let header = json!({ "alg": "RS256", "typ": "JWT" });
        let claims = json!({
            "iss": "kubernetes/serviceaccount",
            "sub": "system:serviceaccount:default:myapp",
            "kubernetes.io": { "namespace": "default", "serviceaccount": { "name": "myapp", "uid": "1" } },
        });
        let part = |v: &Value| base64url(v.to_string().as_bytes());
        format!("{}.{}.{}", part(&header), part(&claims), base64url(b"sig"))
    }

    /// Unpadded base64url.
    fn base64url(bytes: &[u8]) -> String {
        const ALPHABET: &[u8] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        let mut out = String::new();
        for chunk in bytes.chunks(3) {
            let n = chunk
                .iter()
                .enumerate()
                .fold(0u32, |n, (i, &b)| n | u32::from(b) << (16 - 8 * i));
            for i in 0..=chunk.len() {
                out.push(ALPHABET[(n >> (18 - 6 * i) & 63) as usize] as char);
            }
        }
        out
    }

    /// Passes a request on to the store and gives back its answer.
    async fn forward(http: &Client, upstream: &str, req: Request) -> (u16, String) {
        let method = Method::from_bytes(req.method.as_bytes()).unwrap();
        let mut out = http.request(method, format!("{upstream}{}", req.path));
        if let Some(token) = req.token {
            out = out.header("X-Vault-Token", token);
        }
        let resp = out.body(req.body).send().await.unwrap();
        (resp.status().as_u16(), resp.text().await.unwrap())
    }
}

/// AWS Emulator for the aws-secrets-manager provider's cases. scripts/test-rust
/// starts it and sets the SDK's own settings: AWS_ENDPOINT_URL, its credentials
/// file, AWS_REGION, and AWS_CA_BUNDLE, the emulator's certificate authority.
#[cfg(feature = "aws-secrets-manager")]
mod aws {
    use std::sync::Mutex;

    use aws_config::BehaviorVersion;
    use aws_sdk_secretsmanager::Client;
    use aws_sdk_secretsmanager::primitives::Blob;
    use aws_smithy_http_client::tls::rustls_provider::CryptoMode;
    use aws_smithy_http_client::tls::{Provider, TlsContext, TrustStore};
    use aws_smithy_runtime_api::client::http::{
        HttpClient as _, HttpConnector, HttpConnectorFuture, SharedHttpConnector, http_client_fn,
    };
    use aws_smithy_runtime_api::client::orchestrator::HttpRequest;
    use kleidouchos::aws_secrets_manager::HttpClient;
    use serde_json::{Value, json};

    use super::stand_in::{free_port, serve};

    /// Whether AWS Emulator is there. Only KLEIDOUCHOS_NO_DOCKER lets it be missing.
    pub fn emulator() -> bool {
        let there = std::env::var_os("AWS_ENDPOINT_URL").is_some();
        assert!(
            there || std::env::var_os("KLEIDOUCHOS_NO_DOCKER").is_some(),
            "AWS_ENDPOINT_URL is not set: run scripts/test-rust, which starts AWS Emulator"
        );
        there
    }

    // A sync caller may run each read on a runtime of its own: neither the SDK's
    // settings, loaded on the first read, nor a pooled connection may outlive the
    // runtime that made them.
    #[test]
    fn a_store_serves_reads_from_separate_runtimes() {
        if !emulator() {
            return;
        }
        let runtime = || {
            tokio::runtime::Builder::new_current_thread()
                .enable_all()
                .build()
                .unwrap()
        };
        let name = format!("rust-{}-separate-runtimes/myapp/db", std::process::id());
        runtime().block_on(async {
            let create = admin().await.create_secret().name(&name);
            create
                .secret_string(r#"{"username":"app"}"#)
                .send()
                .await
                .unwrap();
        });
        let config = kleidouchos::Config::new(json!({ "provider": "aws-secrets-manager" }));
        let store = kleidouchos::open(config.with("httpClient", trusting())).unwrap();
        for _ in 0..5 {
            let secret = runtime()
                .block_on(store.get(&name, kleidouchos::GetOptions::default()))
                .unwrap();
            assert_eq!(secret.fields().unwrap()["username"], "app");
        }
    }

    // Real AWS answers a delete of a secret already awaiting deletion with
    // InvalidRequestException, as it does a call it refuses for a reason of its
    // own; the emulator gives neither, so a stand-in does, and DescribeSecret
    // tells the two apart.
    #[tokio::test]
    async fn an_invalid_request_is_deleted_or_unavailable_as_describe_secret_says() {
        if !emulator() {
            return;
        }
        let aws = |described: &'static str| async move {
            let port = serve(move |req| {
                std::future::ready(match req.target.as_deref() {
                    Some("secretsmanager.DescribeSecret") => (200, described.to_owned()),
                    _ => (400, r#"{"__type":"InvalidRequestException"}"#.to_owned()),
                })
            })
            .await;
            let config = kleidouchos::Config::new(json!({ "provider": "aws-secrets-manager" }));
            kleidouchos::open(config.with("httpClient", to(port))).unwrap()
        };
        let options = kleidouchos::CallOptions::default();

        let deleted = aws(r#"{"Name":"myapp/db","DeletedDate":1767225600}"#).await;
        deleted.delete("myapp/db", options).await.unwrap();

        let refusing = aws(r#"{"Name":"myapp/db"}"#).await;
        let set = refusing.set("myapp/db", b"v", options).await.unwrap_err();
        let delete = refusing.delete("myapp/db", options).await.unwrap_err();
        for e in [set, delete] {
            assert_eq!(e.kind(), Some(kleidouchos::Kind::Unavailable), "{e}");
        }
    }

    /// One case's view of the emulator: its own name prefix, the HTTP client the
    /// provider is given, and the names it seeded.
    pub struct Fixture {
        pub prefix: String,
        admin: Client,
        /// Trusts the emulator's certificate authority; for a fault, sends every
        /// request to a stand-in of the case's own instead.
        pub client: HttpClient,
        seeded: Mutex<Vec<String>>,
    }

    impl Fixture {
        pub async fn new(case: &Value, index: usize) -> Fixture {
            let client = match case["store"].as_str() {
                Some("down") => to(free_port()),
                Some("hangs") => to(serve(|_| std::future::pending()).await),
                Some("errors") => {
                    let error = r#"{"__type":"InternalServiceError","message":"SENTINEL-value"}"#;
                    to(serve(|_| std::future::ready((500, error.to_owned()))).await)
                }
                _ => trusting(),
            };
            Fixture {
                // The emulator cannot recreate a name an earlier case deleted.
                prefix: format!("rust-{}-{index}/", std::process::id()),
                admin: admin().await,
                client,
                seeded: Mutex::new(Vec::new()),
            }
        }

        pub fn qualify(&self, name: &str) -> String {
            match name {
                "" => String::new(),
                _ => format!("{}{name}", self.prefix),
            }
        }

        /// Text is kept as a SecretString, anything else as a SecretBinary.
        pub async fn set(&self, name: &str, value: Vec<u8>) {
            let name = self.qualify(name);
            let text = std::str::from_utf8(&value)
                .ok()
                .filter(|t| !t.chars().any(|c| c < ' ' && !"\n\r\t".contains(c)))
                .map(str::to_owned);
            let binary = text.is_none().then(|| Blob::new(value));
            if self.seeded.lock().unwrap().contains(&name) {
                let put = self.admin.put_secret_value().secret_id(&name);
                let put = put.set_secret_string(text).set_secret_binary(binary);
                put.send().await.unwrap();
            } else {
                let create = self.admin.create_secret().name(&name);
                let create = create.set_secret_string(text).set_secret_binary(binary);
                create.send().await.unwrap();
                self.seeded.lock().unwrap().push(name);
            }
        }

        /// Schedules the secret for deletion, with the default recovery window.
        pub async fn delete(&self, name: &str) {
            let delete = self.admin.delete_secret().secret_id(self.qualify(name));
            delete.send().await.unwrap();
        }

        /// Deletes what the case seeded, without a recovery window.
        pub async fn clean(&self) {
            let seeded = std::mem::take(&mut *self.seeded.lock().unwrap());
            for name in seeded {
                let delete = self.admin.delete_secret().secret_id(name);
                let _ = delete.force_delete_without_recovery(true).send().await;
            }
        }
    }

    /// A client of the test's own, which seeds and deletes secrets.
    async fn admin() -> Client {
        let loader = aws_config::defaults(BehaviorVersion::latest()).http_client(trusting());
        Client::new(&loader.load().await)
    }

    /// An HTTP client that trusts the emulator's certificate authority, as the
    /// SDK does not read AWS_CA_BUNDLE.
    fn trusting() -> HttpClient {
        let ca = std::env::var_os("AWS_CA_BUNDLE").expect("AWS_CA_BUNDLE is set");
        let trust = TrustStore::empty().with_pem_certificate(std::fs::read(ca).unwrap());
        let tls = TlsContext::builder()
            .with_trust_store(trust)
            .build()
            .unwrap();
        aws_smithy_http_client::Builder::new()
            .tls_provider(Provider::Rustls(CryptoMode::AwsLc))
            .tls_context(tls)
            .build_https()
    }

    /// An HTTP client that sends every request to a stand-in on `port` of
    /// 127.0.0.1, whatever endpoint the SDK's settings name.
    fn to(port: u16) -> HttpClient {
        let inner = trusting();
        http_client_fn(move |settings, components| {
            SharedHttpConnector::new(To(port, inner.http_connector(settings, components)))
        })
    }

    #[derive(Debug)]
    struct To(u16, SharedHttpConnector);

    impl HttpConnector for To {
        fn call(&self, mut request: HttpRequest) -> HttpConnectorFuture {
            request
                .set_uri(format!("http://127.0.0.1:{}/", self.0))
                .unwrap();
            self.1.call(request)
        }
    }
}

/// Servers of the tests' own, standing in for a store or putting one in a fault.
#[cfg(any(feature = "vault", feature = "aws-secrets-manager"))]
mod stand_in {
    use std::sync::Arc;

    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    use tokio::net::{TcpListener, TcpStream};

    pub fn free_port() -> u16 {
        let listener = std::net::TcpListener::bind("127.0.0.1:0").unwrap();
        listener.local_addr().unwrap().port()
    }

    // The vault stand-ins read all but `target`, the aws ones only `target`.
    #[cfg_attr(
        not(all(feature = "vault", feature = "aws-secrets-manager")),
        allow(dead_code)
    )]
    pub struct Request {
        pub method: String,
        pub path: String,
        pub token: Option<String>,
        /// AWS's operation, such as `secretsmanager.DescribeSecret`.
        pub target: Option<String>,
        pub body: Vec<u8>,
    }

    /// Serves HTTP/1.1 on a free port of 127.0.0.1, one request per connection,
    /// each answered with `answer`'s status and JSON, and gives the port.
    pub async fn serve<F, A>(answer: F) -> u16
    where
        F: Fn(Request) -> A + Send + Sync + 'static,
        A: Future<Output = (u16, String)> + Send + 'static,
    {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let answer = Arc::new(answer);
        tokio::spawn(async move {
            while let Ok((mut conn, _)) = listener.accept().await {
                let answer = answer.clone();
                tokio::spawn(async move {
                    let Some(req) = read_request(&mut conn).await else {
                        return;
                    };
                    let (status, body) = answer(req).await;
                    let head = format!(
                        "HTTP/1.1 {status} -\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                        body.len()
                    );
                    let _ = conn.write_all((head + &body).as_bytes()).await;
                });
            }
        });
        port
    }

    async fn read_request(conn: &mut TcpStream) -> Option<Request> {
        let mut buf = Vec::new();
        let mut chunk = [0; 4096];
        let end = loop {
            if let Some(i) = buf.windows(4).position(|w| w == b"\r\n\r\n") {
                break i + 4;
            }
            let n = conn.read(&mut chunk).await.ok().filter(|&n| n > 0)?;
            buf.extend_from_slice(&chunk[..n]);
        };
        let head = String::from_utf8_lossy(&buf[..end]).into_owned();
        let header = |name: &str| {
            head.lines().skip(1).find_map(|line| {
                let (k, v) = line.split_once(':')?;
                k.eq_ignore_ascii_case(name).then(|| v.trim().to_owned())
            })
        };
        let length: usize = header("content-length").map_or(0, |v| v.parse().unwrap());
        let mut body = buf.split_off(end);
        while body.len() < length {
            let n = conn.read(&mut chunk).await.ok().filter(|&n| n > 0)?;
            body.extend_from_slice(&chunk[..n]);
        }
        let mut first = head.split(' ');
        Some(Request {
            method: first.next()?.to_owned(),
            path: first.next()?.to_owned(),
            token: header("x-vault-token"),
            target: header("x-amz-target"),
            body,
        })
    }
}
