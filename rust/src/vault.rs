//! The `vault` provider, also accepted as `openbao`: HashiCorp Vault, and OpenBao,
//! which keeps Vault's API, through the key-value store version 2: it reads with
//! `GET <address>/v1/<mount>/data/<name>`, and the previous value as the same with
//! `?version=<n-1>`, `n` being the current version's number; it writes a new
//! version with `POST` there,
//! deletes every version with `DELETE <address>/v1/<mount>/metadata/<name>`, and
//! lists with `LIST` on the folders under `<address>/v1/<mount>/metadata`.
//!
//! Settings: `address`, an http or https URL with no query or fragment; `mount`, by
//! default `secret`, a `/` at either end dropped, with no empty, `.` or `..` part
//! and no `%`, `?` or `#`; and
//! `auth`, whose `method` is `kubernetes`, with `role`, `tokenFile` (the service
//! account's token) and `path` (by default `kubernetes`, as `mount`), or `token`, with
//! `tokenFile` (the store's token). In code, `httpClient`, an [`HttpClient`], for a
//! private certificate authority or a proxy.
//!
//! A token the store refuses leads to one fresh sign-in, which concurrent calls
//! share, each within its own limit.

use std::path::PathBuf;

use reqwest::{Method, StatusCode, Url};
use serde_json::{Value, json};
use tokio::sync::Mutex;

use crate::{BoxFuture, CallOptions, Config, Error, GetOptions, Kind, Secret, Store};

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
        mount: join(&base, ["v1"].into_iter().chain(mount.split('/'))),
        login,
        token_file: token_file.into(),
        client,
        token: Mutex::new(None),
    }))
}

struct Vault {
    /// `<address>/v1/<mount>`.
    mount: Url,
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
            let url = self.url("data", name)?;
            secret(&self.read(&url, name).await?)
        })
    }

    /// Two reads: the current version, for its number `n`, then version `n-1`. A
    /// version deleted or destroyed in Vault is a 404, so `not_found`.
    fn get_previous<'a>(&'a self, name: &'a str) -> BoxFuture<'a, Result<Secret, Error>> {
        Box::pin(async move {
            let mut url = self.url("data", name)?;
            let current = self.read(&url, name).await?;
            let n = current["data"]["metadata"]["version"]
                .as_u64()
                .filter(|&n| n >= 1)
                .ok_or_else(not_kv2)?;
            if n <= 1 {
                return Err(Error::new(
                    Kind::NotFound,
                    "the secret has no previous version",
                ));
            }
            url.set_query(Some(&format!("version={}", n - 1)));
            secret(&self.read(&url, name).await?)
        })
    }

    fn set<'a>(
        &'a self,
        name: &'a str,
        value: &'a [u8],
        _: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let url = self.url("data", name)?;
            let fields = Secret::new(value).fields()?;
            let payload = json!({ "data": fields }).to_string();
            match self.call(Method::POST, &url, Some(payload)).await? {
                (status, _) if status.is_success() => Ok(()),
                (status, _) => Err(unavailable(status)),
            }
        })
    }

    fn delete<'a>(&'a self, name: &'a str, _: CallOptions) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let url = self.url("metadata", name)?;
            match self.call(Method::DELETE, &url, None).await? {
                (status, _) if status.is_success() || status == StatusCode::NOT_FOUND => Ok(()),
                (status, _) => Err(unavailable(status)),
            }
        })
    }

    /// Walks the folders from the one `prefix` is in, going only into those that
    /// could hold a name beginning with `prefix`: one request per folder.
    fn list<'a>(
        &'a self,
        prefix: &'a str,
        _: CallOptions,
    ) -> BoxFuture<'a, Result<Vec<String>, Error>> {
        Box::pin(async move {
            let folder = &prefix[..prefix.rfind('/').map_or(0, |i| i + 1)];
            if folder.strip_suffix('/').is_some_and(climbs) {
                return Ok(Vec::new());
            }
            let list = Method::from_bytes(b"LIST").expect("LIST is a method");
            let (mut names, mut folders) = (Vec::new(), vec![folder.to_owned()]);
            while let Some(folder) = folders.pop() {
                let segments = ["metadata"].into_iter().chain(folder.split('/'));
                let body = match self
                    .call(list.clone(), &join(&self.mount, segments), None)
                    .await?
                {
                    (StatusCode::OK, body) => body,
                    (StatusCode::NOT_FOUND, _) => continue,
                    (status, _) => return Err(unavailable(status)),
                };
                let answer: Value = serde_json::from_slice(&body).map_err(|_| not_kv2())?;
                let keys = answer["data"]["keys"].as_array().ok_or_else(not_kv2)?;
                for key in keys.iter().filter_map(Value::as_str) {
                    let path = format!("{folder}{key}");
                    if !key.ends_with('/') {
                        names.push(path);
                    } else if path.starts_with(prefix) || prefix.starts_with(&path) {
                        folders.push(path);
                    }
                }
            }
            Ok(names)
        })
    }
}

impl Vault {
    /// `GET`s a version of the secret `name` at `url`, and gives the store's answer.
    async fn read(&self, url: &Url, name: &str) -> Result<Value, Error> {
        let body = match self.call(Method::GET, url, None).await? {
            (StatusCode::OK, body) => body,
            (StatusCode::NOT_FOUND, _) => return Err(not_found(name)),
            (status, _) => return Err(unavailable(status)),
        };
        serde_json::from_slice(&body).map_err(|_| not_kv2())
    }

    /// `<address>/v1/<mount>/<under>/<name>`; a name that could climb out of the
    /// mount is one the store does not accept.
    fn url(&self, under: &str, name: &str) -> Result<Url, Error> {
        match climbs(name) {
            false => Ok(join(
                &self.mount,
                [under].into_iter().chain(name.split('/')),
            )),
            true => Err(not_found(name)),
        }
    }

    /// Sends one request with the token held, and once more after one fresh sign-in
    /// if the store refuses it; a second refusal is `denied`.
    async fn call(
        &self,
        method: Method,
        url: &Url,
        payload: Option<String>,
    ) -> Result<(StatusCode, Vec<u8>), Error> {
        let refused = |status| matches!(status, StatusCode::UNAUTHORIZED | StatusCode::FORBIDDEN);
        let first = self.token(None).await?;
        let answer = self
            .send(method.clone(), url, Some(&first), payload.clone())
            .await?;
        if !refused(answer.0) {
            return Ok(answer);
        }
        let fresh = self.token(Some(&first)).await?;
        match self.send(method, url, Some(&fresh), payload).await? {
            (status, _) if refused(status) => {
                Err(Error::new(Kind::Denied, "the store refused the caller"))
            }
            answer => Ok(answer),
        }
    }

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

/// The value a read's answer holds: its version's fields, as their JSON object.
fn secret(answer: &Value) -> Result<Secret, Error> {
    match &answer["data"]["data"] {
        Value::Null => Err(Error::new(Kind::NotFound, "the version holds no value")),
        data => Ok(Secret::new(data.to_string())),
    }
}

fn not_found(name: &str) -> Error {
    Error::new(Kind::NotFound, format!("no secret {name:?}"))
}

fn unavailable(status: StatusCode) -> Error {
    Error::new(
        Kind::Unavailable,
        format!("the store answered with status {status}"),
    )
}

fn not_kv2() -> Error {
    Error::new(
        Kind::Unavailable,
        "the store's answer is not what a key-value store version 2 gives",
    )
}

/// Whether `path`, a name or a folder, has an empty or dot part.
fn climbs(path: &str) -> bool {
    path.split('/').any(|s| matches!(s, "" | "." | ".."))
}

/// Whether `path`, a mount, names one place as written: no empty or dot part, and
/// no `%`, which another client could decode into one, nor a `?` or `#`.
fn plain(path: &str) -> bool {
    !climbs(path) && !path.contains(['%', '?', '#'])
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
