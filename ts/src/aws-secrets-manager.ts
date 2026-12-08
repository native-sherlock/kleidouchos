import {
  GetSecretValueCommand,
  SecretsManagerClient,
} from "@aws-sdk/client-secrets-manager";
import { type Config, KleidouchosError, register, Secret } from "./index.ts";

const notFound = new Set([
  "ResourceNotFoundException",
  "ValidationException",
  "InvalidParameterException",
  "InvalidRequestException", // a secret scheduled for deletion
]);
const refused = new Set([
  "AccessDeniedException",
  "UnrecognizedClientException",
  "InvalidSignatureException",
  "ExpiredTokenException",
  "InvalidClientTokenId",
]);

/**
 * AWS Secrets Manager. Config: `region`, optional; by default the SDK's own (`AWS_REGION`).
 * Credentials and `AWS_ENDPOINT_URL` come from the SDK's own settings.
 */
register("aws-secrets-manager", (config: Config) => {
  const { region } = config;
  if (region !== undefined && (typeof region !== "string" || region === ""))
    throw new KleidouchosError(
      "invalid_config",
      "aws-secrets-manager: region must be text",
    );
  const client = new SecretsManagerClient(region ? { region } : {});
  return {
    async get(name, { signal }) {
      try {
        const out = await client.send(
          new GetSecretValueCommand({ SecretId: name }),
          {
            abortSignal: signal,
          },
        );
        return new Secret(
          out.SecretString === undefined
            ? (out.SecretBinary ?? new Uint8Array())
            : new TextEncoder().encode(out.SecretString),
        );
      } catch (err) {
        if (signal.aborted) throw signal.reason;
        const code = (err as Error).name;
        if (notFound.has(code))
          throw new KleidouchosError("not_found", "no secret has that name");
        if (refused.has(code))
          throw new KleidouchosError(
            "denied",
            `the store refused the caller (${code})`,
          );
        throw new KleidouchosError("unavailable", `the store failed (${code})`);
      }
    },
  };
});
