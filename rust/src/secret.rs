use std::collections::HashMap;
use std::fmt;

use crate::{Error, Kind};

/// A value read from a store. Its `Debug` shows no value.
#[derive(Clone)]
pub struct Secret(Vec<u8>);

impl Secret {
    /// Makes a secret, for providers.
    pub fn new(value: impl Into<Vec<u8>>) -> Self {
        Secret(value.into())
    }

    /// The value as stored.
    pub fn bytes(&self) -> &[u8] {
        &self.0
    }

    /// The value as a map of strings: it must be strict UTF-8 JSON, an object
    /// whose fields are all strings, else the error is `invalid_value`, never an
    /// empty map.
    pub fn fields(&self) -> Result<HashMap<String, String>, Error> {
        // The parser's error is dropped on purpose: it can quote the value.
        std::str::from_utf8(&self.0)
            .ok()
            .and_then(|s| serde_json::from_str(s).ok())
            .ok_or_else(|| {
                Error::new(
                    Kind::InvalidValue,
                    "the value is not a JSON object of strings",
                )
            })
    }
}

impl fmt::Debug for Secret {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str("Secret(redacted)")
    }
}
