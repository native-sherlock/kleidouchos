package kleidouchos_test

import (
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/base64"
	"encoding/json"
	"encoding/pem"
	"fmt"
	"io"
	"math/big"
	"net"
	"net/http"
	"net/http/httptest"
	"net/http/httputil"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	"github.com/native-sherlock/kleidouchos/go/internal/conformance"
	_ "github.com/native-sherlock/kleidouchos/go/vault"
)

// The stores run in Docker on the host network, each on a free port. The
// Kubernetes method needs a TokenReview answer, which a server of the test's own gives.

const rootToken = "SENTINEL-token-root"

type dev struct {
	name, image, env string // env prefix, VAULT or BAO
	addr             string
}

var (
	stores      = map[string]*dev{"vault": {image: "hashicorp/vault:latest", env: "VAULT"}, "openbao": {image: "openbao/openbao:latest", env: "BAO"}}
	reviews     atomic.Int32
	reviewer    *httptest.Server
	skipDocker  = os.Getenv("KLEIDOUCHOS_NO_DOCKER") != ""
	jwtForLogin = fakeJWT()
)

func TestMain(m *testing.M) {
	code := m.Run()
	for _, d := range stores {
		if d.name != "" {
			exec.Command("docker", "rm", "-f", d.name).Run()
		}
	}
	os.Exit(code)
}

func freePort() int {
	l, _ := net.Listen("tcp", "127.0.0.1:0")
	defer l.Close()
	return l.Addr().(*net.TCPAddr).Port
}

// api calls the store directly, as root.
func (d *dev) api(method, path string, body any) (int, []byte, error) {
	var r io.Reader
	if body != nil {
		b, _ := json.Marshal(body)
		r = bytes.NewReader(b)
	}
	req, _ := http.NewRequest(method, d.addr+"/v1/"+path, r)
	req.Header.Set("X-Vault-Token", rootToken)
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		return 0, nil, err
	}
	defer resp.Body.Close()
	b, _ := io.ReadAll(resp.Body)
	return resp.StatusCode, b, nil
}

func (d *dev) must(t testing.TB, method, path string, body any) {
	t.Helper()
	if s, b, err := d.api(method, path, body); err != nil || s >= 300 {
		t.Fatalf("%s %s: %d %v %s", method, path, s, err, b)
	}
}

// start runs the store once for the whole run.
func (d *dev) start(t *testing.T, which string) {
	t.Helper()
	if d.addr != "" {
		return
	}
	if skipDocker {
		t.Skip("KLEIDOUCHOS_NO_DOCKER is set")
	}
	if reviewer == nil {
		reviewer = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			reviews.Add(1)
			io.WriteString(w, `{"apiVersion":"authentication.k8s.io/v1","kind":"TokenReview","status":{"authenticated":true,"user":{"username":"system:serviceaccount:default:myapp","uid":"1","groups":["system:serviceaccounts"]}}}`)
		}))
	}
	port := freePort()
	d.name = fmt.Sprintf("kleidouchos-go-%s-%d", which, os.Getpid())
	out, err := exec.Command("docker", "run", "-d", "--rm", "--name", d.name, "--network", "host",
		"-e", d.env+"_DEV_ROOT_TOKEN_ID="+rootToken, "-e", fmt.Sprintf("%s_DEV_LISTEN_ADDRESS=127.0.0.1:%d", d.env, port),
		d.image, "server", "-dev").CombinedOutput()
	if err != nil {
		t.Fatalf("docker run: %v %s", err, out)
	}
	d.addr = fmt.Sprintf("http://127.0.0.1:%d", port)
	for i := 0; ; i++ {
		if s, _, err := d.api("GET", "sys/health", nil); err == nil && s == 200 {
			break
		}
		if i > 100 {
			t.Fatalf("%s did not come up", which)
		}
		time.Sleep(200 * time.Millisecond)
	}
	d.must(t, "POST", "sys/mounts/kv", map[string]any{"type": "kv", "options": map[string]string{"version": "2"}})
	d.must(t, "PUT", "sys/policies/acl/kv-read", map[string]string{"policy": `path "secret/data/*" { capabilities = ["read"] }
path "kv/data/*" { capabilities = ["read"] }`})
	d.must(t, "POST", "sys/auth/kubernetes", map[string]string{"type": "kubernetes"})
	d.must(t, "POST", "auth/kubernetes/config", map[string]any{"kubernetes_host": reviewer.URL, "token_reviewer_jwt": "x", "disable_local_ca_jwt": true, "kubernetes_ca_cert": caPEM(), "disable_iss_validation": true}) // OpenBao wants a CA even though the review is plain http
	role := map[string]any{"bound_service_account_names": "myapp", "bound_service_account_namespaces": "default", "ttl": "1h"}
	d.must(t, "POST", "auth/kubernetes/role/myapp", merged(role, "policies", "kv-read"))
	d.must(t, "POST", "auth/kubernetes/role/myapp-denied", role) // signs in, but may read nothing
}

func merged(m map[string]any, k string, v any) map[string]any {
	c := map[string]any{k: v}
	for a, b := range m {
		c[a] = b
	}
	return c
}

type vaultFixture struct {
	t         *testing.T
	d         *dev
	c         *conformance.Case
	mount     string
	address   string
	tokenFile string
	seeded    []string
	base      int32
}

func newVaultFixture(which string) conformance.NewFixture {
	return func(t *testing.T, c *conformance.Case) (conformance.Fixture, error) {
		d := stores[which]
		d.start(t, which)
		f := &vaultFixture{t: t, d: d, c: c, mount: "secret", base: reviews.Load()}
		if m, ok := c.Config["mount"].(string); ok {
			f.mount = m
		}
		f.tokenFile = filepath.Join(t.TempDir(), "token")
		for n, v := range c.Seed {
			if err := f.Set(n, v); err != nil {
				return nil, err
			}
		}
		t.Cleanup(func() {
			for _, n := range f.seeded {
				d.api("DELETE", f.mount+"/metadata/"+n, nil)
			}
		})
		f.address = d.addr
		switch c.Store {
		case "down":
			f.address = fmt.Sprintf("http://127.0.0.1:%d", freePort())
		case "errors", "hangs":
			target, _ := url.Parse(d.addr)
			p := httputil.NewSingleHostReverseProxy(target)
			faulty := c.Store
			srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				switch {
				case faulty == "hangs":
					io.Copy(io.Discard, r.Body) // the server notices a closed connection only after the body is read
					<-r.Context().Done()
				case faulty == "errors" && strings.Contains(r.URL.Path, "/data/"):
					http.Error(w, `{"errors":["internal error SENTINEL-value"]}`, http.StatusInternalServerError)
				default:
					p.ServeHTTP(w, r)
				}
			}))
			t.Cleanup(srv.Close)
			f.address = srv.URL
		}
		return f, nil
	}
}

func (f *vaultFixture) Config() kleidouchos.Config {
	return kleidouchos.Config{"provider": "vault", "address": f.address,
		"auth": map[string]any{"method": "kubernetes", "role": "myapp", "tokenFile": f.tokenFile}}
}

// Prepare fills the token file for the method the case ended up with.
func (f *vaultFixture) Prepare(cfg kleidouchos.Config) error {
	auth, _ := cfg["auth"].(map[string]any)
	token := jwtForLogin
	if auth["method"] == "token" {
		token = rootToken
		if f.c.Token != "" {
			token = f.c.Token
		}
	} else if f.c.Token != "" {
		token = f.c.Token
	}
	if f.c.Store == "refuses" && auth != nil && auth["method"] == "kubernetes" {
		auth["role"] = "myapp-denied"
	}
	return os.WriteFile(f.tokenFile, []byte(token), 0o600)
}

func (f *vaultFixture) Set(name string, v []byte) error {
	var obj map[string]any
	if json.Unmarshal(v, &obj) != nil || obj == nil {
		// A key-value store holds fields, so a value that is not an object has no
		// "value as stored" to compare; a case that does not compare bytes gets {"value": ...}.
		if f.needsRaw() {
			return fmt.Errorf("%w: the key-value store holds objects only", conformance.ErrSkip)
		}
		obj = map[string]any{"value": string(v)}
	}
	s, b, err := f.d.api("POST", f.mount+"/data/"+name, map[string]any{"data": obj})
	if err != nil || s >= 300 {
		return fmt.Errorf("seed %s: %d %v %s", name, s, err, b)
	}
	f.seeded = append(f.seeded, name)
	return nil
}

// needsRaw tells whether the case compares bytes, which a key-value store cannot give back as stored.
func (f *vaultFixture) needsRaw() bool {
	for _, s := range f.c.Steps {
		if s.Expect.Bytes != nil || s.Expect.Base64 != nil {
			return true
		}
	}
	return false
}

func (f *vaultFixture) RevokeToken() error {
	_, b, err := f.d.api("LIST", "auth/token/accessors", nil)
	if err != nil {
		return err
	}
	var r struct{ Data struct{ Keys []string } }
	if err := json.Unmarshal(b, &r); err != nil {
		return err
	}
	for _, a := range r.Data.Keys {
		_, b, _ := f.d.api("POST", "auth/token/lookup-accessor", map[string]string{"accessor": a})
		if strings.Contains(string(b), `"display_name":"kubernetes-`) {
			f.d.must(f.t, "POST", "auth/token/revoke-accessor", map[string]string{"accessor": a})
		}
	}
	return nil
}

func (f *vaultFixture) Signins() int { return int(reviews.Load() - f.base) }

func TestConformanceVault(t *testing.T) {
	conformance.Run(t, cases, "vault", newVaultFixture("vault"))
}

func TestConformanceOpenBao(t *testing.T) {
	conformance.Run(t, cases, "openbao", newVaultFixture("openbao"))
}

var _ = context.Background

// fakeJWT has the claims the Kubernetes method reads; the store checks the
// token with the test's TokenReview server, not by its signature.
func fakeJWT() string {
	enc := func(s string) string { return base64.RawURLEncoding.EncodeToString([]byte(s)) }
	return enc(`{"alg":"RS256","typ":"JWT"}`) + "." + enc(`{"iss":"kubernetes/serviceaccount","sub":"system:serviceaccount:default:myapp","kubernetes.io":{"namespace":"default","serviceaccount":{"name":"myapp","uid":"1"}}}`) + "." + enc("sig")
}

func caPEM() string {
	key, _ := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	tpl := &x509.Certificate{SerialNumber: big.NewInt(1), Subject: pkix.Name{CommonName: "test"}, NotBefore: time.Now(), NotAfter: time.Now().Add(time.Hour), IsCA: true, BasicConstraintsValid: true}
	der, _ := x509.CreateCertificate(rand.Reader, tpl, tpl, &key.PublicKey, key)
	return string(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der}))
}
