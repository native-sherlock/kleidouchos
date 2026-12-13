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
	// writes counts sets and deletes. A read fills the cache only if none came
	// while it ran, or it could put back the value one replaced.
	writes int
}

// Cached keeps each secret for ttl. A read with Fresh set skips the cache and
// refreshes it. Errors are not kept. Set and Delete pass through to store and
// drop the name, whether they succeed or not; List and GetPrevious pass through.
// A call store lacks is unsupported.
func Cached(store Store, ttl time.Duration) *Client {
	return &Client{&cache{store: store, ttl: ttl, m: map[string]entry{}}}
}

func (c *cache) Get(ctx context.Context, name string, opts *GetOptions) (*Secret, error) {
	c.mu.Lock()
	e, ok := c.m[name]
	writes := c.writes
	c.mu.Unlock()
	if ok && !(opts != nil && opts.Fresh) && time.Now().Before(e.expires) {
		return e.secret, nil
	}
	s, err := c.store.Get(ctx, name, opts)
	if err != nil {
		return nil, err
	}
	c.mu.Lock()
	if c.writes == writes {
		c.m[name] = entry{s, time.Now().Add(c.ttl)}
	}
	c.mu.Unlock()
	return s, nil
}

func (c *cache) Set(ctx context.Context, name string, value []byte) error {
	defer c.drop(name)
	s, ok := c.store.(Setter)
	if !ok {
		return unsupported("set")
	}
	return s.Set(ctx, name, value)
}

func (c *cache) Delete(ctx context.Context, name string) error {
	defer c.drop(name)
	d, ok := c.store.(Deleter)
	if !ok {
		return unsupported("delete")
	}
	return d.Delete(ctx, name)
}

func (c *cache) List(ctx context.Context, prefix string) ([]string, error) {
	l, ok := c.store.(Lister)
	if !ok {
		return nil, unsupported("list")
	}
	return l.List(ctx, prefix)
}

func (c *cache) GetPrevious(ctx context.Context, name string) (*Secret, error) {
	p, ok := c.store.(PreviousGetter)
	if !ok {
		return nil, unsupported("the previous value")
	}
	return p.GetPrevious(ctx, name)
}

func (c *cache) drop(name string) {
	c.mu.Lock()
	delete(c.m, name)
	c.writes++
	c.mu.Unlock()
}
