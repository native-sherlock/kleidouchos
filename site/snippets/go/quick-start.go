package main

import (
	"context"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	_ "github.com/native-sherlock/kleidouchos/go/vault"
)

func main() {
	ctx := context.Background()
	store, err := kleidouchos.Open(ctx, kleidouchos.Config{
		"provider": "vault",
		"address":  "https://vault.example:8200",
		"auth": map[string]any{
			"method": "kubernetes", "role": "myapp", "tokenFile": "/var/run/secrets/vault/token",
		},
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
	_ = fields
}
