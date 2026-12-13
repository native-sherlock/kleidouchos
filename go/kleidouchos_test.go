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

// holdingStore keeps one value. While hold is set, a Get tells started it began
// and answers with what release sends.
type holdingStore struct {
	value   []byte
	hold    bool
	started chan struct{}
	release chan []byte
}

func (s *holdingStore) Get(context.Context, string, *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	if s.hold {
		s.started <- struct{}{}
		return kleidouchos.NewSecret(<-s.release), nil
	}
	return kleidouchos.NewSecret(s.value), nil
}

func (s *holdingStore) Set(_ context.Context, _ string, value []byte) error {
	s.value = value
	return nil
}

// A cached read that began before a set and ends after it gives its caller its
// own answer, but does not put that old value in the cache.
func TestCachedReadThatEndsAfterASetDoesNotKeepTheOldValue(t *testing.T) {
	ctx := context.Background()
	store := &holdingStore{value: []byte("one"), hold: true, started: make(chan struct{}), release: make(chan []byte)}
	c := kleidouchos.Cached(store, time.Minute)
	held := make(chan string)
	go func() {
		s, err := c.Get(ctx, "myapp/db", nil)
		if err != nil {
			t.Error(err)
			held <- ""
			return
		}
		held <- string(s.Bytes())
	}()
	<-store.started
	store.hold = false
	if err := c.Set(ctx, "myapp/db", []byte("two")); err != nil {
		t.Fatal(err)
	}
	store.release <- []byte("one")
	if v := <-held; v != "one" {
		t.Fatalf("the held read gave %q, want its own answer, one", v)
	}
	s, err := c.Get(ctx, "myapp/db", nil)
	if err != nil {
		t.Fatal(err)
	}
	if v := string(s.Bytes()); v != "two" {
		t.Fatalf("got %q, want two, read from the store", v)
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

// file's Delete removes a symlink inside dir, to a folder or dangling, like any
// other link, and leaves the folder it leads to.
func TestFileDeleteRemovesASymlinkToAFolder(t *testing.T) {
	dir := t.TempDir()
	if err := os.Mkdir(filepath.Join(dir, "folder"), 0o700); err != nil {
		t.Fatal(err)
	}
	for link, target := range map[string]string{"to-folder": "folder", "dangling": "missing"} {
		if err := os.Symlink(target, filepath.Join(dir, link)); err != nil {
			t.Fatal(err)
		}
		if err := file.New(dir, nil).(kleidouchos.Deleter).Delete(context.Background(), link); err != nil {
			t.Fatal(err)
		}
		if _, err := os.Lstat(filepath.Join(dir, link)); !os.IsNotExist(err) {
			t.Errorf("%s: the link is still there (%v)", link, err)
		}
	}
	if fi, err := os.Stat(filepath.Join(dir, "folder")); err != nil || !fi.IsDir() {
		t.Fatalf("the folder is gone: %v", err)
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
