package kleidouchos_test

import (
	"context"
	"fmt"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	_ "github.com/native-sherlock/kleidouchos/go/memory"
)

// A provider is picked by configuration; the code that reads does not change.
func Example() {
	ctx := context.Background()
	store, err := kleidouchos.Open(ctx, kleidouchos.Config{
		"provider": "memory",
		"values":   map[string]string{"myapp/db": `{"username":"app","password":"example"}`},
	})
	if err != nil {
		panic(err)
	}
	secret, err := store.Get(ctx, "myapp/db", nil)
	if err != nil {
		panic(err)
	}
	fields, err := secret.Fields()
	if err != nil {
		panic(err)
	}
	fmt.Println(fields["username"])
	// Output: app
}
