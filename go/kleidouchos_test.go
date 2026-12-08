package kleidouchos_test

import (
	"context"
	"testing"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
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
