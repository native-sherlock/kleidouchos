// The vault provider against a real Vault and a real OpenBao, in Docker (host network, random port).
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { createServer, type Server } from "node:http";
import { createServer as listen } from "node:net";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { after } from "node:test";
import "../src/vault.ts";
import { bytesOf, conformance, type Fixture, merge } from "./runner.ts";

const rootToken = "SENTINEL-token-root";
const stores = {
  vault: { image: "hashicorp/vault:latest", env: "VAULT" },
  openbao: { image: "openbao/openbao:latest", env: "BAO" },
};
// An unsigned service-account token: the fake reviewer below is what vouches for it.
const part = (o: object) =>
  Buffer.from(JSON.stringify(o)).toString("base64url");
const jwt = `${part({ alg: "RS256", typ: "JWT" })}.${part({
  iss: "kubernetes/serviceaccount",
  sub: "system:serviceaccount:default:myapp",
  "kubernetes.io/serviceaccount/service-account.name": "myapp",
  "kubernetes.io/serviceaccount/service-account.uid": "1",
  "kubernetes.io/serviceaccount/namespace": "default",
})}.c2ln`;

// OpenBao wants a CA certificate even when the reviewer is plain http; any certificate will do.
function caCert(): string {
  const dir = mkdtempSync(join(tmpdir(), "kleidouchos-ca-"));
  execFileSync(
    "openssl",
    [
      "req",
      "-x509",
      "-newkey",
      "ec",
      "-pkeyopt",
      "ec_paramgen_curve:prime256v1",
      "-nodes",
      "-subj",
      "/CN=test",
      "-days",
      "1",
      "-keyout",
      join(dir, "k"),
      "-out",
      join(dir, "c"),
    ],
    { stdio: "ignore" },
  );
  const pem = readFileSync(join(dir, "c"), "utf8");
  rmSync(dir, { recursive: true });
  return pem;
}

const running: Record<string, Promise<string>> = {};
const containers: string[] = [];
let reviewer: Server | undefined;

async function freePort(): Promise<number> {
  const s = listen();
  await new Promise<void>((r) => s.listen(0, "127.0.0.1", r));
  const { port } = s.address() as { port: number };
  await new Promise((r) => s.close(r));
  return port;
}

async function api(
  address: string,
  method: string,
  path: string,
  body?: unknown,
  token = rootToken,
) {
  const res = await fetch(`${address}/v1/${path}`, {
    method,
    headers: { "X-Vault-Token": token },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!res.ok && res.status !== 404)
    throw new Error(
      `${method} ${path}: ${res.status} ${await res.clone().text()}`,
    );
  return res;
}

function start(which: keyof typeof stores): Promise<string> {
  running[which] ??= (async () => {
    reviewer ??= await new Promise<Server>((r) => {
      const s = createServer((_, res) =>
        res.end(
          '{"apiVersion":"authentication.k8s.io/v1","kind":"TokenReview","status":{"authenticated":true,"user":{"username":"system:serviceaccount:default:myapp","uid":"1","groups":["system:serviceaccounts"]}}}',
        ),
      ).listen(0, "127.0.0.1", () => r(s));
    });
    const { image, env } = stores[which];
    const port = await freePort();
    const name = `kleidouchos-ts-${which}-${process.pid}`;
    containers.push(name);
    execFileSync("docker", [
      "run",
      "-d",
      "--rm",
      "--name",
      name,
      "--network",
      "host",
      "-e",
      `${env}_DEV_ROOT_TOKEN_ID=${rootToken}`,
      "-e",
      `${env}_DEV_LISTEN_ADDRESS=127.0.0.1:${port}`,
      image,
      "server",
      "-dev",
    ]);
    const address = `http://127.0.0.1:${port}`;
    for (let i = 0; ; i++) {
      try {
        if ((await api(address, "GET", "sys/health")).status === 200) break;
      } catch {}
      if (i > 150) throw new Error(`${which} did not come up`);
      await new Promise((r) => setTimeout(r, 200));
    }
    const reviewerPort = ((reviewer as Server).address() as { port: number })
      .port;
    await api(address, "POST", "sys/mounts/kv", {
      type: "kv",
      options: { version: "2" },
    });
    await api(address, "PUT", "sys/policies/acl/myapp", {
      policy: ["secret", "kv"]
        .map(
          (m) =>
            `path "${m}/data/*" { capabilities = ["create", "update", "read"] }\n` +
            `path "${m}/metadata" { capabilities = ["list"] }\n` +
            `path "${m}/metadata/*" { capabilities = ["delete", "list"] }`,
        )
        .join("\n"),
    });
    await api(address, "POST", "sys/auth/kubernetes", { type: "kubernetes" });
    await api(address, "POST", "auth/kubernetes/config", {
      kubernetes_host: `http://127.0.0.1:${reviewerPort}`,
      token_reviewer_jwt: "x",
      disable_local_ca_jwt: true,
      disable_iss_validation: true,
      kubernetes_ca_cert: caCert(),
    });
    await api(address, "POST", "auth/kubernetes/role/myapp", {
      bound_service_account_names: "myapp",
      bound_service_account_namespaces: "default",
      policies: "myapp",
      ttl: "1h",
    });
    return address;
  })();
  return running[which];
}

/** Deletes every name under `folder` of `mount`, as root. */
async function empty(address: string, mount: string, folder = "") {
  const at = (path: string) =>
    `${mount}/metadata/${path.split("/").map(encodeURIComponent).join("/")}`;
  const res = await api(address, "GET", `${at(folder)}?list=true`);
  if (res.status === 404) return;
  for (const key of (await res.json()).data.keys as string[])
    if (key.endsWith("/")) await empty(address, mount, folder + key);
    else await api(address, "DELETE", at(folder + key));
}

after(() => {
  reviewer?.close();
  if (containers.length === 0) return;
  try {
    execFileSync("docker", ["rm", "-f", ...containers], { stdio: "ignore" });
  } catch {}
});

for (const which of ["vault", "openbao"] as const) {
  conformance(which, async (c) => {
    const address = await start(which);
    // Seeded where the provider reads: the mount without a slash at either end.
    const mount =
      ((c.config?.mount as string | undefined) ?? "secret").replace(
        /^\/+|\/+$/g,
        "",
      ) || "secret";
    const dir = await mkdtemp(join(tmpdir(), "kleidouchos-vault-"));
    const tokenFile = join(dir, "token");
    // Each case sees only its own names: both mounts are emptied, every version of every name.
    for (const m of ["secret", "kv"]) await empty(address, m);
    // KV v2 holds objects only, so a case seeds vault with JSON objects.
    const put = async (values: NonNullable<typeof c.seed>) => {
      for (const [name, v] of Object.entries(values)) {
        let data: unknown;
        try {
          data = JSON.parse(new TextDecoder().decode(bytesOf(v)));
        } catch {}
        if (!data || typeof data !== "object" || Array.isArray(data))
          throw new Error(`vault is seeded with JSON objects only: ${name}`);
        await api(address, "POST", `${mount}/data/${name}`, { data });
      }
    };
    await put(c.seed ?? {});

    let signins = 0;
    let lastToken = "";
    const fault = c.store;
    const countingFetch: typeof fetch = async (input, init) => {
      const url = String(input);
      const signal = init?.signal;
      if (fault === "down") throw new TypeError("fetch failed");
      if (fault === "hangs")
        return new Promise<Response>((_, reject) =>
          signal?.addEventListener("abort", () => reject(signal.reason), {
            once: true,
          }),
        );
      if (url.endsWith("/auth/kubernetes/login")) signins++;
      else lastToken = new Headers(init?.headers).get("X-Vault-Token") ?? "";
      // Every call on the mount's secrets, reads, writes and lists alike; signing in still works.
      const onMount = url.includes(`/v1/${mount}/`);
      if (fault === "refuses" && onMount)
        return new Response('{"errors":["permission denied SENTINEL-value"]}', {
          status: 403,
        });
      if (fault === "errors" && onMount)
        return new Response('{"errors":["internal error SENTINEL-value"]}', {
          status: 500,
        });
      return fetch(input, init);
    };

    const config = merge(
      {
        provider: which,
        address,
        auth: { method: "kubernetes", role: "myapp", tokenFile },
        fetch: countingFetch,
      },
      c.config,
    );
    // The token file holds a service-account token for the kubernetes method, a vault token for the token method.
    const auth = config.auth as { method?: string } | undefined;
    if (c.token) await writeFile(tokenFile, c.token);
    else if (auth?.method === "token") {
      const created = await (
        await api(address, "POST", "auth/token/create", {
          policies: ["myapp"],
          ttl: "1h",
        })
      ).json();
      await writeFile(tokenFile, created.auth.client_token);
    } else await writeFile(tokenFile, jwt);

    const fx: Fixture = {
      config,
      operatorSet: put,
      async revokeToken() {
        await api(address, "POST", "auth/token/revoke", { token: lastToken });
      },
      signins: () => signins,
      async close() {
        await rm(dir, { recursive: true, force: true });
      },
    };
    return fx;
  });
}
