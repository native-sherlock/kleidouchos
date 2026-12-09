//! The `aws-secrets-manager` provider: AWS Secrets Manager, read with
//! `GetSecretValue`, whose `SecretString`, or else `SecretBinary`, is the secret;
//! the previous value is the same with `VersionStage` `AWSPREVIOUS`.
//! It writes with `PutSecretValue` (`CreateSecret` for a missing secret,
//! `RestoreSecret` first for one awaiting deletion), deletes with `DeleteSecret`
//! and AWS's default recovery window, and lists with `ListSecrets`.
//!
//! Settings: `region`, by default the SDK's own (`AWS_REGION`). In code,
//! `httpClient`, an [`HttpClient`], for a private certificate authority or a proxy.
//! Everything else comes from the SDK's own settings, such as `AWS_ENDPOINT_URL`,
//! and its default credential chain. The SDK does not read `AWS_CA_BUNDLE`: a
//! private certificate authority goes in the system's trust store, or in an
//! `httpClient` built to trust it.
//!
//! The SDK loads its settings asynchronously, so the provider loads them on its
//! first call rather than in [`open`](crate::open).

use aws_config::{BehaviorVersion, Region};
use aws_sdk_secretsmanager::Client;
use aws_sdk_secretsmanager::config::http::HttpResponse;
use aws_sdk_secretsmanager::error::{ProvideErrorMetadata, SdkError};
use aws_sdk_secretsmanager::primitives::Blob;
use aws_sdk_secretsmanager::types::{Filter, FilterNameStringType};
use tokio::sync::OnceCell;

use crate::{BoxFuture, CallOptions, Config, Error, GetOptions, Kind, Secret, Store};

/// The most bytes AWS keeps in one secret's value.
const MAX_VALUE: usize = 65_536;

/// The type of the setting `httpClient`, given in code: the SDK's own, as
/// `aws_smithy_http_client::Builder` builds it.
pub type HttpClient = aws_sdk_secretsmanager::config::SharedHttpClient;

pub(crate) fn from_config(config: &Config) -> Result<Box<dyn Store>, Error> {
    Ok(Box::new(SecretsManager {
        region: config
            .string("region")?
            .filter(|r| !r.is_empty())
            .map(str::to_owned),
        http_client: config.code::<HttpClient>("httpClient")?.cloned(),
        client: OnceCell::new(),
    }))
}

struct SecretsManager {
    region: Option<String>,
    http_client: Option<HttpClient>,
    /// Made on the first call. A call dropped while it is being made leaves it
    /// unmade, for the next call to make.
    client: OnceCell<Client>,
}

impl Store for SecretsManager {
    fn get<'a>(&'a self, name: &'a str, _: GetOptions) -> BoxFuture<'a, Result<Secret, Error>> {
        Box::pin(self.read(name, None))
    }

    fn get_previous<'a>(&'a self, name: &'a str) -> BoxFuture<'a, Result<Secret, Error>> {
        Box::pin(self.read(name, Some("AWSPREVIOUS")))
    }

    fn set<'a>(
        &'a self,
        name: &'a str,
        value: &'a [u8],
        _: CallOptions,
    ) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            if value.len() > MAX_VALUE {
                return Err(Error::new(
                    Kind::InvalidValue,
                    format!("a value over {MAX_VALUE} bytes, the most AWS keeps"),
                ));
            }
            let (text, binary) = match std::str::from_utf8(value) {
                Ok(text) => (Some(text.to_owned()), None),
                Err(_) => (None, Some(Blob::new(value))),
            };
            let client = self.client().await;
            let put = || {
                let put = client.put_secret_value().secret_id(name);
                put.set_secret_string(text.clone())
                    .set_secret_binary(binary.clone())
                    .send()
            };
            // Decided by the error's code, never its message.
            let refused = match put().await {
                Ok(_) => return Ok(()),
                Err(e) => e,
            };
            match refused.code() {
                Some("ResourceNotFoundException") => {
                    let create = client.create_secret().name(name);
                    let created = create
                        .set_secret_string(text.clone())
                        .set_secret_binary(binary.clone())
                        .send()
                        .await;
                    match created {
                        // A concurrent set created it first.
                        Err(e) if e.code() == Some("ResourceExistsException") => {}
                        created => return created.map(drop).map_err(|e| error(name, e)),
                    }
                }
                Some("InvalidRequestException") => {
                    awaiting_deletion(client, name).await?;
                    let restore = client.restore_secret().secret_id(name).send().await;
                    restore.map_err(|e| error(name, e))?;
                }
                _ => return Err(error(name, refused)),
            }
            put().await.map(drop).map_err(|e| error(name, e))
        })
    }

    fn delete<'a>(&'a self, name: &'a str, _: CallOptions) -> BoxFuture<'a, Result<(), Error>> {
        Box::pin(async move {
            let client = self.client().await;
            let Err(e) = client.delete_secret().secret_id(name).send().await else {
                return Ok(());
            };
            match e.code() {
                Some("ResourceNotFoundException") => Ok(()),
                // AWS's answer for a secret already awaiting deletion, which counts as deleted.
                Some("InvalidRequestException") => awaiting_deletion(client, name).await,
                _ => Err(error(name, e)),
            }
        })
    }

    fn list<'a>(
        &'a self,
        prefix: &'a str,
        _: CallOptions,
    ) -> BoxFuture<'a, Result<Vec<String>, Error>> {
        Box::pin(async move {
            // No AWS name holds another character or is longer, and the filter
            // would read a leading `!` as a negation.
            let named = |b: u8| b.is_ascii_alphanumeric() || b"/_+=.@-".contains(&b);
            if !prefix.bytes().all(named) || prefix.len() > 512 {
                return Ok(Vec::new());
            }
            let mut request = self.client().await.list_secrets();
            if !prefix.is_empty() {
                let by_name = Filter::builder().key(FilterNameStringType::Name);
                request = request.filters(by_name.values(prefix).build());
            }
            let mut pages = request.into_paginator().page_size(100).send();
            let mut names = Vec::new();
            while let Some(page) = pages.next().await {
                let page = page.map_err(|e| error(prefix, e))?;
                let secrets = page.secret_list.unwrap_or_default();
                names.extend(secrets.into_iter().filter_map(|s| s.name));
            }
            Ok(names)
        })
    }
}

impl SecretsManager {
    /// `GetSecretValue` of the version at `stage`, by default `AWSCURRENT`.
    async fn read(&self, name: &str, stage: Option<&str>) -> Result<Secret, Error> {
        let answer = self
            .client()
            .await
            .get_secret_value()
            .secret_id(name)
            .set_version_stage(stage.map(str::to_owned))
            .send()
            .await
            .map_err(|e| error(name, e))?;
        Ok(match (answer.secret_string, answer.secret_binary) {
            (Some(text), _) => Secret::new(text),
            (None, binary) => Secret::new(binary.map(|b| b.into_inner()).unwrap_or_default()),
        })
    }

    async fn client(&self) -> &Client {
        self.client
            .get_or_init(|| async {
                let mut loader = aws_config::defaults(BehaviorVersion::latest());
                if let Some(region) = &self.region {
                    loader = loader.region(Region::new(region.clone()));
                }
                if let Some(http_client) = &self.http_client {
                    loader = loader.http_client(http_client.clone());
                }
                Client::new(&loader.load().await)
            })
            .await
    }
}

/// After an `InvalidRequestException`: Ok when the secret is awaiting deletion.
/// Otherwise the secret is there and the store refused for a reason of its own.
async fn awaiting_deletion(client: &Client, name: &str) -> Result<(), Error> {
    let described = client.describe_secret().secret_id(name).send().await;
    match described.map_err(|e| error(name, e))?.deleted_date {
        Some(_) => Ok(()),
        None => Err(Error::new(
            Kind::Unavailable,
            "the store answered with an error (InvalidRequestException)",
        )),
    }
}

/// Of the SDK's error, only its code is kept, or the connection's own failure:
/// its other errors carry the store's answer, or what the credentials came from.
fn error<E>(name: &str, e: SdkError<E, HttpResponse>) -> Error
where
    E: ProvideErrorMetadata + std::error::Error + Send + Sync + 'static,
{
    match e.code() {
        // A name the store does not accept, or a secret scheduled for deletion.
        Some(
            "ResourceNotFoundException"
            | "InvalidParameterException"
            | "ValidationException"
            | "InvalidRequestException",
        ) => Error::new(Kind::NotFound, format!("no secret {name:?}")),
        Some(
            code @ ("AccessDeniedException"
            | "UnrecognizedClientException"
            | "InvalidSignatureException"
            | "ExpiredTokenException"
            | "InvalidClientTokenId"),
        ) => Error::new(
            Kind::Denied,
            format!("the store refused the caller ({code})"),
        ),
        Some(code) => Error::new(
            Kind::Unavailable,
            format!("the store answered with an error ({code})"),
        ),
        None => match e {
            // The connection's own failure, such as a refused connection or an untrusted certificate.
            SdkError::DispatchFailure(ref f) if f.is_io() || f.is_timeout() => {
                let unreachable = Error::new(Kind::Unavailable, "the store could not be reached");
                match e.into_source() {
                    Ok(cause) => unreachable.with_source(cause),
                    Err(_) => unreachable,
                }
            }
            _ => Error::new(Kind::Unavailable, "the store could not be read"),
        },
    }
}
