package kleidouchos_test

import (
	"context"
	"os"
	"path/filepath"
	"testing"
	"time"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	"github.com/native-sherlock/kleidouchos/go/file"
	"github.com/native-sherlock/kleidouchos/go/memory"
)

// Registering an id again replaces its provider, so a test can put its own in its place.
func TestRegisterReplaces(t *testing.T) {
	factory := func(v string) kleidouchos.Factory {
		return func(context.Context, kleidouchos.Config) (kleidouchos.Store, error) {
			return memory.New(map[string][]byte{"myapp/db": []byte(v)}), nil
		}
	}
	kleidouchos.Register("test-replaced", factory("first"))
	kleidouchos.Register("test-replaced", factory("second"))
	store, err := kleidouchos.Open(context.Background(), kleidouchos.Config{"provider": "test-replaced"})
	if err != nil {
		t.Fatal(err)
	}
	s, err := store.Get(context.Background(), "myapp/db", nil)
	if err != nil || string(s.Bytes()) != "second" {
		t.Fatalf("got %v, %v; want the second provider's value", s, err)
	}
}

// Cached answers unsupported for a call the store it wraps lacks.
func TestCachedOfAGetOnlyStoreIsUnsupported(t *testing.T) {
	ctx := context.Background()
	c := kleidouchos.Cached(getOnly{memory.New(map[string][]byte{})}, time.Minute)
	_, err := c.List(ctx, "")
	_, errPrevious := c.Get(ctx, "a", &kleidouchos.GetOptions{Version: kleidouchos.Previous})
	for _, err := range []error{c.Set(ctx, "a", nil), c.Delete(ctx, "a"), err, errPrevious} {
		if k, _ := kleidouchos.KindOf(err); k != kleidouchos.Unsupported {
			t.Errorf("got %v, want unsupported", err)
		}
	}
}

// A version other than Current and Previous is unsupported, and never reaches the provider.
func TestOtherVersionIsUnsupported(t *testing.T) {
	c := kleidouchos.Cached(memory.New(map[string][]byte{"myapp/db": []byte("v")}), time.Minute)
	_, err := c.Get(context.Background(), "myapp/db", &kleidouchos.GetOptions{Version: kleidouchos.Previous + 1})
	if k, _ := kleidouchos.KindOf(err); k != kleidouchos.Unsupported {
		t.Fatalf("got %v, want unsupported", err)
	}
}

// memory: a change made to the map directly drops no previous value, and a set
// of a name the map no longer holds clears it, since that set replaced nothing.
func TestMemorySetOfANameTheMapLostClearsPrevious(t *testing.T) {
	ctx := context.Background()
	values := map[string][]byte{"myapp/db": []byte("one")}
	c, err := kleidouchos.Open(ctx, kleidouchos.Config{"provider": "memory", "values": values})
	if err != nil {
		t.Fatal(err)
	}
	if err := c.Set(ctx, "myapp/db", []byte("two")); err != nil {
		t.Fatal(err)
	}
	delete(values, "myapp/db")
	if s, err := c.GetPrevious(ctx, "myapp/db"); err != nil || string(s.Bytes()) != "one" {
		t.Fatalf("after a direct delete: got %v, want the value the set replaced", err)
	}
	if err := c.Set(ctx, "myapp/db", []byte("three")); err != nil {
		t.Fatal(err)
	}
	_, err = c.GetPrevious(ctx, "myapp/db")
	if k, _ := kleidouchos.KindOf(err); k != kleidouchos.NotFound {
		t.Fatalf("got %v, want not_found", err)
	}
}

// memory's own Get, used without a Client, honours the version too.
func TestMemoryStoreGetHonoursVersion(t *testing.T) {
	ctx := context.Background()
	s := memory.New(map[string][]byte{"myapp/db": []byte("one")})
	if err := s.(kleidouchos.Setter).Set(ctx, "myapp/db", []byte("two")); err != nil {
		t.Fatal(err)
	}
	if sec, err := s.Get(ctx, "myapp/db", &kleidouchos.GetOptions{Version: kleidouchos.Previous}); err != nil || string(sec.Bytes()) != "one" {
		t.Fatalf("previous: got %v, want the value the set replaced", err)
	}
	_, err := s.Get(ctx, "myapp/db", &kleidouchos.GetOptions{Version: kleidouchos.Previous + 1})
	if k, _ := kleidouchos.KindOf(err); k != kleidouchos.Unsupported {
		t.Fatalf("another version: got %v, want unsupported", err)
	}
}

// file's own Get, used without a Client, answers unsupported for any version but Current.
func TestFileStoreGetHonoursVersion(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(filepath.Join(dir, "db"), []byte("v"), 0o600); err != nil {
		t.Fatal(err)
	}
	s := file.New(dir, nil)
	for _, v := range []kleidouchos.Version{kleidouchos.Previous, kleidouchos.Previous + 1} {
		_, err := s.Get(context.Background(), "db", &kleidouchos.GetOptions{Version: v})
		if k, _ := kleidouchos.KindOf(err); k != kleidouchos.Unsupported {
			t.Errorf("version %d: got %v, want unsupported", v, err)
		}
	}
}
