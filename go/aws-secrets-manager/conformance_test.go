package awssecretsmanager_test

import (
	"context"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"sync/atomic"
	"testing"

	"github.com/aws/aws-sdk-go-v2/aws"
	"github.com/aws/aws-sdk-go-v2/config"
	"github.com/aws/aws-sdk-go-v2/service/secretsmanager"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	_ "github.com/native-sherlock/kleidouchos/go/aws-secrets-manager"
	"github.com/native-sherlock/kleidouchos/go/internal/conformance"
)

// The emulator is started by scripts/test-go, which sets the SDK's own
// settings (AWS_ENDPOINT_URL, the credentials file, AWS_CA_BUNDLE, AWS_REGION).

var cases atomic.Int32

type fixture struct {
	prefix string
	t      *testing.T
	client *secretsmanager.Client
	seeded map[string]bool
}

func newFixture(t *testing.T, c *conformance.Case) (conformance.Fixture, error) {
	if os.Getenv("AWS_ENDPOINT_URL") == "" {
		if os.Getenv("KLEIDOUCHOS_NO_DOCKER") != "" {
			t.Skip("KLEIDOUCHOS_NO_DOCKER is set")
		}
		t.Fatal("AWS_ENDPOINT_URL is not set: run scripts/test-go, which starts AWS Emulator")
	}
	awsCfg, err := config.LoadDefaultConfig(context.Background())
	if err != nil {
		return nil, err
	}
	f := &fixture{t: t, client: secretsmanager.NewFromConfig(awsCfg), seeded: map[string]bool{}, prefix: fmt.Sprintf("case%d/", cases.Add(1))}
	t.Cleanup(func() {
		for n := range f.seeded {
			if _, err := f.client.DeleteSecret(context.Background(), &secretsmanager.DeleteSecretInput{SecretId: &n, ForceDeleteWithoutRecovery: aws.Bool(true)}); err != nil {
				t.Logf("cleanup: %v", err)
			}
		}
	})
	for n, v := range c.Seed {
		if err := f.Set(n, v); err != nil {
			return nil, err
		}
	}
	// A fault is a server of the test's own, reached through the SDK's endpoint setting.
	switch c.Store {
	case "down":
		l, _ := net.Listen("tcp", "127.0.0.1:0")
		addr := l.Addr().String()
		l.Close()
		t.Setenv("AWS_ENDPOINT_URL", "http://"+addr)
	case "errors", "hangs":
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			io.Copy(io.Discard, r.Body) // the server notices a closed connection only after the body is read
			if c.Store == "hangs" {
				<-r.Context().Done()
				return
			}
			w.Header().Set("Content-Type", "application/x-amz-json-1.1")
			w.WriteHeader(http.StatusInternalServerError)
			fmt.Fprint(w, `{"__type":"InternalServiceError","message":"SENTINEL-value"}`)
		}))
		t.Cleanup(srv.Close)
		t.Setenv("AWS_ENDPOINT_URL", srv.URL)
	}
	return f, nil
}

func (f *fixture) Config() kleidouchos.Config {
	return kleidouchos.Config{"provider": "aws-secrets-manager"}
}
func (*fixture) Prepare(kleidouchos.Config) error { return nil }
func (*fixture) RevokeToken() error               { return conformance.ErrSkip }
func (*fixture) Signins() int                     { return 0 }

// Qualify gives each case names of its own: the emulator cannot create a secret
// under a name that an earlier case deleted.
func (f *fixture) Qualify(name string) string {
	if name == "" {
		return name
	}
	return f.prefix + name
}

func (f *fixture) Set(name string, v []byte) error {
	name = f.Qualify(name)
	ctx := context.Background()
	var str *string
	if isText(v) {
		str = aws.String(string(v))
	}
	if f.seeded[name] {
		_, err := f.client.PutSecretValue(ctx, &secretsmanager.PutSecretValueInput{SecretId: &name, SecretString: str, SecretBinary: bin(str, v)})
		return err
	}
	_, err := f.client.CreateSecret(ctx, &secretsmanager.CreateSecretInput{Name: &name, SecretString: str, SecretBinary: bin(str, v)})
	f.seeded[name] = err == nil
	return err
}

// Delete schedules the secret for deletion, with the default recovery window.
func (f *fixture) Delete(name string) error {
	name = f.Qualify(name)
	_, err := f.client.DeleteSecret(context.Background(), &secretsmanager.DeleteSecretInput{SecretId: &name})
	return err
}

// isText tells a text secret from a binary one: the cases' binary value is not valid UTF-8.
func isText(v []byte) bool {
	for _, r := range string(v) {
		if r == 0xFFFD || r < 0x20 && r != '\n' && r != '\t' && r != '\r' {
			return false
		}
	}
	return true
}

func bin(str *string, v []byte) []byte {
	if str != nil {
		return nil
	}
	return v
}

func TestConformance(t *testing.T) {
	conformance.Run(t, "../../conformance", "aws-secrets-manager", newFixture)
}
