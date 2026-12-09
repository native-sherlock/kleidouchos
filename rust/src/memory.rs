//! The `memory` provider, for tests: a map of names to values.

use std::collections::HashMap;
use std::sync::{Arc, Mutex, RwLock};

use crate::{BoxFuture, CallOptions, Config, Error, GetOptions, Kind, Secret, Store, Version};

/// The map the store reads and writes, shared so that a test can change it, and see
/// the store's changes, between calls.
pub type Values = Arc<RwLock<HashMap<String, Vec<u8>>>>;

/// A store that reads from `values`, and writes to it. Changes to `values` are seen.
/// Its previous value of a name is the value the last `set` through the store
/// replaced; `delete` drops it, and a change made to `values` directly records none.
pub fn new(values: Values) -> Box<dyn Store> {
    Box::new(Memory {
        values,
        previous: Mutex::default(),
    })
}

/// The setting `values`, given in code as a [`Values`], is optional: without it,
/// the store is empty.
pub(crate) fn from_config(config: &Config) -> Result<Box<dyn Store>, Error> {
    let values = config
        .code::<Values>("values")?
        .cloned()
        .unwrap_or_default();
    Ok(new(values))
}

struct Memory {
    values: Values,
    /// For each name, the value the last `set` replaced. Changed only with `values` locked.
    previous: Mutex<HashMap<String, Vec<u8>>>,
}

impl Store for Memory {
    fn get<'a>(
        &'a self,
        name: &'a str,
        options: GetOptions,
    ) -> BoxFuture<'a, Result<Secret, Error>> {
        // This store is public without the core around it, which would route this.
        if options.version == Version::Previous {
            return self.get_previous(name);
        }
        let found = self
            .values
            .read()
            .unwrap()
            .get(name)
            .map(|v| Secret::new(v.clone()));
        Box::pin(std::future::ready(found.ok_or_else(|| {
            Error::new(Kind::NotFound, format!("no secret {name:?}"))
        })))
    }

    fn get_previous<'a>(&'a self, name: &'a str) -> BoxFuture<'a, Result<Secret, Error>> {
        let found = self
            .previous
            .lock()
            .unwrap()
            .get(name)
            .map(|v| Secret::new(v.clone()));
        Box::pin(std::future::ready(found.ok_or_else(|| {
            Error::new(Kind::NotFound, format!("no previous value of {name:?}"))
        })))
    }

    fn set<'a>(
        &'a self,
        name: &'a str,
        value: &'a [u8],
        _: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let mut values = self.values.write().unwrap();
            let mut previous = self.previous.lock().unwrap();
            match values.insert(name.to_owned(), value.to_vec()) {
                Some(replaced) => previous.insert(name.to_owned(), replaced),
                None => previous.remove(name),
            };
            Ok(())
        })
    }

    fn delete<'a>(&'a self, name: &'a str, _: CallOptions) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let mut values = self.values.write().unwrap();
            self.previous.lock().unwrap().remove(name);
            values.remove(name);
            Ok(())
        })
    }

    fn list<'a>(&'a self, _: &'a str, _: CallOptions) -> BoxFuture<'a, Result<Vec<String>, Error>> {
        Box::pin(async move { Ok(self.values.read().unwrap().keys().cloned().collect()) })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn the_store_new_gives_reads_the_previous_value_with_get() {
        let store = new(Values::default());
        let options = CallOptions::default();
        store.set("myapp/db", b"one", options).await.unwrap();
        store.set("myapp/db", b"two", options).await.unwrap();
        let previous = GetOptions {
            version: Version::Previous,
            ..Default::default()
        };
        let secret = store.get("myapp/db", previous).await.unwrap();
        assert_eq!(secret.bytes(), b"one");
    }

    // A set replaces nothing when the map no longer holds the name, so it leaves no previous.
    #[tokio::test]
    async fn a_set_of_a_name_the_map_no_longer_holds_clears_previous() {
        let values = Values::default();
        let store = new(values.clone());
        let options = CallOptions::default();
        store.set("myapp/db", b"one", options).await.unwrap();
        store.set("myapp/db", b"two", options).await.unwrap();
        assert_eq!(
            store.get_previous("myapp/db").await.unwrap().bytes(),
            b"one"
        );

        values.write().unwrap().remove("myapp/db");
        store.set("myapp/db", b"three", options).await.unwrap();
        let gone = store.get_previous("myapp/db").await.unwrap_err();
        assert_eq!(gone.kind(), Some(Kind::NotFound));
    }
}
