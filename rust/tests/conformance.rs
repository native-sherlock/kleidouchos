//! Runs the cases in ../conformance against the memory and file providers, as
//! conformance/README.md describes.

use std::collections::HashMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::{Arc, RwLock};
use std::time::{Duration, Instant};

use kleidouchos::{Config, Error, GetOptions, Store, cached, file, memory, open};
use serde_json::{Value, json};
use tokio::task::JoinSet;

const MARKERS: [&str; 2] = ["SENTINEL-value", "SENTINEL-token"];

/// One case's store, seeded.
enum Fixture {
    Memory(memory::Values),
    File {
        dir: PathBuf,
        file_for: Option<HashMap<String, String>>,
    },
}

impl Fixture {
    fn memory(case: &Value) -> Self {
        let values: memory::Values = Arc::new(RwLock::new(HashMap::new()));
        let fx = Fixture::Memory(values);
        for (name, v) in entries(&case["seed"]) {
            fx.set(&name, v);
        }
        fx
    }

    fn file(case: &Value, index: usize) -> Self {
        let root = Path::new(env!("CARGO_TARGET_TMPDIR"))
            .join("conformance-file")
            .join(index.to_string());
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
        let fx = Fixture::File { dir, file_for };
        for (name, v) in entries(&case["seed"]) {
            fx.set(&name, v);
        }
        fx
    }

    /// The fixture's own settings with the case's merged over them, then the code-only values.
    fn config(&self, over: &Value) -> Config {
        let mut settings = match self {
            Fixture::Memory(_) => json!({ "provider": "memory" }),
            Fixture::File { dir, .. } => json!({ "provider": "file", "dir": dir }),
        };
        merge(&mut settings, over);
        let config = Config::new(settings);
        match self {
            Fixture::Memory(values) => config.with("values", values.clone()),
            Fixture::File {
                file_for: Some(map),
                ..
            } => {
                let map = map.clone();
                let file_for: file::FileFor =
                    Arc::new(move |n: &str| map.get(n).cloned().unwrap_or_else(|| n.to_owned()));
                config.with("fileFor", file_for)
            }
            Fixture::File { .. } => config,
        }
    }

    fn set(&self, name: &str, value: Vec<u8>) {
        match self {
            Fixture::Memory(values) => {
                values.write().unwrap().insert(name.to_owned(), value);
            }
            Fixture::File { dir, .. } => write(&dir.join(name), &value),
        }
    }
}

fn write(path: &Path, value: &[u8]) {
    fs::create_dir_all(path.parent().unwrap()).unwrap();
    fs::write(path, value).unwrap();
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

    let (mut passed, mut skipped, mut failed) = (0, Vec::new(), Vec::new());
    for (i, case) in cases.iter().enumerate() {
        let fx = match provider {
            "memory" => Fixture::memory(case),
            _ => Fixture::file(case, i),
        };
        let name = case["name"].as_str().unwrap();
        match run_case(case, &fx).await {
            Outcome::Passed => passed += 1,
            Outcome::Skipped(why) => skipped.push(format!("{name}: {why}")),
            Outcome::Failed(why) => failed.push(format!("{name}: {why}")),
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
    for (i, step) in case["steps"].as_array().into_iter().flatten().enumerate() {
        if let Some(set) = step.get("set") {
            for (name, v) in entries(set) {
                fx.set(&name, v);
            }
        } else if step.get("delete").is_some() {
            return Outcome::Skipped(format!("step {i}: the fixture cannot delete"));
        } else if step.get("revoke_token").is_some() {
            return Outcome::Skipped(format!("step {i}: the fixture holds no token"));
        } else if step.get("get").is_some() {
            let n = step["concurrent"].as_u64().unwrap_or(1);
            let mut reads = JoinSet::new();
            for _ in 0..n {
                let (store, step) = (store.clone(), step.clone());
                reads.spawn(async move { read(&*store, &step).await });
            }
            if let Some(Err(why)) = reads.join_all().await.into_iter().find(Result::is_err) {
                return Outcome::Failed(format!("step {i}: {why}"));
            }
        }
    }
    Outcome::Passed
}

fn outcome(r: Result<(), String>) -> Outcome {
    r.map_or_else(Outcome::Failed, |()| Outcome::Passed)
}

async fn read(store: &dyn Store, step: &Value) -> Result<(), String> {
    let name = step["get"].as_str().unwrap();
    let options = GetOptions {
        fresh: step["fresh"] == true,
        timeout: step["limitMs"].as_u64().map(Duration::from_millis),
    };
    let expect = &step["expect"];
    let read = store.get(name, options);
    if step["signal"] == "cancelled" {
        // Rust cancels a read by dropping it; one dropped before it is polled never ran.
        drop(read);
        return if expect["stopped"] == true {
            Ok(())
        } else {
            Err("a cancelled read cannot meet this expectation".into())
        };
    }
    let start = Instant::now();
    let result = read.await;
    let elapsed = start.elapsed();
    if expect["stopped"] == true {
        let e = result.err().ok_or("want the read stopped, got a secret")?;
        no_secret(&e)?;
        if !e.is_timeout() {
            return Err(format!("want the read stopped, got {e}"));
        }
        let ms = elapsed.as_millis() as u64;
        let range = &expect["elapsedMs"];
        if range.is_object()
            && !(range["min"].as_u64() <= Some(ms) && Some(ms) <= range["max"].as_u64())
        {
            return Err(format!("stopped after {ms} ms, want {range}"));
        }
        return Ok(());
    }
    if let Some(kind) = expect["error"].as_str() {
        return match result {
            Ok(_) => Err(format!("want error {kind}, got a secret")),
            Err(e) => want_kind(&e, kind),
        };
    }
    let secret = result.map_err(|e| format!("unexpected error: {e}"))?;
    if let Some(kind) = expect["fieldsError"].as_str() {
        return match secret.fields() {
            Ok(_) => Err(format!("want fields error {kind}, got fields")),
            Err(e) => want_kind(&e, kind),
        };
    }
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
