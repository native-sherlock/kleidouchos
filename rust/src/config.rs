use std::any::{Any, type_name};
use std::collections::HashMap;

use serde_json::Value;

use crate::{Error, Kind};

/// A configuration: plain data, a JSON object whose `provider` picks the provider
/// and whose other settings are the provider's own, and the values only code can
/// give, such as a function, added with [`Config::with`].
pub struct Config {
    settings: Value,
    code: HashMap<String, Box<dyn Any + Send + Sync>>,
}

impl Config {
    /// The plain-data settings. Anything but an object holds no settings, so
    /// [`open`](crate::open) refuses it for its missing `provider`.
    pub fn new(settings: Value) -> Self {
        Config {
            settings,
            code: HashMap::new(),
        }
    }

    /// Adds a value that only code can give, of the type the provider documents for `key`.
    pub fn with<T: Any + Send + Sync>(mut self, key: impl Into<String>, value: T) -> Self {
        self.code.insert(key.into(), Box::new(value));
        self
    }

    /// The plain-data setting `key`, None when absent.
    pub fn get(&self, key: &str) -> Option<&Value> {
        self.settings.get(key)
    }

    /// The setting `key` as a string: None when absent or null, and an
    /// `invalid_config` error when it is not a string.
    pub fn string(&self, key: &str) -> Result<Option<&str>, Error> {
        match self.get(key) {
            None | Some(Value::Null) => Ok(None),
            Some(Value::String(s)) => Ok(Some(s)),
            Some(_) => Err(Error::new(
                Kind::InvalidConfig,
                format!("setting {key:?} must be a string"),
            )),
        }
    }

    /// The value given with [`Config::with`] for `key`: None when absent, and an
    /// `invalid_config` error when it is not a `T`, or when the plain data holds
    /// `key` instead, which it cannot hold as a `T`.
    pub fn code<T: Any>(&self, key: &str) -> Result<Option<&T>, Error> {
        let wrong = || {
            Error::new(
                Kind::InvalidConfig,
                format!(
                    "setting {key:?} must be given in code as a {}",
                    type_name::<T>()
                ),
            )
        };
        match self.code.get(key) {
            Some(v) => v.downcast_ref().map(Some).ok_or_else(wrong),
            None if self.get(key).is_some_and(|v| !v.is_null()) => Err(wrong()),
            None => Ok(None),
        }
    }
}
