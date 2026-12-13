package vault_test

import (
	"context"
	"errors"
	"io"
	"maps"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"sync/atomic"
	"testing"
	"time"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	_ "github.com/native-sherlock/kleidouchos/go/vault"
)

func open(t *testing.T, address string, extra kleidouchos.Config) (kleidouchos.Store, error) {
	tokenFile := filepath.Join(t.TempDir(), "token")
	if err := os.WriteFile(tokenFile, []byte("jwt"), 0o600); err != nil {
		t.Fatal(err)
	}
	cfg := kleidouchos.Config{"provider": "vault", "address": address,
		"auth": map[string]any{"method": "kubernetes", "role": "myapp", "tokenFile": tokenFile}}
	maps.Copy(cfg, extra)
	return kleidouchos.Open(context.Background(), cfg)
}

func TestHTTPClientOfTheWrongTypeIsInvalidConfig(t *testing.T) {
	_, err := open(t, "http://127.0.0.1:1", kleidouchos.Config{"httpClient": "not a client"})
	if k, _ := kleidouchos.KindOf(err); k != kleidouchos.InvalidConfig {
		t.Fatalf("got %v, want invalid_config", err)
	}
}

// hangingSignIn is a stand-in Vault whose first sign-in never answers; later
// sign-ins and reads do. signingIn is closed when the first sign-in arrives.
func hangingSignIn(t *testing.T) (address string, signins *atomic.Int32, signingIn chan struct{}) {
	signins, signingIn = new(atomic.Int32), make(chan struct{})
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		io.Copy(io.Discard, r.Body) // the server notices a closed connection only after the body is read
		switch {
		case r.URL.Path != "/v1/auth/kubernetes/login":
			io.WriteString(w, `{"data":{"data":{"password":"example"}}}`)
		case signins.Add(1) == 1:
			close(signingIn)
			<-r.Context().Done()
		default:
			io.WriteString(w, `{"auth":{"client_token":"example"}}`)
		}
	}))
	t.Cleanup(srv.Close)
	return srv.URL, signins, signingIn
}

func TestReadWaitingForASignInStopsWithItsOwnContext(t *testing.T) {
	address, _, signingIn := hangingSignIn(t)
	store, err := open(t, address, nil)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	go store.Get(ctx, "myapp/db", nil)
	<-signingIn

	waiter, stop := context.WithTimeout(context.Background(), 100*time.Millisecond)
	defer stop()
	start := time.Now()
	_, err = store.Get(waiter, "myapp/db", nil)
	if elapsed := time.Since(start); !errors.Is(err, context.DeadlineExceeded) || elapsed > 2*time.Second {
		t.Fatalf("the waiting read ended with %v after %v, want its own deadline of 100ms", err, elapsed)
	}
}

func TestCancelledSignInDoesNotFailTheReadsWaitingForIt(t *testing.T) {
	address, signins, signingIn := hangingSignIn(t)
	store, err := open(t, address, nil)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	first := make(chan error, 1)
	go func() { _, err := store.Get(ctx, "myapp/db", nil); first <- err }()
	<-signingIn

	waiting := make(chan error, 3)
	for range cap(waiting) {
		go func() { _, err := store.Get(context.Background(), "myapp/db", nil); waiting <- err }()
	}
	time.Sleep(50 * time.Millisecond) // lets the reads queue behind the sign-in
	cancel()
	if err := <-first; !errors.Is(err, context.Canceled) {
		t.Errorf("the cancelled read ended with %v", err)
	}
	for range cap(waiting) {
		if err := <-waiting; err != nil {
			t.Errorf("a waiting read failed: %v", err)
		}
	}
	if n := signins.Load(); n != 2 {
		t.Errorf("%d sign-ins, want 2: the cancelled one and one the waiting reads share", n)
	}
}

// previous needs the current version's number, a whole number from 1: an answer
// without one is not what a key-value store version 2 gives.
func TestPreviousWithNoUsableVersionNumberIsUnavailable(t *testing.T) {
	for _, metadata := range []string{`{}`, `null`, `{"version":null}`, `{"version":"2"}`, `{"version":2.5}`, `{"version":0}`, `{"version":-1}`} {
		srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			if r.URL.Path == "/v1/auth/kubernetes/login" {
				io.WriteString(w, `{"auth":{"client_token":"example"}}`)
				return
			}
			io.WriteString(w, `{"data":{"data":{"password":"example"},"metadata":`+metadata+`}}`)
		}))
		store, err := open(t, srv.URL, nil)
		if err != nil {
			t.Fatal(err)
		}
		_, err = store.Get(context.Background(), "myapp/db", &kleidouchos.GetOptions{Version: kleidouchos.Previous})
		if k, _ := kleidouchos.KindOf(err); k != kleidouchos.Unavailable {
			t.Errorf("metadata %s: got %v, want unavailable", metadata, err)
		}
		srv.Close()
	}
}
