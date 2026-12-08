use std::collections::HashMap;
use std::sync::Mutex;
use std::time::{Duration, Instant};

use crate::{BoxFuture, Error, GetOptions, Secret, Store};

/// Keeps each secret `store` reads for `ttl`. A read with [`GetOptions::fresh`]
/// skips the cache and refreshes it. Errors are not kept.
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
}
