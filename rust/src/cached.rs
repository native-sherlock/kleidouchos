use std::collections::HashMap;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use crate::{BoxFuture, CallOptions, Error, GetOptions, Secret, Store, Version};

/// Keeps each secret `store` reads for `ttl`. A read with [`GetOptions::fresh`]
/// skips the cache and refreshes it. Errors are not kept. `set` and `delete` pass
/// through and then drop the name from the cache, so this process reads back what
/// it wrote; `list` and a read of [`Version::Previous`] pass through.
pub fn cached(store: Box<dyn Store>, ttl: Duration) -> Box<dyn Store> {
    Box::new(Cached {
        store,
        ttl,
        entries: Mutex::new(HashMap::new()),
    })
}

struct Cached {
    store: Box<dyn Store>,
    ttl: Duration,
    entries: Mutex<HashMap<String, (Secret, Instant)>>,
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
            if !options.fresh {
                let hit = self.entries.lock().unwrap().get(name).cloned();
                if let Some((secret, read_at)) = hit
                    && read_at.elapsed() < self.ttl
                {
                    return Ok(secret);
                }
            }
            let secret = self.store.get(name, options).await?;
            let entry = (secret.clone(), Instant::now());
            self.entries.lock().unwrap().insert(name.to_owned(), entry);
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
    /// Runs `call`, then drops `name` from the cache, whether the call succeeded or not.
    fn then_forget<'a>(
        &'a self,
        name: &'a str,
        call: BoxFuture<'a, Result<(), Error>>,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let done = call.await;
            self.entries.lock().unwrap().remove(name);
            done
        })
    }
}
