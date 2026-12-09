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
  RestoreSecretCommand,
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

conformance("aws-secrets-manager", async (c) => {
  const seeded = new Set<string>();
  const put = async (values: NonNullable<typeof c.seed>) => {
    for (const [name, v] of Object.entries(values)) {
      const bytes = bytesOf(v);
      const value =
        typeof v === "string" ? { SecretString: v } : { SecretBinary: bytes };
      try {
        await seeding.send(new CreateSecretCommand({ Name: name, ...value }));
      } catch {
        // The name exists, or an earlier case deleted it with a recovery window (the emulator cannot recreate a force-deleted name): bring it back and overwrite it.
        await seeding
          .send(new RestoreSecretCommand({ SecretId: name }))
          .catch(() => {});
        await seeding.send(
          new PutSecretValueCommand({ SecretId: name, ...value }),
        );
      }
      seeded.add(name);
    }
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
    operatorSet: put,
    async operatorDelete(name) {
      await seeding.send(new DeleteSecretCommand({ SecretId: name }));
    },
    async close() {
      process.env.AWS_ENDPOINT_URL = endpoint;
      stand?.closeAllConnections();
      stand?.close();
      for (const name of seeded)
        await seeding.send(
          new DeleteSecretCommand({
            SecretId: name,
          }),
        );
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
