import { open } from "kleidouchos";
import "kleidouchos/vault";

const store = open({
  provider: "vault",
  address: "https://vault.example:8200",
  auth: { method: "kubernetes", role: "myapp", tokenFile: "/var/run/secrets/vault/token" },
});

const { username, password } = (await store.get("myapp/db")).fields();
void username;
void password;
