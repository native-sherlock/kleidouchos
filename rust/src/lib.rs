//! Read, write, delete and list secrets through one small interface, in the store your configuration names.
//!
//! The behaviour follows the specification in the repository's `docs/specification.md`.
//! The `file` and `memory` providers are always in; the feature `vault` adds the
//! [`vault`] provider, also accepted as `openbao`, and the feature
//! `aws-secrets-manager` the [`aws_secrets_manager`] provider. A provider also
//! writes, deletes and lists, with [`Store::set`], [`Store::set_fields`],
//! [`Store::delete`] and [`Store::list`], and reads the value a secret had before
//! its last change, with [`Version::Previous`], where it can; elsewhere these are
//! [`Kind::Unsupported`].
//!
//! ```
//! use kleidouchos::{Config, GetOptions, open};
//! use serde_json::json;
//!
//! # async fn read() -> Result<(), kleidouchos::Error> {
//! let store = open(Config::new(json!({ "provider": "file", "dir": "/run/secrets" })))?;
//! let db = store.get("myapp/db", GetOptions::default()).await?.fields()?;
//! # let _ = db;
//! # Ok(())
//! # }
//! ```

use std::collections::{BTreeMap, HashMap};
use std::error::Error as StdError;
use std::fmt;
use std::future::Future;
use std::pin::Pin;
use std::sync::{Arc, RwLock};
use std::time::Duration;

#[cfg(feature = "aws-secrets-manager")]
pub mod aws_secrets_manager;
mod cached;
mod config;
pub mod file;
pub mod memory;
mod secret;
#[cfg(feature = "vault")]
pub mod vault;
mod watch;

pub use cached::cached;
pub use config::Config;
pub use secret::Secret;
pub use watch::{Watch, WatchOptions, watch};

/// How long a call may take when the caller sets no limit of its own.
const DEFAULT_TIMEOUT: Duration = Duration::from_secs(10);

/// Tells errors apart without reading their messages. Displays as its id, such as `not_found`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum Kind {
    /// The store has no secret by that name, or the name is not one the store accepts.
    NotFound,
    /// The store refused the caller, after one fresh sign-in.
    Denied,
    /// The store could not be reached, or answered with an error of its own, or no
    /// credentials were found to call it with.
    Unavailable,
    /// [`Secret::fields`] was asked of a value that is not a UTF-8 JSON object of
    /// strings, or `set` was given a value the store cannot hold.
    InvalidValue,
    /// The provider does not do this call, such as `list` on a `file` store with `fileFor`.
    Unsupported,
    /// The configuration names a provider that is not registered.
    UnknownProvider,
    /// The configuration is missing a setting or has a wrong one.
    InvalidConfig,
}

impl fmt::Display for Kind {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Kind::NotFound => "not_found",
            Kind::Denied => "denied",
            Kind::Unavailable => "unavailable",
            Kind::InvalidValue => "invalid_value",
            Kind::Unsupported => "unsupported",
            Kind::UnknownProvider => "unknown_provider",
            Kind::InvalidConfig => "invalid_config",
        })
    }
}

/// Every error kleidouchos returns. Its message and source never hold a secret's
/// value or a token.
#[derive(Debug)]
pub struct Error {
    /// None only for a call that ran out of time.
    kind: Option<Kind>,
    message: String,
    source: Option<Box<dyn StdError + Send + Sync>>,
}

impl Error {
    /// Makes an error. The message must not hold a value or a token.
    pub fn new(kind: Kind, message: impl Into<String>) -> Self {
        Error {
            kind: Some(kind),
            message: message.into(),
            source: None,
        }
    }

    /// Keeps `source` as the cause. It must not hold a value or a token either.
    pub fn with_source(mut self, source: impl Into<Box<dyn StdError + Send + Sync>>) -> Self {
        self.source = Some(source.into());
        self
    }

    /// The error's kind; None when the call ran out of time.
    pub fn kind(&self) -> Option<Kind> {
        self.kind
    }

    /// Whether the call ran out of time: the caller's own limit, or 10 seconds.
    pub fn is_timeout(&self) -> bool {
        self.kind.is_none()
    }
}

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self.kind {
            Some(kind) => write!(f, "{kind}: {}", self.message),
            None => f.write_str(&self.message),
        }
    }
}

impl StdError for Error {
    fn source(&self) -> Option<&(dyn StdError + 'static)> {
        self.source.as_deref().map(|s| s as _)
    }
}

/// The optional settings of one read. A read is cancelled by dropping its future.
#[derive(Clone, Copy, Debug, Default)]
pub struct GetOptions {
    /// Skip any cache, as after a failed login, to read the current value.
    pub fresh: bool,
    /// The caller's own limit, in place of the 10 seconds a read gives up after.
    pub timeout: Option<Duration>,
    /// Which value to read: the current one, or the one before it.
    pub version: Version,
}

/// Which of a secret's values a read gives.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash)]
pub enum Version {
    /// The value the secret has now.
    #[default]
    Current,
    /// The value the secret had before its last change, so a reader can try the
    /// old value while a rotation hands over to the new one. A secret with no
    /// earlier value, or whose earlier value the store no longer holds, is
    /// [`Kind::NotFound`]. No cache holds it: it always reads the store.
    Previous,
}

/// The optional settings of a `set`, `delete` or `list`. A call is cancelled by dropping its future.
#[derive(Clone, Copy, Debug, Default)]
pub struct CallOptions {
    /// The caller's own limit, in place of the 10 seconds a call gives up after.
    pub timeout: Option<Duration>,
}

/// The future a [`Store`] returns, boxed so that a store can be a trait object.
pub type BoxFuture<'a, T> = Pin<Box<dyn Future<Output = T> + Send + 'a>>;

/// Reads secrets by name, and writes, deletes and lists them where the provider
/// can. A provider that cannot leaves the other methods out: their default bodies
/// answer [`Kind::Unsupported`]. Dropping a call's future cancels the call.
pub trait Store: Send + Sync {
    /// Reads the secret `name`. The store [`open`] returns never asks a provider for
    /// [`Version::Previous`] here: it calls [`Store::get_previous`] instead.
    fn get<'a>(
        &'a self,
        name: &'a str,
        options: GetOptions,
    ) -> BoxFuture<'a, Result<Secret, Error>>;

    /// Reads the value the secret `name` had before its last change.
    fn get_previous<'a>(&'a self, name: &'a str) -> BoxFuture<'a, Result<Secret, Error>> {
        let _ = name;
        unsupported("previous")
    }

    /// Stores `value` under `name`, creating the secret or replacing its value.
    fn set<'a>(
        &'a self,
        name: &'a str,
        value: &'a [u8],
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        let _ = (name, value, options);
        unsupported("set")
    }

    /// Stores `fields` under `name` as their JSON object, which [`Secret::fields`] reads back.
    fn set_fields<'a>(
        &'a self,
        name: &'a str,
        fields: &'a HashMap<String, String>,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let value = serde_json::to_vec(fields).expect("a map of strings is JSON");
            self.set(name, &value, options).await
        })
    }

    /// Removes the secret `name`. Removing one the store does not hold is not an error.
    fn delete<'a>(
        &'a self,
        name: &'a str,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        let _ = (name, options);
        unsupported("delete")
    }

    /// Every name the store holds that begins with `prefix`. A provider may give more
    /// names, in any order: the store [`open`] returns keeps those that begin with
    /// `prefix`, exactly, and sorts them by their UTF-8 bytes.
    fn list<'a>(
        &'a self,
        prefix: &'a str,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<Vec<String>, Error>> {
        let _ = (prefix, options);
        unsupported("list")
    }
}

fn unsupported<'a, T: Send + 'a>(call: &str) -> BoxFuture<'a, Result<T, Error>> {
    let error = Error::new(
        Kind::Unsupported,
        format!("the provider does not do {call}"),
    );
    Box::pin(std::future::ready(Err(error)))
}

type Factory = Arc<dyn Fn(&Config) -> Result<Box<dyn Store>, Error> + Send + Sync>;

static PROVIDERS: RwLock<BTreeMap<String, Factory>> = RwLock::new(BTreeMap::new());

/// Adds a provider, so another store can be supported without changing kleidouchos.
/// A later registration of the same id replaces the earlier one, built-ins included.
pub fn register(
    id: impl Into<String>,
    factory: impl Fn(&Config) -> Result<Box<dyn Store>, Error> + Send + Sync + 'static,
) {
    PROVIDERS
        .write()
        .unwrap()
        .insert(id.into(), Arc::new(factory));
}

/// Builds the store the configuration's `provider` names. Its calls give up after
/// 10 seconds unless the caller sets [`GetOptions::timeout`] or
/// [`CallOptions::timeout`]; an empty name is `not_found` without asking the provider.
pub fn open(config: Config) -> Result<Box<dyn Store>, Error> {
    let id = config
        .string("provider")?
        .filter(|id| !id.is_empty())
        .ok_or_else(|| Error::new(Kind::InvalidConfig, r#"missing setting "provider""#))?;
    // Cloned out so a factory runs without the lock held.
    let registered = PROVIDERS.read().unwrap().get(id).cloned();
    let store = match (registered, id) {
        (Some(factory), _) => factory(&config)?,
        (None, "file") => file::from_config(&config)?,
        (None, "memory") => memory::from_config(&config)?,
        #[cfg(feature = "vault")]
        (None, "vault" | "openbao") => vault::from_config(&config)?,
        #[cfg(feature = "aws-secrets-manager")]
        (None, "aws-secrets-manager") => aws_secrets_manager::from_config(&config)?,
        _ => {
            return Err(Error::new(
                Kind::UnknownProvider,
                format!("no provider {id:?} is registered"),
            ));
        }
    };
    Ok(Box::new(Limited(store)))
}

/// Refuses an empty name before the provider is asked, stops a call at its limit,
/// and keeps a list to its prefix, sorted.
struct Limited(Box<dyn Store>);

impl Store for Limited {
    fn get<'a>(
        &'a self,
        name: &'a str,
        options: GetOptions,
    ) -> BoxFuture<'a, Result<Secret, Error>> {
        Box::pin(async move {
            named(name)?;
            let read = match options.version {
                Version::Current => self.0.get(name, options),
                Version::Previous => self.0.get_previous(name),
            };
            within(options.timeout, read).await
        })
    }

    fn get_previous<'a>(&'a self, name: &'a str) -> BoxFuture<'a, Result<Secret, Error>> {
        let previous = GetOptions {
            version: Version::Previous,
            ..Default::default()
        };
        self.get(name, previous)
    }

    fn set<'a>(
        &'a self,
        name: &'a str,
        value: &'a [u8],
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            named(name)?;
            within(options.timeout, self.0.set(name, value, options)).await
        })
    }

    fn set_fields<'a>(
        &'a self,
        name: &'a str,
        fields: &'a HashMap<String, String>,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            named(name)?;
            within(options.timeout, self.0.set_fields(name, fields, options)).await
        })
    }

    fn delete<'a>(
        &'a self,
        name: &'a str,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            named(name)?;
            within(options.timeout, self.0.delete(name, options)).await
        })
    }

    fn list<'a>(
        &'a self,
        prefix: &'a str,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<Vec<String>, Error>> {
        Box::pin(async move {
            let mut names = within(options.timeout, self.0.list(prefix, options)).await?;
            names.retain(|name| name.starts_with(prefix));
            // A str orders by its UTF-8 bytes.
            names.sort_unstable();
            Ok(names)
        })
    }
}

fn named(name: &str) -> Result<(), Error> {
    match name {
        "" => Err(Error::new(Kind::NotFound, "a secret's name is empty")),
        _ => Ok(()),
    }
}

async fn within<T>(
    limit: Option<Duration>,
    call: impl Future<Output = Result<T, Error>>,
) -> Result<T, Error> {
    let limit = limit.unwrap_or(DEFAULT_TIMEOUT);
    tokio::time::timeout(limit, call).await.unwrap_or_else(|_| {
        Err(Error {
            kind: None,
            message: format!("the call ran out of time after {limit:?}"),
            source: None,
        })
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    use tokio::time::Instant;

    /// A store that never answers. Each read holds a clone of the `Arc` while it runs.
    struct NeverAnswers(Arc<()>);

    impl Store for NeverAnswers {
        fn get<'a>(&'a self, _: &'a str, _: GetOptions) -> BoxFuture<'a, Result<Secret, Error>> {
            let reading = self.0.clone();
            Box::pin(async move {
                let _reading = reading;
                std::future::pending().await
            })
        }

        fn get_previous<'a>(&'a self, _: &'a str) -> BoxFuture<'a, Result<Secret, Error>> {
            Box::pin(std::future::pending())
        }

        fn set<'a>(
            &'a self,
            _: &'a str,
            _: &'a [u8],
            _: CallOptions,
        ) -> BoxFuture<'a, Result<(), Error>> {
            Box::pin(std::future::pending())
        }

        fn delete<'a>(&'a self, _: &'a str, _: CallOptions) -> BoxFuture<'a, Result<(), Error>> {
            Box::pin(std::future::pending())
        }

        fn list<'a>(
            &'a self,
            _: &'a str,
            _: CallOptions,
        ) -> BoxFuture<'a, Result<Vec<String>, Error>> {
            Box::pin(std::future::pending())
        }
    }

    // The paused clock jumps to the next timer once nothing else can run, so 10 seconds cost nothing.
    #[tokio::test(start_paused = true)]
    async fn a_read_the_store_never_answers_stops() {
        let reads = Arc::new(());
        let r = reads.clone();
        register("never-answers", move |_| {
            Ok(Box::new(NeverAnswers(r.clone())))
        });
        let store = open(Config::new(json!({ "provider": "never-answers" }))).unwrap();

        for (timeout, limit, version) in [
            (
                Some(Duration::from_millis(500)),
                Duration::from_millis(500),
                Version::Current,
            ),
            (None, DEFAULT_TIMEOUT, Version::Current),
            (
                Some(Duration::from_millis(500)),
                Duration::from_millis(500),
                Version::Previous,
            ),
            (None, DEFAULT_TIMEOUT, Version::Previous),
        ] {
            let start = Instant::now();
            let options = GetOptions {
                timeout,
                version,
                ..Default::default()
            };
            let err = store.get("myapp/db", options).await.unwrap_err();
            assert!(err.is_timeout() && err.kind().is_none(), "{err}");
            let elapsed = start.elapsed();
            assert!(
                elapsed >= limit && elapsed < limit + Duration::from_millis(50),
                "{elapsed:?}"
            );
        }

        let limit = CallOptions {
            timeout: Some(Duration::from_millis(500)),
        };
        let fields = HashMap::new();
        let stopped = [
            store.set("myapp/db", b"v", limit).await.err(),
            store.set_fields("myapp/db", &fields, limit).await.err(),
            store.delete("myapp/db", limit).await.err(),
            store.list("", limit).await.err(),
        ];
        for (call, err) in ["set", "set_fields", "delete", "list"].iter().zip(stopped) {
            assert!(err.is_some_and(|e| e.is_timeout()), "{call} did not stop");
        }

        let empty = store.get("", GetOptions::default()).await.unwrap_err();
        assert_eq!(empty.kind(), Some(Kind::NotFound), "asked the store");
        let empty = store.get_previous("").await.unwrap_err();
        assert_eq!(
            empty.kind(),
            Some(Kind::NotFound),
            "asked the store for previous"
        );
        let empty = store.set("", b"v", limit).await.unwrap_err();
        assert_eq!(empty.kind(), Some(Kind::NotFound), "asked the store to set");
        let empty = store.delete("", limit).await.unwrap_err();
        assert_eq!(
            empty.kind(),
            Some(Kind::NotFound),
            "asked the store to delete"
        );

        let idle = Arc::strong_count(&reads);
        let mut read = store.get("myapp/db", GetOptions::default());
        assert!(
            tokio::time::timeout(Duration::from_millis(1), &mut read)
                .await
                .is_err()
        );
        assert_eq!(Arc::strong_count(&reads), idle + 1, "the store is reading");
        drop(read);
        assert_eq!(
            Arc::strong_count(&reads),
            idle,
            "dropping the read stops the store's"
        );
    }

    #[cfg(not(feature = "vault"))]
    #[test]
    fn vault_is_unknown_without_its_feature() {
        for id in ["vault", "openbao"] {
            let kind = open(Config::new(json!({ "provider": id })))
                .err()
                .and_then(|e| e.kind());
            assert_eq!(kind, Some(Kind::UnknownProvider), "{id}");
        }
    }

    #[cfg(not(feature = "aws-secrets-manager"))]
    #[test]
    fn aws_secrets_manager_is_unknown_without_its_feature() {
        let config = Config::new(json!({ "provider": "aws-secrets-manager" }));
        let kind = open(config).err().and_then(|e| e.kind());
        assert_eq!(kind, Some(Kind::UnknownProvider));
    }

    // A value given in code is downcast to one type, so a near miss must fail loudly.
    #[test]
    fn a_code_only_setting_given_wrong_is_invalid_config() {
        let refused = |config: Config| {
            let kind = open(config).err().and_then(|e| e.kind());
            assert_eq!(kind, Some(Kind::InvalidConfig));
        };
        let memory = Config::new(json!({ "provider": "memory" }));
        refused(memory.with(
            "values",
            std::collections::HashMap::<String, Vec<u8>>::new(),
        ));
        let file = json!({ "provider": "file", "dir": "/run/secrets", "fileFor": "myapp.db" });
        refused(Config::new(file));
        #[cfg(feature = "vault")]
        refused(
            Config::new(json!({
                "provider": "vault",
                "address": "http://vault.example",
                "auth": { "method": "token", "tokenFile": "/run/secrets/token" },
            }))
            .with("httpClient", Arc::new(vault::HttpClient::new())),
        );
        #[cfg(feature = "aws-secrets-manager")]
        refused(
            Config::new(json!({ "provider": "aws-secrets-manager" }))
                .with("httpClient", aws_config::SdkConfig::builder().build()),
        );
    }

    // This replacement still opens memory's store, so tests running alongside see no change.
    #[test]
    fn register_replaces_a_built_in() {
        static OPENED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
        register("memory", |config| {
            OPENED.store(true, std::sync::atomic::Ordering::SeqCst);
            memory::from_config(config)
        });
        open(Config::new(json!({ "provider": "memory" }))).unwrap();
        assert!(OPENED.load(std::sync::atomic::Ordering::SeqCst));
    }
}
