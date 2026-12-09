package conformance

import (
	"bytes"
	"cmp"
	"context"
	"encoding/base64"
	"errors"
	"fmt"
	"iter"
	"log/slog"
	"maps"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"sync"
	"testing"
	"time"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

// ErrSkip, wrapped, makes Run skip a case the fixture cannot set up.
var ErrSkip = errors.New("skip")

// Fixture is one case's store, set up by a provider's tests.
type Fixture interface {
	// Config is the provider's base configuration, with provider id and any
	// address or directory.
	Config() kleidouchos.Config
	// Prepare may adjust the configuration after the case's own settings are merged in.
	Prepare(cfg kleidouchos.Config) error
	// Set puts or changes a secret, as an operator would.
	Set(name string, value []byte) error
	// RevokeToken makes the store refuse the token the provider holds.
	RevokeToken() error
	// Signins counts sign-ins the store saw since the case began.
	Signins() int
}

// OperatorDeleter is a Fixture that can delete a secret, as an operator would.
type OperatorDeleter interface{ Delete(name string) error }

// Namespacer is a Fixture whose store keeps each case's names apart under a
// prefix of its own: the harness puts every name and list's prefix in it, and
// takes it off the names list returns, while the case's own names stay in the data.
type Namespacer interface{ Namespace() string }

// NewFixture sets up a fixture for c, with c's seeds, and registers its own cleanup on t.
type NewFixture func(t *testing.T, c *Case) (Fixture, error)

// Run runs every case that lists provider.
func Run(t *testing.T, dir, provider string, newFixture NewFixture) {
	cases, err := Load(dir, provider)
	if err != nil {
		t.Fatal(err)
	}
	if len(cases) == 0 {
		t.Fatalf("no case lists %q", provider)
	}
	for i := range cases {
		c := &cases[i]
		t.Run(c.Name, func(t *testing.T) {
			fx, err := newFixture(t, c)
			if errors.Is(err, ErrSkip) {
				t.Skip(err)
			}
			if err != nil {
				t.Fatal(err)
			}
			runCase(t, c, fx)
		})
	}
}

const leakMarker1, leakMarker2 = "SENTINEL-value", "SENTINEL-token"

func runCase(t *testing.T, c *Case, fx Fixture) {
	var logs bytes.Buffer
	old := slog.Default()
	slog.SetDefault(slog.New(slog.NewTextHandler(&logs, nil)))
	defer slog.SetDefault(old)

	cfg := merge(fx.Config(), c.Config)
	if err := fx.Prepare(cfg); err != nil {
		t.Fatal(err)
	}
	store, err := kleidouchos.Open(context.Background(), cfg)
	if c.ExpectOpen != nil {
		wantKind(t, err, c.ExpectOpen.Error)
		return
	}
	if err != nil {
		t.Fatalf("open: %v", err)
	}
	if c.Cached != nil {
		store = kleidouchos.Cached(store, time.Duration(c.Cached.TtlMs)*time.Millisecond)
	}
	var ops sync.Mutex // held by an operator's change and by each read of the watch
	var w *watcher
	defer func() {
		if w != nil {
			w.end(t, len(c.Steps))
		}
	}()
	for i, s := range c.Steps {
		switch {
		case s.OperatorSet != nil:
			for n, v := range s.OperatorSet {
				ops.Lock()
				err := fx.Set(n, v)
				ops.Unlock()
				if err != nil {
					stepFailed(t, i, err)
				}
			}
		case s.OperatorDelete != nil:
			d, ok := fx.(OperatorDeleter)
			if !ok {
				stepFailed(t, i, ErrSkip)
			}
			if err := d.Delete(*s.OperatorDelete); err != nil {
				stepFailed(t, i, err)
			}
		case s.FileMode != nil:
			dir, _ := cfg["dir"].(string)
			fi, err := os.Stat(filepath.Join(dir, *s.FileMode))
			if err != nil {
				stepFailed(t, i, err)
			}
			if got := fmt.Sprintf("%04o", fi.Mode().Perm()); got != s.Expect.Mode {
				t.Errorf("step %d: %s has mode %s, want %s", i, *s.FileMode, got, s.Expect.Mode)
			}
		case s.Set != nil, s.Delete != nil, s.List != nil:
			runCall(t, i, store, s, fx)
		case s.RevokeToken:
			if err := fx.RevokeToken(); err != nil {
				stepFailed(t, i, err)
			}
		case s.Watch != nil:
			ctx, cancel := context.WithCancel(context.Background())
			opts := &kleidouchos.WatchOptions{Interval: time.Duration(s.IntervalMs) * time.Millisecond}
			next, stop := iter.Pull2(kleidouchos.Watch(ctx, between{store, &ops}, qualify(fx, *s.Watch), opts))
			w = &watcher{cancel: cancel, next: next, stop: stop}
		case s.Next != nil:
			s.Expect = *s.Next // so its signins are checked below, as any step's
			w.check(t, i, s)
		case s.StopWatch:
			w.end(t, i)
		case s.Get != nil:
			n := max(s.Concurrent, 1)
			var wg sync.WaitGroup
			for range n {
				wg.Go(func() { runGet(t, i, store, s, fx) })
			}
			wg.Wait()
		}
		if s.Expect.Signins != nil && fx.Signins() != *s.Expect.Signins {
			t.Errorf("step %d: %d sign-ins, want %d", i, fx.Signins(), *s.Expect.Signins)
		}
	}
	for _, m := range []string{leakMarker1, leakMarker2} {
		if strings.Contains(logs.String(), m) {
			t.Errorf("a log line holds %q", m)
		}
	}
}

func runGet(t *testing.T, i int, store kleidouchos.Store, s Step, fx Fixture) {
	ctx, cancel := callContext(s)
	defer cancel()
	start := time.Now()
	opts := &kleidouchos.GetOptions{Fresh: s.Fresh}
	if s.Version == "previous" {
		opts.Version = kleidouchos.Previous
	}
	sec, err := store.Get(ctx, qualify(fx, *s.Get), opts)
	if resultLeft(t, i, err, time.Since(start), s.Expect) {
		checkValue(t, i, sec, s.Expect)
	}
}

// checkValue checks a secret a call gave against e.
func checkValue(t *testing.T, i int, sec *kleidouchos.Secret, e Expect) {
	t.Helper()
	switch {
	case e.FieldsError != "":
		_, err := sec.Fields()
		wantKind(t, err, e.FieldsError)
	case e.Bytes != nil:
		if string(sec.Bytes()) != *e.Bytes {
			t.Errorf("step %d: bytes differ from the expected value", i)
		}
	case e.Base64 != nil:
		if base64.StdEncoding.EncodeToString(sec.Bytes()) != *e.Base64 {
			t.Errorf("step %d: bytes differ from the expected value", i)
		}
	case e.Fields != nil:
		got, err := sec.Fields()
		if err != nil || !maps.Equal(got, *e.Fields) {
			t.Errorf("step %d: fields %v (err %v), want %v", i, got, err, *e.Fields)
		}
	}
}

// watcher is a case's one watch, pulled an event at a time. A pull whose event
// has not come in time stays pending, and the next pull takes its event.
type watcher struct {
	cancel  context.CancelFunc
	next    func() (*kleidouchos.Secret, error, bool)
	stop    func()
	pending chan event
}

type event struct {
	secret *kleidouchos.Secret
	err    error
	ok     bool // false once the watch has ended
}

// pull waits up to within for the watch's next event, and reports whether it came.
func (w *watcher) pull(within time.Duration) (event, bool) {
	if w.pending == nil {
		w.pending = make(chan event, 1)
		go func(ch chan<- event) {
			s, err, ok := w.next()
			ch <- event{s, err, ok}
		}(w.pending)
	}
	select {
	case e := <-w.pending:
		w.pending = nil
		return e, true
	case <-time.After(within):
		return event{}, false
	}
}

// check runs a next step: the watch's next event, within the step's withinMs, meets s.Expect.
func (w *watcher) check(t *testing.T, i int, s Step) {
	e := s.Expect
	within := time.Duration(cmp.Or(s.WithinMs, 5000)) * time.Millisecond
	ev, came := w.pull(within)
	switch {
	case e.None:
		if came {
			t.Errorf("step %d: want no event, got %v, %v (ended %t)", i, ev.secret, ev.err, !ev.ok)
		}
	case !came:
		t.Errorf("step %d: no event within %v", i, within)
	case !ev.ok:
		t.Errorf("step %d: the watch ended", i)
	case e.Ended != "":
		resultLeft(t, i, ev.err, 0, Expect{Error: e.Ended})
		if after, came := w.pull(time.Second); !came || after.ok {
			t.Errorf("step %d: the watch went on after %v", i, ev.err)
		}
	case resultLeft(t, i, ev.err, 0, e):
		checkValue(t, i, ev.secret, e)
	}
}

// end stops the watch and checks that it ends, without an error, within one second.
func (w *watcher) end(t *testing.T, i int) {
	w.cancel()
	deadline := time.Now().Add(time.Second)
	for {
		ev, came := w.pull(time.Until(deadline))
		switch {
		case !came:
			t.Errorf("step %d: the watch did not end within one second of being stopped", i)
			return // its pull still runs, so stop may not be called
		case ev.err != nil:
			t.Errorf("step %d: the stopped watch gave %v", i, ev.err)
		case !ev.ok:
			w.stop()
			return
		}
	}
}

// between keeps a watch's reads and an operator's changes apart, so a change
// comes between calls, as in a real store: a memory fixture's map has no lock,
// and a file fixture rewrites a file in place.
type between struct {
	kleidouchos.Store
	ops *sync.Mutex
}

func (b between) Get(ctx context.Context, name string, opts *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	b.ops.Lock()
	defer b.ops.Unlock()
	return b.Store.Get(ctx, name, opts)
}

// runCall runs a set, delete or list step.
func runCall(t *testing.T, i int, store *kleidouchos.Client, s Step, fx Fixture) {
	ctx, cancel := callContext(s)
	defer cancel()
	ns := ""
	if n, ok := fx.(Namespacer); ok {
		ns = n.Namespace()
	}
	start := time.Now()
	var names []string
	var err error
	switch {
	case s.Set != nil && s.Value.Fields != nil:
		err = store.SetFields(ctx, qualify(fx, *s.Set), s.Value.Fields)
	case s.Set != nil:
		err = store.Set(ctx, qualify(fx, *s.Set), s.Value.Bytes)
	case s.Delete != nil:
		err = store.Delete(ctx, qualify(fx, *s.Delete))
	default:
		names, err = store.List(ctx, ns+*s.List)
	}
	if resultLeft(t, i, err, time.Since(start), s.Expect) && s.Expect.Names != nil {
		for j, n := range names {
			names[j] = strings.TrimPrefix(n, ns)
		}
		if !slices.Equal(names, *s.Expect.Names) {
			t.Errorf("step %d: names %q, want %q", i, names, *s.Expect.Names)
		}
	}
}

// callContext is a step's context: cancelled before the call for the signal
// "cancelled", and with the step's own limit.
func callContext(s Step) (context.Context, context.CancelFunc) {
	ctx, cancel := context.WithCancel(context.Background())
	if s.Signal == "cancelled" {
		cancel()
	}
	if s.LimitMs == 0 {
		return ctx, cancel
	}
	ctx, stop := context.WithTimeout(ctx, time.Duration(s.LimitMs)*time.Millisecond)
	return ctx, func() { stop(); cancel() }
}

// qualify puts a name in the fixture's namespace; the empty name stays empty.
func qualify(fx Fixture, name string) string {
	if n, ok := fx.(Namespacer); ok && name != "" {
		return n.Namespace() + name
	}
	return name
}

// resultLeft checks that err holds no marker, and how the call ended when the
// step expects it stopped or failed, or it failed anyway. It reports whether
// the call's result is left to check.
func resultLeft(t *testing.T, i int, err error, elapsed time.Duration, e Expect) bool {
	t.Helper()
	if err != nil {
		for _, m := range []string{leakMarker1, leakMarker2} {
			if strings.Contains(err.Error(), m) {
				t.Errorf("step %d: the error holds %q: %v", i, m, err)
			}
		}
	}
	switch {
	case e.Stopped:
		if !errors.Is(err, context.Canceled) && !errors.Is(err, context.DeadlineExceeded) {
			t.Errorf("step %d: want the call stopped, got %v", i, err)
		}
		if e.ElapsedMs != nil && (elapsed < time.Duration(e.ElapsedMs.Min)*time.Millisecond || elapsed > time.Duration(e.ElapsedMs.Max)*time.Millisecond) {
			t.Errorf("step %d: stopped after %v, want %d..%d ms", i, elapsed, e.ElapsedMs.Min, e.ElapsedMs.Max)
		}
	case e.Error != "":
		wantKind(t, err, e.Error)
	case err != nil:
		t.Errorf("step %d: %v", i, err)
	default:
		return true
	}
	return false
}

func wantKind(t *testing.T, err error, want string) {
	t.Helper()
	if k, ok := kleidouchos.KindOf(err); !ok || string(k) != want {
		t.Errorf("error %v, want kind %s", err, want)
	}
}

// merge lays over on base: objects merge, null removes, anything else replaces.
func merge(base kleidouchos.Config, over map[string]any) kleidouchos.Config {
	out := kleidouchos.Config{}
	for k, v := range base {
		out[k] = clone(v)
	}
	mergeInto(out, over)
	return out
}

func mergeInto(dst map[string]any, over map[string]any) {
	for k, v := range over {
		switch o := v.(type) {
		case nil:
			delete(dst, k)
		case map[string]any:
			d, ok := dst[k].(map[string]any)
			if !ok {
				d = map[string]any{}
				dst[k] = d
			}
			mergeInto(d, o)
		default:
			dst[k] = v
		}
	}
}

func clone(v any) any {
	if m, ok := v.(map[string]any); ok {
		c := map[string]any{}
		for k, x := range m {
			c[k] = clone(x)
		}
		return c
	}
	return v
}

func stepFailed(t *testing.T, i int, err error) {
	t.Helper()
	if errors.Is(err, ErrSkip) {
		t.Skip(err)
	}
	t.Fatalf("step %d: %v", i, err)
}
