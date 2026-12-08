// Package memory is the "memory" provider, for tests: a map of names to values.
package memory

import (
	"context"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

type store map[string][]byte

// New reads from values. The map is not copied, so changes to it are seen.
func New(values map[string][]byte) kleidouchos.Store { return store(values) }

func (s store) Get(_ context.Context, name string, _ *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	v, ok := s[name]
	if !ok {
		return nil, kleidouchos.Errorf(kleidouchos.NotFound, nil, "no secret %q", name)
	}
	return kleidouchos.NewSecret(v), nil
}

// The setting "values" is a map[string][]byte (or map[string]string).
func init() {
	kleidouchos.Register("memory", func(_ context.Context, cfg kleidouchos.Config) (kleidouchos.Store, error) {
		switch v := cfg["values"].(type) {
		case nil:
			return New(map[string][]byte{}), nil
		case map[string][]byte:
			return New(v), nil
		case map[string]string:
			m := make(map[string][]byte, len(v))
			for k, s := range v {
				m[k] = []byte(s)
			}
			return New(m), nil
		}
		return nil, kleidouchos.Errorf(kleidouchos.InvalidConfig, nil, `setting "values" must be a map of names to values`)
	})
}
