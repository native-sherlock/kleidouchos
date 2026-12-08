//! The `aws-secrets-manager` provider: AWS Secrets Manager, read with
//! `GetSecretValue`, whose `SecretString`, or else `SecretBinary`, is the secret.
//!
//! Settings: `region`, by default the SDK's own (`AWS_REGION`). In code,
//! `httpClient`, an [`HttpClient`], for a private certificate authority or a proxy.
//! Everything else comes from the SDK's own settings, such as `AWS_ENDPOINT_URL`,
//! and its default credential chain. The SDK does not read `AWS_CA_BUNDLE`: a
//! private certificate authority goes in the system's trust store, or in an
//! `httpClient` built to trust it.
//!
//! The SDK loads its settings asynchronously, so the provider loads them on its
//! first read rather than in [`open`](crate::open).

use aws_config::{BehaviorVersion, Region};
use aws_sdk_secretsmanager::Client;
use aws_sdk_secretsmanager::config::http::HttpResponse;
use aws_sdk_secretsmanager::error::{ProvideErrorMetadata, SdkError};
use aws_sdk_secretsmanager::operation::get_secret_value::GetSecretValueError;
use tokio::sync::OnceCell;

use crate::{BoxFuture, Config, Error, GetOptions, Kind, Secret, Store};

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
    /// Made on the first read. A read dropped while it is being made leaves it
    /// unmade, for the next read to make.
    client: OnceCell<Client>,
}

impl Store for SecretsManager {
    fn get<'a>(&'a self, name: &'a str, _: GetOptions) -> BoxFuture<'a, Result<Secret, Error>> {
        Box::pin(async move {
            let client = self.client.get_or_init(|| self.load()).await;
            let answer = client
                .get_secret_value()
                .secret_id(name)
                .send()
                .await
                .map_err(|e| error(name, e))?;
            Ok(match (answer.secret_string, answer.secret_binary) {
                (Some(text), _) => Secret::new(text),
                (None, binary) => Secret::new(binary.map(|b| b.into_inner()).unwrap_or_default()),
            })
        })
    }
}

impl SecretsManager {
    async fn load(&self) -> Client {
        let mut loader = aws_config::defaults(BehaviorVersion::latest());
        if let Some(region) = &self.region {
            loader = loader.region(Region::new(region.clone()));
        }
        if let Some(http_client) = &self.http_client {
            loader = loader.http_client(http_client.clone());
        }
        Client::new(&loader.load().await)
    }
}

/// Of the SDK's error, only its code is kept, or the connection's own failure:
/// its other errors carry the store's answer, or what the credentials came from.
fn error(name: &str, e: SdkError<GetSecretValueError, HttpResponse>) -> Error {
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
