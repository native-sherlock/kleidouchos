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
	mu   sync.RWMutex // the store's own calls only: the caller's own changes to the map are its to guard
	m    map[string][]byte
	prev map[string][]byte // the value the last Set of each name replaced
}

// New reads from values. The map is not copied, so changes to it are seen, and
// Set and Delete change it. GetPrevious gives the value the last Set of a name
// replaced; a change made to the map directly records none.
func New(values map[string][]byte) kleidouchos.Store {
	return &store{m: values, prev: map[string][]byte{}}
}

// Get reads the current value, or with opts.Version Previous, what GetPrevious
// gives, so the store used without a Client keeps the option too.
func (s *store) Get(ctx context.Context, name string, opts *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	switch {
	case opts == nil || opts.Version == kleidouchos.Current:
	case opts.Version == kleidouchos.Previous:
		return s.GetPrevious(ctx, name)
	default:
		return nil, kleidouchos.Errorf(kleidouchos.Unsupported, nil, "the provider does not support version %d", opts.Version)
	}
	s.mu.RLock()
	v, ok := s.m[name]
	s.mu.RUnlock()
	if !ok {
		return nil, kleidouchos.Errorf(kleidouchos.NotFound, nil, "no secret %q", name)
	}
	return kleidouchos.NewSecret(v), nil
}

func (s *store) GetPrevious(_ context.Context, name string) (*kleidouchos.Secret, error) {
	s.mu.RLock()
	v, ok := s.prev[name]
	s.mu.RUnlock()
	if !ok {
		return nil, kleidouchos.Errorf(kleidouchos.NotFound, nil, "no previous value of %q", name)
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
	if old, ok := s.m[name]; ok {
		s.prev[name] = old
	} else {
		delete(s.prev, name) // this Set replaced nothing
	}
	s.m[name] = slices.Clone(value)
	return nil
}

func (s *store) Delete(_ context.Context, name string) error {
	s.mu.Lock()
	delete(s.m, name)
	delete(s.prev, name)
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
