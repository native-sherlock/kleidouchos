package kleidouchos

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"slices"
	"strings"
	"sync"
	"time"
)

// DefaultTimeout bounds a call whose context carries no deadline.
const DefaultTimeout = 10 * time.Second

// Kind tells errors apart without reading their messages.
type Kind string

const (
	NotFound        Kind = "not_found"
	Denied          Kind = "denied"
	Unavailable     Kind = "unavailable"
	InvalidValue    Kind = "invalid_value"
	Unsupported     Kind = "unsupported"
	UnknownProvider Kind = "unknown_provider"
	InvalidConfig   Kind = "invalid_config"
)

// Error is every error kleidouchos returns, apart from a caller's own
// cancellation or deadline, which comes back as the context's error.
// Its message never holds a secret's value or a token; Err is the cause, for errors.Is.
type Error struct {
	Kind    Kind
	Message string
	Err     error
}

func (e *Error) Error() string { return string(e.Kind) + ": " + e.Message }
func (e *Error) Unwrap() error { return e.Err }

// Errorf makes an Error. The message must not hold a value or a token.
func Errorf(kind Kind, cause error, format string, args ...any) *Error {
	return &Error{Kind: kind, Message: fmt.Sprintf(format, args...), Err: cause}
}

// KindOf returns the kind of err, and false when err is not an Error.
func KindOf(err error) (Kind, bool) {
	var e *Error
	if errors.As(err, &e) {
		return e.Kind, true
	}
	return "", false
}

// GetOptions are the optional settings of one read.
type GetOptions struct {
	// Fresh skips any cache.
	Fresh bool
	// Version picks which value: Current, the default, or Previous.
	Version Version
}

// Version picks which value of a secret a read gives.
type Version int

const (
	// Current is the secret's value.
	Current Version = iota
	// Previous is the value the secret had before its last change. A secret with
	// no earlier value, or whose earlier value the store no longer holds, is
	// not_found. No cache holds it.
	Previous
)

// Store reads secrets by name. A nil opts means no options, and the Client
// asks a provider's Get for the current value only. A provider's Store that can
// also write, delete, list or read the previous value implements Setter,
// Deleter, Lister or PreviousGetter; the Client that Open returns answers
// unsupported for a call it lacks.
type Store interface {
	Get(ctx context.Context, name string, opts *GetOptions) (*Secret, error)
}

// Setter is a Store that can store value under name, creating the secret or
// replacing its value.
type Setter interface {
	Set(ctx context.Context, name string, value []byte) error
}

// Deleter is a Store that can delete a secret. Deleting a name the store does
// not hold is not an error.
type Deleter interface {
	Delete(ctx context.Context, name string) error
}

// Lister is a Store that can list its names. It may return names that do not
// begin with prefix, in any order: the Client keeps those that do, sorted.
type Lister interface {
	List(ctx context.Context, prefix string) ([]string, error)
}

// PreviousGetter is a Store that keeps earlier values: GetPrevious reads the
// value name had before its last change, and not_found when there is none.
type PreviousGetter interface {
	GetPrevious(ctx context.Context, name string) (*Secret, error)
}

// Factory builds a provider's Store from its configuration.
type Factory func(ctx context.Context, cfg Config) (Store, error)

var (
	mu        sync.RWMutex
	providers = map[string]Factory{}
)

// Register adds a provider. Registering an id again replaces its provider, a
// built-in's too, so a test can put its own in its place.
func Register(id string, f Factory) {
	mu.Lock()
	defer mu.Unlock()
	providers[id] = f
}

// Open builds the Store the configuration's "provider" names, as a Client.
func Open(ctx context.Context, cfg Config) (*Client, error) {
	id, err := cfg.String("provider")
	if err != nil {
		return nil, err
	}
	if id == "" {
		return nil, Errorf(InvalidConfig, nil, `missing setting "provider"`)
	}
	mu.RLock()
	f := providers[id]
	mu.RUnlock()
	if f == nil {
		return nil, Errorf(UnknownProvider, nil, "no provider %q is registered", id)
	}
	s, err := f(ctx, cfg)
	if err != nil {
		return nil, err
	}
	return &Client{s}, nil
}

// Client has every call, with the rules every provider keeps: a call stops when
// ctx is done, and after DefaultTimeout when ctx has no deadline, ending with
// the context's error; an empty name is not_found, before the provider is
// asked; a call the provider lacks is unsupported.
type Client struct{ store Store }

var _ Store = (*Client)(nil)

// Get reads the secret name: its current value, or with opts.Version
// Previous, what GetPrevious gives. Any other version is unsupported.
func (c *Client) Get(ctx context.Context, name string, opts *GetOptions) (*Secret, error) {
	if opts != nil && opts.Version == Previous {
		return c.GetPrevious(ctx, name)
	}
	ctx, cancel, err := limit(ctx)
	if err != nil {
		return nil, err
	}
	defer cancel()
	switch {
	case name == "":
		return nil, noSecret(name)
	case opts != nil && opts.Version != Current:
		return nil, unsupported(fmt.Sprintf("version %d", opts.Version))
	}
	return c.store.Get(ctx, name, opts)
}

// GetPrevious reads the value name had before its last change, from the store:
// no cache holds it. A secret with no earlier value is not_found.
func (c *Client) GetPrevious(ctx context.Context, name string) (*Secret, error) {
	ctx, cancel, err := limit(ctx)
	if err != nil {
		return nil, err
	}
	defer cancel()
	p, ok := c.store.(PreviousGetter)
	switch {
	case name == "":
		return nil, noSecret(name)
	case !ok:
		return nil, unsupported("the previous value")
	}
	return p.GetPrevious(ctx, name)
}

// Set stores value under name, creating the secret or replacing its value.
func (c *Client) Set(ctx context.Context, name string, value []byte) error {
	ctx, cancel, err := limit(ctx)
	if err != nil {
		return err
	}
	defer cancel()
	s, ok := c.store.(Setter)
	switch {
	case name == "":
		return noSecret(name)
	case !ok:
		return unsupported("set")
	}
	return s.Set(ctx, name, value)
}

// SetFields stores fields as their JSON object, which Secret.Fields reads back.
func (c *Client) SetFields(ctx context.Context, name string, fields map[string]string) error {
	if fields == nil {
		fields = map[string]string{} // {}, not null
	}
	b, _ := json.Marshal(fields) // a map of strings always encodes
	return c.Set(ctx, name, b)
}

// Delete removes the secret name. Deleting a name the store does not hold is
// not an error.
func (c *Client) Delete(ctx context.Context, name string) error {
	ctx, cancel, err := limit(ctx)
	if err != nil {
		return err
	}
	defer cancel()
	d, ok := c.store.(Deleter)
	switch {
	case name == "":
		return noSecret(name)
	case !ok:
		return unsupported("delete")
	}
	return d.Delete(ctx, name)
}

// List returns every name that begins with prefix, compared byte for byte,
// sorted by their UTF-8 bytes. The empty prefix lists every name.
func (c *Client) List(ctx context.Context, prefix string) ([]string, error) {
	ctx, cancel, err := limit(ctx)
	if err != nil {
		return nil, err
	}
	defer cancel()
	l, ok := c.store.(Lister)
	if !ok {
		return nil, unsupported("list")
	}
	names, err := l.List(ctx, prefix)
	if err != nil {
		return nil, err
	}
	names = slices.DeleteFunc(names, func(n string) bool { return !strings.HasPrefix(n, prefix) })
	slices.Sort(names) // Go compares strings by their bytes
	return names, nil
}

// limit stops a call the caller already cancelled and, when ctx has no
// deadline, gives the call DefaultTimeout.
func limit(ctx context.Context) (context.Context, context.CancelFunc, error) {
	if err := ctx.Err(); err != nil {
		return nil, nil, err
	}
	if _, ok := ctx.Deadline(); ok {
		return ctx, func() {}, nil
	}
	ctx, cancel := context.WithTimeout(ctx, DefaultTimeout)
	return ctx, cancel, nil
}

func noSecret(name string) *Error { return Errorf(NotFound, nil, "no secret %q", name) }

func unsupported(call string) *Error {
	return Errorf(Unsupported, nil, "the provider does not support %s", call)
}
