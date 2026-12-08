package awssecretsmanager_test

import (
	"context"
	"testing"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

func TestHTTPClientOfTheWrongTypeIsInvalidConfig(t *testing.T) {
	_, err := kleidouchos.Open(context.Background(), kleidouchos.Config{"provider": "aws-secrets-manager", "region": "us-east-1", "httpClient": "not a client"})
	if k, _ := kleidouchos.KindOf(err); k != kleidouchos.InvalidConfig {
		t.Fatalf("got %v, want invalid_config", err)
	}
}
