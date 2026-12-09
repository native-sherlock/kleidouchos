package kleidouchos

import (
	"bytes"
	"context"
	"errors"
	"iter"
	"time"
)

// WatchOptions are the optional settings of a Watch.
type WatchOptions struct {
	// Interval is the wait from the end of one read to the start of the next:
	// 60 seconds when zero or less.
	Interval time.Duration
}

// Watch follows the secret name. It reads it at once, then again every
// interval, each read Fresh, so no cache hides a change. It gives the current
// value first, then each value whose bytes differ from the last one given. A
// secret the store does not hold is given once, as (nil, err) of kind
// not_found, and the loop goes on. A read that is unavailable, or that stops at
// DefaultTimeout, gives nothing, and the next interval reads again. Any other
// error is the last item. Cancelling ctx, which also cancels a read in flight,
// or leaving the loop, ends it with no error.
func Watch(ctx context.Context, store Store, name string, opts *WatchOptions) iter.Seq2[*Secret, error] {
	every := 60 * time.Second
	if opts != nil && opts.Interval > 0 {
		every = opts.Interval
	}
	c := &Client{store} // a provider's own Store keeps every rule of a call too
	return func(yield func(*Secret, error) bool) {
		var last *Secret // the last value given, nil after not_found
		given := false
		for {
			read, cancel := context.WithTimeout(ctx, DefaultTimeout) // ctx's own deadline ends the watch, not one read
			s, err := c.Get(read, name, &GetOptions{Fresh: true})
			cancel()
			wait := time.NewTimer(every) // from the end of the read, however long the caller takes
			switch kind, _ := KindOf(err); {
			case ctx.Err() != nil:
				return
			case kind == Unavailable, errors.Is(err, context.DeadlineExceeded):
				// gives nothing: the next interval reads again
			case err != nil && kind != NotFound:
				yield(nil, err)
				return
			case !given || !same(s, last):
				last, given = s, true
				if !yield(s, err) {
					return
				}
			}
			select {
			case <-ctx.Done():
				return
			case <-wait.C:
			}
		}
	}
}

// same tells whether two outcomes are one: both not_found (nil), or values of the same bytes.
func same(a, b *Secret) bool {
	return a == b || a != nil && b != nil && bytes.Equal(a.value, b.value)
}
