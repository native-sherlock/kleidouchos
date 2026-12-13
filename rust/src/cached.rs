use std::collections::HashMap;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use crate::{BoxFuture, CallOptions, Error, GetOptions, Secret, Store, Version};

/// Keeps each secret `store` reads for `ttl`. A read with [`GetOptions::fresh`]
/// skips the cache and refreshes it. Errors are not kept. `set` and `delete` pass
/// through and then drop the name from the cache, so this process reads back what
/// it wrote: a read that was under way when one ended does not fill the cache.
/// `list` and a read of [`Version::Previous`] pass through.
pub fn cached(store: Box<dyn Store>, ttl: Duration) -> Box<dyn Store> {
    Box::new(Cached {
        store,
        ttl,
        cache: Mutex::default(),
    })
}

struct Cached {
    store: Box<dyn Store>,
    ttl: Duration,
    cache: Mutex<Cache>,
}

#[derive(Default)]
struct Cache {
    /// Each name's secret, and when it was read.
    entries: HashMap<String, (Secret, Instant)>,
    /// The sets and deletes that have ended, so a read can tell one ended while it ran.
    writes: u64,
}

impl Store for Cached {
    fn get<'a>(
        &'a self,
        name: &'a str,
        options: GetOptions,
    ) -> BoxFuture<'a, Result<Secret, Error>> {
        if options.version == Version::Previous {
            return self.store.get(name, options);
        }
        Box::pin(async move {
            let started = {
                let cache = self.cache.lock().unwrap();
                if !options.fresh
                    && let Some((secret, read_at)) = cache.entries.get(name)
                    && read_at.elapsed() < self.ttl
                {
                    return Ok(secret.clone());
                }
                cache.writes
            };
            let secret = self.store.get(name, options).await?;
            let mut cache = self.cache.lock().unwrap();
            // A set or delete that ended meanwhile may have replaced what this read got.
            if cache.writes == started {
                let entry = (secret.clone(), Instant::now());
                cache.entries.insert(name.to_owned(), entry);
            }
            Ok(secret)
        })
    }

    fn get_previous<'a>(&'a self, name: &'a str) -> BoxFuture<'a, Result<Secret, Error>> {
        self.store.get_previous(name)
    }

    fn set<'a>(
        &'a self,
        name: &'a str,
        value: &'a [u8],
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        self.then_forget(name, self.store.set(name, value, options))
    }

    fn set_fields<'a>(
        &'a self,
        name: &'a str,
        fields: &'a HashMap<String, String>,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        self.then_forget(name, self.store.set_fields(name, fields, options))
    }

    fn delete<'a>(
        &'a self,
        name: &'a str,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        self.then_forget(name, self.store.delete(name, options))
    }

    fn list<'a>(
        &'a self,
        prefix: &'a str,
        options: CallOptions,
    ) -> BoxFuture<'a, Result<Vec<String>, Error>> {
        self.store.list(prefix, options)
    }
}

impl Cached {
    /// Runs `call`, then counts it and drops `name` from the cache, whether the call
    /// succeeded, failed or was dropped before it ended.
    fn then_forget<'a>(
        &'a self,
        name: &'a str,
        call: BoxFuture<'a, Result<(), Error>>,
    ) -> BoxFuture<'a, Result<(), Error>> {
        let forget = Forget {
            cache: &self.cache,
            name,
        };
        Box::pin(async move {
            let _forget = forget;
            call.await
        })
    }
}

/// Counts a set or delete and drops its name from the cache when it is dropped: when
/// the call ends, or is itself dropped, as it may have reached the store.
struct Forget<'a> {
    cache: &'a Mutex<Cache>,
    name: &'a str,
}

impl Drop for Forget<'_> {
    fn drop(&mut self) {
        // No unwrap: a panic here, while a panic unwinds, would abort.
        if let Ok(mut cache) = self.cache.lock() {
            cache.writes += 1;
            cache.entries.remove(self.name);
        }
    }
}

#[cfg(test)]
mod tests {
    use std::task::Poll;

    use tokio::sync::oneshot;

    use super::*;

    /// A store of one value. A read started while `hold` is set waits for the value it
    /// is sent; with `hold_sets`, a set stores its value and never answers.
    struct Held {
        value: Mutex<Vec<u8>>,
        hold: Mutex<Option<oneshot::Receiver<Secret>>>,
        hold_sets: bool,
    }

    impl Store for Held {
        fn get<'a>(&'a self, _: &'a str, _: GetOptions) -> BoxFuture<'a, Result<Secret, Error>> {
            let held = self.hold.lock().unwrap().take();
            let value = Secret::new(self.value.lock().unwrap().clone());
            Box::pin(async move {
                match held {
                    Some(held) => Ok(held.await.unwrap()),
                    None => Ok(value),
                }
            })
        }

        fn set<'a>(
            &'a self,
            _: &'a str,
            value: &'a [u8],
            _: CallOptions,
        ) -> BoxFuture<'a, Result<(), Error>> {
            Box::pin(async move {
                *self.value.lock().unwrap() = value.to_vec();
                if self.hold_sets {
                    std::future::pending::<()>().await;
                }
                Ok(())
            })
        }
    }

    /// Polls `call` once, so it starts.
    async fn poll_once<T>(call: &mut BoxFuture<'_, T>) -> Poll<T> {
        std::future::poll_fn(|cx| Poll::Ready(call.as_mut().poll(cx))).await
    }

    #[tokio::test]
    async fn a_read_that_ends_after_a_set_leaves_the_cache_empty() {
        let (release, hold) = oneshot::channel();
        let held = Held {
            value: Mutex::new(b"one".to_vec()),
            hold: Mutex::new(Some(hold)),
            hold_sets: false,
        };
        let store = cached(Box::new(held), Duration::from_secs(60));

        let mut read = store.get("myapp/db", GetOptions::default());
        assert!(poll_once(&mut read).await.is_pending());
        let options = CallOptions::default();
        store.set("myapp/db", b"two", options).await.unwrap();
        release.send(Secret::new("one")).unwrap();
        assert_eq!(read.await.unwrap().bytes(), b"one");

        let secret = store.get("myapp/db", GetOptions::default()).await.unwrap();
        assert_eq!(secret.bytes(), b"two");
    }

    // Rust cancels a call by dropping it: a set dropped before the store answers may
    // have stored its value, so it still drops the name.
    #[tokio::test]
    async fn a_set_dropped_before_it_ends_leaves_the_cache_empty() {
        let held = Held {
            value: Mutex::new(b"one".to_vec()),
            hold: Mutex::new(None),
            hold_sets: true,
        };
        let store = cached(Box::new(held), Duration::from_secs(60));
        let secret = store.get("myapp/db", GetOptions::default()).await.unwrap();
        assert_eq!(secret.bytes(), b"one");

        let mut set = store.set("myapp/db", b"two", CallOptions::default());
        assert!(poll_once(&mut set).await.is_pending());
        drop(set);

        let secret = store.get("myapp/db", GetOptions::default()).await.unwrap();
        assert_eq!(secret.bytes(), b"two");
    }
}
