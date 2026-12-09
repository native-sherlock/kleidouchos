package awssecretsmanager_test

import (
	"context"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

func TestHTTPClientOfTheWrongTypeIsInvalidConfig(t *testing.T) {
	_, err := kleidouchos.Open(context.Background(), kleidouchos.Config{"provider": "aws-secrets-manager", "region": "us-east-1", "httpClient": "not a client"})
	if k, _ := kleidouchos.KindOf(err); k != kleidouchos.InvalidConfig {
		t.Fatalf("got %v, want invalid_config", err)
	}
}

// Answers AWS gives and the emulator does not, from a server of the test's own.
func TestAnswersOnlyAWSGives(t *testing.T) {
	ctx := context.Background()
	set := func(c *kleidouchos.Client) error { return c.Set(ctx, "myapp/db", []byte("v")) }
	del := func(c *kleidouchos.Client) error { return c.Delete(ctx, "myapp/db") }
	for _, c := range []struct {
		name  string
		call  func(*kleidouchos.Client) error
		want  kleidouchos.Kind // "" for success
		calls []string
	}{
		{"set puts again when a concurrent set created the secret first", set, "",
			[]string{"PutSecretValue", "ResourceNotFoundException", "CreateSecret", "ResourceExistsException", "PutSecretValue", `{}`}},
		{"set refused for a reason of AWS's own is unavailable", set, kleidouchos.Unavailable,
			[]string{"PutSecretValue", "InvalidRequestException", "DescribeSecret", `{}`}},
		{"delete of a secret AWS refuses as awaiting deletion is not an error", del, "",
			[]string{"DeleteSecret", "InvalidRequestException", "DescribeSecret", `{"DeletedDate":1700000000}`}},
		{"delete refused for a reason of AWS's own is unavailable", del, kleidouchos.Unavailable,
			[]string{"DeleteSecret", "InvalidRequestException", "DescribeSecret", `{}`}},
	} {
		t.Run(c.name, func(t *testing.T) {
			err := c.call(fakeAWS(t, c.calls...))
			if k, _ := kleidouchos.KindOf(err); k != c.want || c.want == "" && err != nil {
				t.Fatalf("got %v, want kind %q", err, c.want)
			}
		})
	}
}

// fakeAWS opens the provider against a server that expects these calls, in
// order, as pairs of operation and answer: a JSON body, or an error code.
func fakeAWS(t *testing.T, calls ...string) *kleidouchos.Client {
	var mu sync.Mutex
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		op := strings.TrimPrefix(r.Header.Get("X-Amz-Target"), "secretsmanager.")
		if len(calls) == 0 || calls[0] != op {
			t.Errorf("unexpected call %s, want %v", op, calls)
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		answer := calls[1]
		calls = calls[2:]
		w.Header().Set("Content-Type", "application/x-amz-json-1.1")
		if strings.HasSuffix(answer, "Exception") {
			w.WriteHeader(http.StatusBadRequest)
			answer = `{"__type":"` + answer + `"}`
		}
		io.WriteString(w, answer)
	}))
	t.Cleanup(func() {
		srv.Close()
		if len(calls) > 0 {
			t.Errorf("calls not made: %v", calls)
		}
	})
	t.Setenv("AWS_ENDPOINT_URL", srv.URL)
	t.Setenv("AWS_ACCESS_KEY_ID", "test")
	t.Setenv("AWS_SECRET_ACCESS_KEY", "test")
	store, err := kleidouchos.Open(context.Background(), kleidouchos.Config{"provider": "aws-secrets-manager", "region": "us-east-1"})
	if err != nil {
		t.Fatal(err)
	}
	return store
}
