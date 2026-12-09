// The aws-secrets-manager provider against AWS Emulator. scripts/test-ts starts the emulator and
// sets the SDK's own settings (AWS_ENDPOINT_URL, its credentials file, NODE_EXTRA_CA_CERTS), as
// Node reads the certificate only at start-up.

import assert from "node:assert/strict";
import { createServer, type Server } from "node:http";
import { createServer as listen } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import {
  CreateSecretCommand,
  DeleteSecretCommand,
  PutSecretValueCommand,
  SecretsManagerClient,
} from "@aws-sdk/client-secrets-manager";
import { open } from "../src/index.ts";
import "../src/aws-secrets-manager.ts";
import { bytesOf, conformance, type Fixture, merge } from "./runner.ts";

const endpoint = process.env.AWS_ENDPOINT_URL;
if (!endpoint)
  throw new Error(
    "AWS_ENDPOINT_URL is not set: run the tests with scripts/test-ts",
  );
const seeding = new SecretsManagerClient({ endpoint });

async function freePort(): Promise<number> {
  const s = listen();
  await new Promise<void>((r) => s.listen(0, "127.0.0.1", r));
  const { port } = s.address() as { port: number };
  await new Promise((r) => s.close(r));
  return port;
}

let cases = 0;

conformance("aws-secrets-manager", async (c) => {
  // Names of the case's own, as the emulator cannot recreate a deleted name; the pid keeps Bun's and Node's runs apart.
  const namespace = `case${++cases}-${process.pid}/`;
  const put = async (values: NonNullable<typeof c.seed>) => {
    await Promise.all(
      Object.entries(values).map(async ([name, v]) => {
        const value =
          typeof v === "string"
            ? { SecretString: v }
            : { SecretBinary: bytesOf(v) };
        await seeding
          .send(new CreateSecretCommand({ Name: namespace + name, ...value }))
          .catch(() =>
            seeding.send(
              new PutSecretValueCommand({
                SecretId: namespace + name,
                ...value,
              }),
            ),
          );
      }),
    );
  };
  await put(c.seed ?? {});

  // The faults are a stand-in server the SDK is pointed at instead of the emulator.
  let stand: Server | undefined;
  let url = endpoint;
  if (c.store === "down") url = `http://127.0.0.1:${await freePort()}`;
  else if (c.store === "errors" || c.store === "hangs") {
    const fault = c.store;
    stand = createServer((_, res) => {
      if (fault === "errors") {
        res.writeHead(500, { "content-type": "application/x-amz-json-1.1" });
        res.end('{"__type":"InternalServiceError","message":"SENTINEL-value"}');
      }
    });
    await new Promise<void>((r) => stand?.listen(0, "127.0.0.1", r));
    url = `http://127.0.0.1:${(stand.address() as { port: number }).port}`;
  }
  process.env.AWS_ENDPOINT_URL = url;

  const fx: Fixture = {
    config: merge({ provider: "aws-secrets-manager" }, c.config),
    namespace,
    operatorSet: put,
    async operatorDelete(name) {
      await seeding.send(
        new DeleteSecretCommand({ SecretId: namespace + name }),
      );
    },
    async close() {
      process.env.AWS_ENDPOINT_URL = endpoint;
      stand?.closeAllConnections();
      stand?.close();
    },
  };
  return fx;
});

test("aws-secrets-manager: SecretString wins over SecretBinary", async () => {
  const stand = createServer((_, res) => {
    res.writeHead(200, { "content-type": "application/x-amz-json-1.1" });
    res.end(
      JSON.stringify({
        Name: "myapp/db",
        SecretString: "SENTINEL-value string",
        SecretBinary: Buffer.from("SENTINEL-value binary").toString("base64"),
      }),
    );
  });
  await new Promise<void>((r) => stand.listen(0, "127.0.0.1", r));
  process.env.AWS_ENDPOINT_URL = `http://127.0.0.1:${(stand.address() as { port: number }).port}`;
  try {
    const secret = await open({ provider: "aws-secrets-manager" }).get(
      "myapp/db",
    );
    assert.equal(
      new TextDecoder().decode(secret.bytes()),
      "SENTINEL-value string",
    );
  } finally {
    process.env.AWS_ENDPOINT_URL = endpoint;
    stand.closeAllConnections();
    stand.close();
  }
});

/** A store that refuses every write with InvalidRequestException, and describes the secret as `described`. */
async function refusingWrites(
  described: object,
  body: () => Promise<void>,
): Promise<void> {
  const stand = createServer((req, res) => {
    const describe =
      req.headers["x-amz-target"] === "secretsmanager.DescribeSecret";
    res.writeHead(describe ? 200 : 400, {
      "content-type": "application/x-amz-json-1.1",
    });
    res.end(
      describe
        ? JSON.stringify({ Name: "myapp/db", ...described })
        : '{"__type":"InvalidRequestException","message":"SENTINEL-value"}',
    );
  });
  await new Promise<void>((r) => stand.listen(0, "127.0.0.1", r));
  process.env.AWS_ENDPOINT_URL = `http://127.0.0.1:${(stand.address() as { port: number }).port}`;
  try {
    await body();
  } finally {
    process.env.AWS_ENDPOINT_URL = endpoint;
    stand.closeAllConnections();
    stand.close();
  }
}

// AWS documents InvalidRequestException for a DeleteSecret on a secret awaiting deletion; the emulator answers it with success.
test("aws-secrets-manager: delete of a secret AWS refuses as awaiting deletion is not an error", () =>
  refusingWrites({ DeletedDate: 1_700_000_000 }, () =>
    open({ provider: "aws-secrets-manager" }).delete("myapp/db"),
  ));

test("aws-secrets-manager: set and delete refused for another reason than deletion are unavailable", () =>
  refusingWrites({}, async () => {
    const s = open({ provider: "aws-secrets-manager" });
    await assert.rejects(s.set("myapp/db", "SENTINEL-value"), {
      kind: "unavailable",
    });
    await assert.rejects(s.delete("myapp/db"), { kind: "unavailable" });
  }));

test("aws-secrets-manager: no credentials to call with is unavailable", async () => {
  const saved = process.env.AWS_SHARED_CREDENTIALS_FILE as string;
  // Neither credentials nor a config file: the SDK's chain finds nothing (scripts/test-ts disables the instance role).
  const none = join(tmpdir(), "kleidouchos-no-such-file");
  process.env.AWS_SHARED_CREDENTIALS_FILE = none;
  process.env.AWS_CONFIG_FILE = none;
  try {
    await assert.rejects(
      open({ provider: "aws-secrets-manager" }).get("myapp/db"),
      { kind: "unavailable" },
    );
  } finally {
    process.env.AWS_SHARED_CREDENTIALS_FILE = saved;
    delete process.env.AWS_CONFIG_FILE;
  }
});
