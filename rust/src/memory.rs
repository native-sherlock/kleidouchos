//! The `memory` provider, for tests: a map of names to values.

use std::collections::HashMap;
use std::sync::{Arc, RwLock};

use crate::{BoxFuture, Config, Error, GetOptions, Kind, Secret, Store};

/// The map the store reads from, shared so that a test can change it between reads.
pub type Values = Arc<RwLock<HashMap<String, Vec<u8>>>>;

/// A store that reads from `values`. Changes to `values` are seen.
pub fn new(values: Values) -> Box<dyn Store> {
    Box::new(Memory(values))
}

/// The setting `values`, given in code as a [`Values`], is required.
pub(crate) fn from_config(config: &Config) -> Result<Box<dyn Store>, Error> {
    let values = config
        .code::<Values>("values")?
        .ok_or_else(|| Error::new(Kind::InvalidConfig, r#"missing setting "values""#))?;
    Ok(new(values.clone()))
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
}
