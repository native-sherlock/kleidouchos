use std::borrow::Borrow;
use std::time::Duration;

use tokio::time::Instant;

use crate::{Error, GetOptions, Kind, Secret, Store};

/// How long a watch waits between reads when its options set no interval.
const DEFAULT_INTERVAL: Duration = Duration::from_secs(60);

/// The optional settings of a [`watch`].
#[derive(Clone, Copy, Debug, Default)]
pub struct WatchOptions {
    /// How long after one read ends the next begins; zero means 60 seconds.
    pub interval: Duration,
}

/// Follows the secret `name` in `store`. It reads it at once, then again every
/// [`WatchOptions::interval`], each read [`GetOptions::fresh`], so no cache hides
/// a change. It gives the current value first, then each value whose bytes differ
/// from the last one it gave. A secret the store does not hold is given once, as
/// an error of kind [`Kind::NotFound`], and the watch goes on. A read that is
/// [`Kind::Unavailable`], or that runs out of time, gives nothing. Any other error
/// is the last event. The watch reads while [`Watch::next`] is awaited, and
/// dropping it stops it. `store` is the store [`open`](crate::open) returns, or an
/// `Arc` of one, or any `&dyn Store`.
///
/// ```
/// use std::time::Duration;
/// use kleidouchos::{Config, Kind, WatchOptions, open, watch};
/// use serde_json::json;
///
/// # async fn follow() -> Result<(), kleidouchos::Error> {
/// let store = open(Config::new(json!({ "provider": "file", "dir": "/run/secrets" })))?;
/// let interval = Duration::from_secs(30);
/// let mut db = watch(&store, "myapp/db", WatchOptions { interval });
/// while let Some(event) = db.next().await {
///     match event {
///         Ok(secret) => {
///             let fields = secret.fields()?;
///             # let _ = fields;
///         }
///         Err(e) if e.kind() == Some(Kind::NotFound) => {}
///         Err(e) => return Err(e),
///     }
/// }
/// # Ok(())
/// # }
/// ```
pub fn watch<'a, S>(store: &'a S, name: &str, options: WatchOptions) -> Watch<'a>
where
    S: Borrow<dyn Store> + ?Sized,
{
    Watch {
        store: store.borrow(),
        name: name.to_owned(),
        interval: match options.interval {
            Duration::ZERO => DEFAULT_INTERVAL,
            interval => interval,
        },
        read_ended: None,
        last: None,
        ended: false,
    }
}

/// A [`watch`] of one secret. Dropping it stops it.
pub struct Watch<'a> {
    store: &'a dyn Store,
    name: String,
    interval: Duration,
    /// When the last read ended; None before the first.
    read_ended: Option<Instant>,
    /// The bytes of the last event given, None for `not_found`; None before the first.
    last: Option<Option<Vec<u8>>>,
    ended: bool,
}

impl Watch<'_> {
    /// The next event: a value; an error of kind [`Kind::NotFound`], after which the
    /// watch goes on; or the error that ends it. None once it has ended.
    pub async fn next(&mut self) -> Option<Result<Secret, Error>> {
        while !self.ended {
            if let Some(ended) = self.read_ended {
                tokio::time::sleep(self.interval.saturating_sub(ended.elapsed())).await;
            }
            let fresh = GetOptions {
                fresh: true,
                ..Default::default()
            };
            let read = self.store.get(&self.name, fresh).await;
            self.read_ended = Some(Instant::now());
            let outcome = match &read {
                Ok(secret) => Some(secret.bytes().to_vec()),
                Err(e) if e.kind() == Some(Kind::NotFound) => None,
                Err(e) if e.is_timeout() || e.kind() == Some(Kind::Unavailable) => continue,
                Err(_) => {
                    self.ended = true;
                    return Some(read);
                }
            };
            if self.last.as_ref() != Some(&outcome) {
                self.last = Some(outcome);
                return Some(read);
            }
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use std::sync::atomic::{AtomicBool, Ordering};

    use super::*;
    use crate::{BoxFuture, Limited};

    /// Fails its first read, by hanging or as unavailable, and answers `v` after it.
    struct FailsOnce {
        hangs: bool,
        failed: AtomicBool,
    }

    impl Store for FailsOnce {
        fn get<'a>(&'a self, _: &'a str, _: GetOptions) -> BoxFuture<'a, Result<Secret, Error>> {
            let first = !self.failed.swap(true, Ordering::SeqCst);
            Box::pin(async move {
                match first {
                    true if self.hangs => std::future::pending().await,
                    true => Err(Error::new(Kind::Unavailable, "the store is down")),
                    false => Ok(Secret::new("v")),
                }
            })
        }
    }

    // The paused clock jumps to the next timer once nothing else can run, so a
    // 10-second limit and a 60-second interval cost nothing.
    #[tokio::test(start_paused = true)]
    async fn a_failed_read_gives_nothing_and_the_next_interval_reads_again() {
        let ms = Duration::from_millis;
        for (hangs, interval, value_after) in [
            (false, ms(100), ms(100)),
            (true, ms(100), crate::DEFAULT_TIMEOUT + ms(100)),
            // Zero is the default interval.
            (false, Duration::ZERO, DEFAULT_INTERVAL),
        ] {
            let failed = AtomicBool::new(false);
            let store: Box<dyn Store> = Box::new(Limited(Box::new(FailsOnce { hangs, failed })));
            let mut watching = watch(&store, "myapp/db", WatchOptions { interval });
            let start = Instant::now();
            let secret = watching.next().await.unwrap().unwrap();
            assert_eq!(secret.bytes(), b"v");
            let elapsed = start.elapsed();
            assert!(
                elapsed >= value_after && elapsed < value_after + ms(50),
                "{elapsed:?}"
            );
        }
    }
}
