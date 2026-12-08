//! The `vault` provider, also accepted as `openbao`: HashiCorp Vault, and OpenBao,
//! which keeps Vault's API, read from the key-value store version 2 at
//! `GET <address>/v1/<mount>/data/<name>`.
//!
//! Settings: `address`, an http or https URL with no query or fragment; `mount`, by
//! default `secret`, a `/` at either end dropped, with no empty, `.` or `..` part
//! and no `%`, `?` or `#`; and
//! `auth`, whose `method` is `kubernetes`, with `role`, `tokenFile` (the service
//! account's token) and `path` (by default `kubernetes`, as `mount`), or `token`, with
//! `tokenFile` (the store's token). In code, `httpClient`, an [`HttpClient`], for a
//! private certificate authority or a proxy.
//!
//! A token the store refuses leads to one fresh sign-in, which concurrent reads
//! share, each within its own limit.

use std::path::PathBuf;

use reqwest::{Method, StatusCode, Url};
use serde_json::{Value, json};
use tokio::sync::Mutex;

use crate::{BoxFuture, Config, Error, GetOptions, Kind, Secret, Store};

/// The type of the setting `httpClient`, given in code.
pub type HttpClient = reqwest::Client;

/// The most of an answer that is read.
const MAX_BODY: usize = 8 << 20;

pub(crate) fn from_config(config: &Config) -> Result<Box<dyn Store>, Error> {
    let bad = |message: &str| Error::new(Kind::InvalidConfig, message);
    let base = config
        .string("address")?
        .and_then(|address| Url::parse(address).ok())
        .filter(|url| matches!(url.scheme(), "http" | "https") && url.has_host())
        .filter(|url| url.query().is_none() && url.fragment().is_none())
        .ok_or_else(|| {
            bad(r#"setting "address" must be an http or https URL with no query or fragment"#)
        })?;
    let mount = config
        .string("mount")?
        .unwrap_or_default()
        .trim_matches('/');
    let mount = if mount.is_empty() { "secret" } else { mount };
    if !plain(mount) {
        return Err(bad(
            r##"setting "mount" must have no empty, "." or ".." part, and no "%", "?" or "#""##,
        ));
    }
    let auth = match config.get("auth") {
        Some(auth) if !auth.is_object() && !auth.is_null() => {
            return Err(bad(r#"setting "auth" must be an object"#));
        }
        auth => Config::new(auth.cloned().unwrap_or_default()),
    };
    let token_file = auth.string("tokenFile")?.unwrap_or_default();
    let role = auth.string("role")?.unwrap_or_default();
    let path = auth.string("path")?.unwrap_or_default().trim_matches('/');
    let path = if path.is_empty() { "kubernetes" } else { path };
    if !plain(path) {
        return Err(bad(
            r##"setting "auth.path" must have no empty, "." or ".." part, and no "%", "?" or "#""##,
        ));
    }
    let login = match auth.string("method")? {
        Some("kubernetes") if !role.is_empty() && !token_file.is_empty() => {
            let login = ["v1", "auth"].into_iter().chain(path.split('/'));
            Some((join(&base, login.chain(["login"])), role.to_owned()))
        }
        Some("kubernetes") => {
            return Err(bad(
                r#"auth method "kubernetes" needs "role" and "tokenFile""#,
            ));
        }
        Some("token") if !token_file.is_empty() => None,
        Some("token") => return Err(bad(r#"auth method "token" needs "tokenFile""#)),
        _ => {
            return Err(bad(
                r#"setting "auth" needs a "method", "kubernetes" or "token""#,
            ));
        }
    };
    let client = match config.code::<HttpClient>("httpClient")? {
        Some(client) => client.clone(),
        None => HttpClient::builder().build().map_err(|e| {
            Error::new(Kind::Unavailable, "cannot make an HTTP client").with_source(e)
        })?,
    };
    Ok(Box::new(Vault {
        data: join(
            &base,
            ["v1"].into_iter().chain(mount.split('/')).chain(["data"]),
        ),
        login,
        token_file: token_file.into(),
        client,
        token: Mutex::new(None),
    }))
}

struct Vault {
    /// `<address>/v1/<mount>/data`, where names are read.
    data: Url,
    /// The Kubernetes method's login URL and role; None for the token method.
    login: Option<(Url, String)>,
    token_file: PathBuf,
    client: HttpClient,
    /// The token reads send, None before the first sign-in. Held across a sign-in,
    /// so the reads waiting on it share it; a read dropped mid-sign-in releases it
    /// unchanged.
    token: Mutex<Option<String>>,
}

impl Store for Vault {
    fn get<'a>(&'a self, name: &'a str, _: GetOptions) -> BoxFuture<'a, Result<Secret, Error>> {
        Box::pin(async move {
            let not_found = || Error::new(Kind::NotFound, format!("no secret {name:?}"));
            // An empty or dot segment would let the name climb out of the mount.
            if name.split('/').any(|s| matches!(s, "" | "." | "..")) {
                return Err(not_found());
            }
            let url = join(&self.data, name.split('/'));
            let first = self.token(None).await?;
            let (mut status, mut body) = self.send(Method::GET, &url, Some(&first), None).await?;
            if matches!(status, StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN) {
                let fresh = self.token(Some(&first)).await?;
                (status, body) = self.send(Method::GET, &url, Some(&fresh), None).await?;
            }
            match status {
                StatusCode::OK => {}
                StatusCode::NOT_FOUND => return Err(not_found()),
                StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN => {
                    return Err(Error::new(Kind::Denied, "the store refused the caller"));
                }
                _ => {
                    return Err(Error::new(
                        Kind::Unavailable,
                        format!("the store answered with status {status}"),
                    ));
                }
            }
            let answer: Value = serde_json::from_slice(&body).map_err(|_| {
                Error::new(
                    Kind::Unavailable,
                    "the store's answer is not what a key-value store version 2 gives",
                )
            })?;
            match &answer["data"]["data"] {
                Value::Null => Err(Error::new(
                    Kind::NotFound,
                    "the secret has no current version",
                )),
                data => Ok(Secret::new(data.to_string())),
            }
        })
    }
}

impl Vault {
    /// The token to send: the one held, unless it is `stale`, a token the store
    /// refused; else a fresh sign-in.
    async fn token(&self, stale: Option<&str>) -> Result<String, Error> {
        let mut held = self.token.lock().await;
        if let Some(token) = held.as_deref().filter(|&t| Some(t) != stale) {
            return Ok(token.to_owned());
        }
        let token = self.sign_in().await?;
        *held = Some(token.clone());
        Ok(token)
    }

    async fn sign_in(&self) -> Result<String, Error> {
        let file = tokio::fs::read_to_string(&self.token_file)
            .await
            .map_err(|e| {
                Error::new(Kind::InvalidConfig, "cannot read the tokenFile").with_source(e)
            })?;
        let token = match &self.login {
            None => file.trim().to_owned(),
            Some((url, role)) => {
                let payload = json!({ "role": role, "jwt": file.trim() }).to_string();
                let (status, body) = self.send(Method::POST, url, None, Some(payload)).await?;
                match status {
                    StatusCode::OK => {}
                    StatusCode::BAD_REQUEST | StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN => {
                        return Err(Error::new(Kind::Denied, "the store refused the sign-in"));
                    }
                    _ => {
                        return Err(Error::new(
                            Kind::Unavailable,
                            format!("the store answered the sign-in with status {status}"),
                        ));
                    }
                }
                serde_json::from_slice::<Value>(&body)
                    .ok()
                    .and_then(|answer| answer["auth"]["client_token"].as_str().map(str::to_owned))
                    .filter(|token| !token.is_empty())
                    .ok_or_else(|| {
                        Error::new(
                            Kind::Unavailable,
                            "the store's sign-in answer holds no token",
                        )
                    })?
            }
        };
        if token.is_empty() {
            return Err(Error::new(Kind::InvalidConfig, "the tokenFile is empty"));
        }
        Ok(token)
    }

    /// Sends one request and reads its answer, up to [`MAX_BODY`].
    async fn send(
        &self,
        method: Method,
        url: &Url,
        token: Option<&str>,
        payload: Option<String>,
    ) -> Result<(StatusCode, Vec<u8>), Error> {
        let unreachable = |e: reqwest::Error| {
            Error::new(Kind::Unavailable, "the store could not be reached").with_source(e)
        };
        let mut request = self.client.request(method, url.clone());
        if let Some(token) = token {
            request = request.header("X-Vault-Token", token);
        }
        if let Some(payload) = payload {
            request = request.body(payload);
        }
        let mut answer = request.send().await.map_err(unreachable)?;
        let mut body = Vec::new();
        while let Some(chunk) = answer.chunk().await.map_err(unreachable)? {
            if body.len() + chunk.len() > MAX_BODY {
                return Err(Error::new(
                    Kind::Unavailable,
                    "the store's answer is too large",
                ));
            }
            body.extend_from_slice(&chunk);
        }
        Ok((answer.status(), body))
    }
}

/// Whether `path`, a mount, names one place as written: no empty or dot part, and
/// no `%`, which another client could decode into one, nor a `?` or `#`.
fn plain(path: &str) -> bool {
    !path.split('/').any(|s| matches!(s, "" | "." | "..")) && !path.contains(['%', '?', '#'])
}

/// `base` with `segments` added to its path, each percent-encoded, so that none can
/// add a `/`, a `?` or a `#`.
fn join<'a>(base: &Url, segments: impl IntoIterator<Item = &'a str>) -> Url {
    let mut url = base.clone();
    url.path_segments_mut()
        .expect("an http URL has a path")
        .pop_if_empty()
        .extend(segments);
    url
}
