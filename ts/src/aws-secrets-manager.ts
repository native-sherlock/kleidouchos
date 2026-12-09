import {
  CreateSecretCommand,
  DeleteSecretCommand,
  DescribeSecretCommand,
  GetSecretValueCommand,
  PutSecretValueCommand,
  paginateListSecrets,
  RestoreSecretCommand,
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

/** AWS's limit on a secret's value, in bytes. */
const maxBytes = 65_536;
/** What a prefix of an AWS name can be: its characters, and at most a name's 512 of them. */
const namePrefix = /^[A-Za-z0-9/_+=.@-]{0,512}$/;

const codeOf = (err: unknown) => (err as Error).name;

/**
 * AWS Secrets Manager. Config: `region`, optional; by default the SDK's own (`AWS_REGION`).
 * Credentials and `AWS_ENDPOINT_URL` come from the SDK's own settings.
 * `set` takes at most 65,536 bytes, AWS's limit; a value that is not UTF-8 goes as `SecretBinary`.
 */
register("aws-secrets-manager", (config: Config) => {
  const { region } = config;
  if (region !== undefined && (typeof region !== "string" || region === ""))
    throw new KleidouchosError(
      "invalid_config",
      "aws-secrets-manager: region must be text",
    );
  const client = new SecretsManagerClient(region ? { region } : {});

  // Maps a failed call by the error's code, never its message; a stopped call ends as its signal says.
  const fail = (err: unknown, signal: AbortSignal): never => {
    if (signal.aborted) throw signal.reason;
    if (err instanceof KleidouchosError) throw err;
    const code = codeOf(err);
    if (notFound.has(code))
      throw new KleidouchosError("not_found", "no secret has that name");
    if (refused.has(code))
      throw new KleidouchosError(
        "denied",
        `the store refused the caller (${code})`,
      );
    throw new KleidouchosError("unavailable", `the store failed (${code})`);
  };
  // Whether `err` is AWS refusing a write because the secret is awaiting deletion.
  const awaitingDeletion = async (
    err: unknown,
    name: string,
    abortSignal: AbortSignal,
  ) => {
    if (codeOf(err) !== "InvalidRequestException") return false;
    const out = await client.send(
      new DescribeSecretCommand({ SecretId: name }),
      { abortSignal },
    );
    // The secret is there, so the store refused for a reason of its own.
    if (out.DeletedDate === undefined)
      throw new KleidouchosError(
        "unavailable",
        "the store refused the call (InvalidRequestException)",
      );
    return true;
  };

  // The version with the stage `VersionStage`, by default AWS's own, the current one.
  const read = async (
    name: string,
    signal: AbortSignal,
    VersionStage?: string,
  ) => {
    try {
      const out = await client.send(
        new GetSecretValueCommand({ SecretId: name, VersionStage }),
        { abortSignal: signal },
      );
      return new Secret(
        out.SecretString === undefined
          ? (out.SecretBinary ?? new Uint8Array())
          : new TextEncoder().encode(out.SecretString),
      );
    } catch (err) {
      return fail(err, signal);
    }
  };

  return {
    get: (name, { signal }) => read(name, signal),
    previous: (name, { signal }) => read(name, signal, "AWSPREVIOUS"),
    async set(name, value, { signal }) {
      if (value.length > maxBytes)
        throw new KleidouchosError(
          "invalid_value",
          `the value is over AWS's limit of ${maxBytes} bytes`,
        );
      let text: string | undefined;
      try {
        text = new TextDecoder("utf-8", {
          fatal: true,
          ignoreBOM: true,
        }).decode(value);
      } catch {}
      const v =
        text === undefined ? { SecretBinary: value } : { SecretString: text };
      const o = { abortSignal: signal };
      const put = () =>
        client.send(new PutSecretValueCommand({ SecretId: name, ...v }), o);
      try {
        try {
          await put();
        } catch (err) {
          if (codeOf(err) === "ResourceNotFoundException")
            await client
              .send(new CreateSecretCommand({ Name: name, ...v }), o)
              // A concurrent set created it first.
              .catch((e) => {
                if (codeOf(e) !== "ResourceExistsException") throw e;
                return put();
              });
          else if (await awaitingDeletion(err, name, signal)) {
            await client.send(new RestoreSecretCommand({ SecretId: name }), o);
            await put();
          } else throw err;
        }
      } catch (err) {
        fail(err, signal);
      }
    },
    async delete(name, { signal }) {
      try {
        try {
          // No recovery option, so AWS keeps its default window.
          await client.send(new DeleteSecretCommand({ SecretId: name }), {
            abortSignal: signal,
          });
        } catch (err) {
          if (
            codeOf(err) !== "ResourceNotFoundException" &&
            !(await awaitingDeletion(err, name, signal))
          )
            throw err;
        }
      } catch (err) {
        fail(err, signal);
      }
    },
    async list(prefix, { signal }) {
      // Also keeps a leading `!`, which AWS's filter reads as a negation, from reaching it.
      if (!namePrefix.test(prefix)) return [];
      const names: string[] = [];
      try {
        for await (const page of paginateListSecrets(
          { client, pageSize: 100 },
          prefix ? { Filters: [{ Key: "name", Values: [prefix] }] } : {},
          { abortSignal: signal },
        ))
          for (const s of page.SecretList ?? []) if (s.Name) names.push(s.Name);
      } catch (err) {
        fail(err, signal);
      }
      return names;
    },
  };
});
