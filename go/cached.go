package kleidouchos

import (
	"context"
	"sync"
	"time"
)

type entry struct {
	secret  *Secret
	expires time.Time
}

type cache struct {
	store Store
	ttl   time.Duration
	mu    sync.Mutex
	m     map[string]entry
}

// Cached keeps each secret for ttl. A read with Fresh set skips the cache and
// refreshes it. Errors are not kept.
func Cached(store Store, ttl time.Duration) Store {
	return &cache{store: store, ttl: ttl, m: map[string]entry{}}
}

func (c *cache) Get(ctx context.Context, name string, opts *GetOptions) (*Secret, error) {
	fresh := opts != nil && opts.Fresh
	if !fresh {
		c.mu.Lock()
		e, ok := c.m[name]
		c.mu.Unlock()
		if ok && time.Now().Before(e.expires) {
			return e.secret, nil
		}
	}
	s, err := c.store.Get(ctx, name, opts)
	if err != nil {
		return nil, err
	}
	c.mu.Lock()
	c.m[name] = entry{s, time.Now().Add(c.ttl)}
	c.mu.Unlock()
	return s, nil
}
