//! The `memory` provider, for tests: a map of names to values.

use std::collections::HashMap;
use std::sync::{Arc, RwLock};

use crate::{BoxFuture, CallOptions, Config, Error, GetOptions, Kind, Secret, Store};

/// The map the store reads and writes, shared so that a test can change it, and see
/// the store's changes, between calls.
pub type Values = Arc<RwLock<HashMap<String, Vec<u8>>>>;

/// A store that reads from `values`, and writes to it. Changes to `values` are seen.
pub fn new(values: Values) -> Box<dyn Store> {
    Box::new(Memory(values))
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

struct Memory(Values);

impl Store for Memory {
    fn get<'a>(&'a self, name: &'a str, _: GetOptions) -> BoxFuture<'a, Result<Secret, Error>> {
        let found = self
            .0
            .read()
            .unwrap()
            .get(name)
            .map(|v| Secret::new(v.clone()));
        Box::pin(std::future::ready(found.ok_or_else(|| {
            Error::new(Kind::NotFound, format!("no secret {name:?}"))
        })))
    }

    fn set<'a>(
        &'a self,
        name: &'a str,
        value: &'a [u8],
        _: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            self.0
                .write()
                .unwrap()
                .insert(name.to_owned(), value.to_vec());
            Ok(())
        })
    }

    fn delete<'a>(&'a self, name: &'a str, _: CallOptions) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            self.0.write().unwrap().remove(name);
            Ok(())
        })
    }

    fn list<'a>(&'a self, _: &'a str, _: CallOptions) -> BoxFuture<'a, Result<Vec<String>, Error>> {
        Box::pin(async move { Ok(self.0.read().unwrap().keys().cloned().collect()) })
    }
}
