package kleidouchos

import (
	"context"
	"errors"
	"fmt"
	"sync"
	"time"
)

// DefaultTimeout bounds a read whose context carries no deadline.
const DefaultTimeout = 10 * time.Second

// Kind tells errors apart without reading their messages.
type Kind string

const (
	NotFound        Kind = "not_found"
	Denied          Kind = "denied"
	Unavailable     Kind = "unavailable"
	InvalidValue    Kind = "invalid_value"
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
}

// Store reads secrets by name. A nil opts means no options.
type Store interface {
	Get(ctx context.Context, name string, opts *GetOptions) (*Secret, error)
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

// Open builds the Store the configuration's "provider" names.
func Open(ctx context.Context, cfg Config) (Store, error) {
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
	return limited{s}, nil
}

// limited stops a read the caller already cancelled, refuses an empty name for
// every provider, and gives up after DefaultTimeout when the caller set no deadline.
type limited struct{ Store }

func (l limited) Get(ctx context.Context, name string, opts *GetOptions) (*Secret, error) {
	if err := ctx.Err(); err != nil {
		return nil, err
	}
	if name == "" {
		return nil, Errorf(NotFound, nil, "no secret %q", name)
	}
	if _, ok := ctx.Deadline(); !ok {
		var cancel context.CancelFunc
		ctx, cancel = context.WithTimeout(ctx, DefaultTimeout)
		defer cancel()
	}
	return l.Store.Get(ctx, name, opts)
}
