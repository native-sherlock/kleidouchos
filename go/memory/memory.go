// Package memory is the "memory" provider, for tests: a map of names to values.
package memory

import (
	"context"
	"maps"
	"slices"
	"sync"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

type store struct {
	mu sync.RWMutex // the store's own calls only: the caller's own changes to the map are its to guard
	m  map[string][]byte
}

// New reads from values. The map is not copied, so changes to it are seen, and
// Set and Delete change it.
func New(values map[string][]byte) kleidouchos.Store { return &store{m: values} }

func (s *store) Get(_ context.Context, name string, _ *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	s.mu.RLock()
	v, ok := s.m[name]
	s.mu.RUnlock()
	if !ok {
		return nil, kleidouchos.Errorf(kleidouchos.NotFound, nil, "no secret %q", name)
	}
	return kleidouchos.NewSecret(v), nil
}

// Set copies value, so a caller that clears its own buffer afterwards keeps the secret.
func (s *store) Set(_ context.Context, name string, value []byte) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.m == nil {
		s.m = map[string][]byte{}
	}
	s.m[name] = slices.Clone(value)
	return nil
}

func (s *store) Delete(_ context.Context, name string) error {
	s.mu.Lock()
	delete(s.m, name)
	s.mu.Unlock()
	return nil
}

func (s *store) List(context.Context, string) ([]string, error) {
	s.mu.RLock()
	defer s.mu.RUnlock()
	return slices.Collect(maps.Keys(s.m)), nil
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
