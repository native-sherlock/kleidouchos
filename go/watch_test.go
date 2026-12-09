package kleidouchos_test

import (
	"context"
	"iter"
	"testing"
	"testing/synctest"
	"time"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	"github.com/native-sherlock/kleidouchos/go/memory"
)

// failsOnce answers its first read with first's error, and every later one with a value.
type failsOnce struct {
	reads int
	first func(ctx context.Context) error
}

func (f *failsOnce) Get(ctx context.Context, _ string, _ *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	if f.reads++; f.reads == 1 {
		return nil, f.first(ctx)
	}
	return kleidouchos.NewSecret([]byte("v")), nil
}

// A read that is unavailable, or that stops at its limit, gives nothing, and
// the next interval, the default one for zero or less, reads again.
func TestWatchReadsAgainAfterAFailedRead(t *testing.T) {
	unavailable := func(context.Context) error { return kleidouchos.Errorf(kleidouchos.Unavailable, nil, "down") }
	hangs := func(ctx context.Context) error { <-ctx.Done(); return ctx.Err() }
	for _, c := range []struct {
		name  string
		first func(context.Context) error
		opts  *kleidouchos.WatchOptions
		want  time.Duration
	}{
		{"unavailable", unavailable, &kleidouchos.WatchOptions{Interval: time.Second}, time.Second},
		{"hangs past the limit", hangs, &kleidouchos.WatchOptions{Interval: time.Second}, kleidouchos.DefaultTimeout + time.Second},
		{"no options", unavailable, nil, time.Minute},
		{"zero interval", unavailable, &kleidouchos.WatchOptions{}, time.Minute},
		{"negative interval", unavailable, &kleidouchos.WatchOptions{Interval: -time.Second}, time.Minute},
	} {
		t.Run(c.name, func(t *testing.T) {
			synctest.Test(t, func(t *testing.T) {
				start := time.Now()
				for s, err := range kleidouchos.Watch(t.Context(), &failsOnce{first: c.first}, "myapp/db", c.opts) {
					if err != nil || string(s.Bytes()) != "v" {
						t.Fatalf("got %v, %v; want the value", s, err)
					}
					break
				}
				if got := time.Since(start); got != c.want {
					t.Errorf("the value came after %v, want %v", got, c.want)
				}
			})
		})
	}
}

// A watch that waits stops at once when its context is cancelled, pulled through iter.Pull2.
func TestWatchStopsWhileItWaits(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		ctx, cancel := context.WithCancel(t.Context())
		store := memory.New(map[string][]byte{"myapp/db": []byte("v")})
		next, stop := iter.Pull2(kleidouchos.Watch(ctx, store, "myapp/db", &kleidouchos.WatchOptions{Interval: time.Hour}))
		defer stop()
		if _, err, ok := next(); !ok || err != nil {
			t.Fatalf("first event: %v, %t", err, ok)
		}
		start := time.Now()
		cancel()
		if s, err, ok := next(); ok {
			t.Fatalf("got %v, %v after the context was cancelled", s, err)
		}
		if waited := time.Since(start); waited != 0 {
			t.Errorf("stopped after %v, want at once", waited)
		}
	})
}
