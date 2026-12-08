package kleidouchos_test

import (
	"testing"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

// A null field is not a string (regression: it once decoded to "").
func TestFieldsRejectsNullField(t *testing.T) {
	_, err := kleidouchos.NewSecret([]byte(`{"username":null}`)).Fields()
	if k, _ := kleidouchos.KindOf(err); k != kleidouchos.InvalidValue {
		t.Fatalf("got %v", err)
	}
}
