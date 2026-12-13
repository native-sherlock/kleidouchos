// Package vault is the "vault" provider, also registered as "openbao": HashiCorp
// Vault and OpenBao, which keeps Vault's API, read, written, deleted and listed
// in the key-value store version 2, whose versions give the previous value.
package vault

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"strings"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

const maxBody = 8 << 20

type store struct {
	base      *url.URL
	mount     string
	method    string // "kubernetes" or "token"
	role      string
	tokenFile string
	loginPath string
	client    *http.Client

	// signingIn, a lock a read can stop waiting for, guards the token and its
	// generation. A read whose token was refused asks refresh with the generation
	// it used, so concurrent reads share one sign-in. A sign-in runs under the
	// context of the read that holds the lock; if that read stops, the next
	// waiting read finds no new token and signs in under its own.
	signingIn chan struct{}
	token     string
	gen       int
}

func newStore(cfg kleidouchos.Config) (*store, error) {
	bad := func(format string, args ...any) error {
		return kleidouchos.Errorf(kleidouchos.InvalidConfig, nil, format, args...)
	}
	address, err := cfg.String("address")
	if err != nil {
		return nil, err
	}
	base, perr := url.Parse(address)
	if address == "" || perr != nil || (base.Scheme != "http" && base.Scheme != "https") || base.Host == "" ||
		strings.ContainsAny(address, "?#") { // a query or a fragment, even an empty one
		return nil, bad(`setting "address" must be an http or https URL with no query or fragment`)
	}
	mount, err := cfg.String("mount")
	if err != nil {
		return nil, err
	}
	if mount = strings.Trim(mount, "/"); mount == "" {
		mount = "secret"
	}
	if !plainPath(mount) {
		return nil, bad(`setting "mount" must have no empty, "." or ".." part, and no "%%", "?" or "#"`)
	}
	auth, err := cfg.Map("auth")
	if err != nil {
		return nil, err
	}
	str := func(k string) (string, error) { return kleidouchos.Config(auth).String(k) }
	s := &store{base: base, mount: mount, client: http.DefaultClient, signingIn: make(chan struct{}, 1)}
	if v, ok := cfg["httpClient"]; ok && v != nil {
		if s.client, ok = v.(*http.Client); !ok || s.client == nil {
			return nil, bad(`setting "httpClient" must be an *http.Client`)
		}
	}
	if s.method, err = str("method"); err != nil {
		return nil, err
	}
	if s.tokenFile, err = str("tokenFile"); err != nil {
		return nil, err
	}
	if s.role, err = str("role"); err != nil {
		return nil, err
	}
	if s.loginPath, err = str("path"); err != nil {
		return nil, err
	}
	if s.loginPath = strings.Trim(s.loginPath, "/"); s.loginPath == "" {
		s.loginPath = "kubernetes"
	}
	if !plainPath(s.loginPath) {
		return nil, bad(`setting "auth.path" must have no empty, "." or ".." part, and no "%%", "?" or "#"`)
	}
	switch s.method {
	case "kubernetes":
		if s.role == "" || s.tokenFile == "" {
			return nil, bad(`auth method "kubernetes" needs "role" and "tokenFile"`)
		}
	case "token":
		if s.tokenFile == "" {
			return nil, bad(`auth method "token" needs "tokenFile"`)
		}
	default:
		return nil, bad(`setting "auth" needs a "method", "kubernetes" or "token"`)
	}
	return s, nil
}

func (s *store) Get(ctx context.Context, name string, _ *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	target, err := s.secretURL("data", name)
	if err != nil {
		return nil, err
	}
	body, err := s.read(ctx, target, name)
	if err != nil {
		return nil, err
	}
	return parse(body)
}

// GetPrevious reads the current version's number n, then version n-1, so it
// needs no permission beyond Get's. A set between the two can make it give an
// older value.
func (s *store) GetPrevious(ctx context.Context, name string) (*kleidouchos.Secret, error) {
	target, err := s.secretURL("data", name)
	if err != nil {
		return nil, err
	}
	body, err := s.read(ctx, target, name)
	if err != nil {
		return nil, err
	}
	var r struct {
		Data struct{ Metadata struct{ Version int } }
	}
	switch {
	case json.Unmarshal(body, &r) != nil, r.Data.Metadata.Version < 1: // missing or null decodes as 0
		return nil, notKV2()
	case r.Data.Metadata.Version == 1:
		return nil, kleidouchos.Errorf(kleidouchos.NotFound, nil, "no previous value of %q", name)
	}
	if body, err = s.read(ctx, fmt.Sprintf("%s?version=%d", target, r.Data.Metadata.Version-1), name); err != nil {
		return nil, err // a version deleted or destroyed is a 404
	}
	return parse(body)
}

// read GETs target, a version of name, and gives the store's answer.
func (s *store) read(ctx context.Context, target, name string) ([]byte, error) {
	status, body, err := s.call(ctx, http.MethodGet, target, nil)
	switch {
	case err != nil:
		return nil, err
	case status == http.StatusOK:
		return body, nil
	case status == http.StatusNotFound:
		return nil, noSecret(name)
	}
	return nil, answered(status)
}

// Set writes value's fields as a new version of name.
func (s *store) Set(ctx context.Context, name string, value []byte) error {
	target, err := s.secretURL("data", name)
	if err != nil {
		return err
	}
	fields, err := kleidouchos.NewSecret(value).Fields() // its error holds no part of the value
	if err != nil {
		return err
	}
	payload, _ := json.Marshal(map[string]any{"data": fields})
	status, _, err := s.call(ctx, http.MethodPost, target, payload)
	if err != nil || status/100 == 2 {
		return err
	}
	return answered(status)
}

// Delete removes every version of name, for good.
func (s *store) Delete(ctx context.Context, name string) error {
	target, err := s.secretURL("metadata", name)
	if err != nil {
		return err
	}
	status, _, err := s.call(ctx, http.MethodDelete, target, nil)
	if err != nil || status/100 == 2 || status == http.StatusNotFound {
		return err
	}
	return answered(status)
}

// List walks the folders, from the one prefix is in, that could hold a name
// beginning with prefix, one request each. The Client filters and sorts.
func (s *store) List(ctx context.Context, prefix string) ([]string, error) {
	return s.walk(ctx, prefix[:strings.LastIndex(prefix, "/")+1], prefix, nil)
}

// walk adds to names those in folder, "" or ending in "/", and in its subfolders
// whose path begins with prefix or is the start of it.
func (s *store) walk(ctx context.Context, folder, prefix string, names []string) ([]string, error) {
	target := s.base.JoinPath("v1", s.mount, "metadata").String() + "/"
	if folder != "" {
		escaped, ok := escape(strings.TrimSuffix(folder, "/"))
		if !ok { // an empty or dot part would name another folder, as a name with one is refused
			return names, nil
		}
		target += escaped + "/"
	}
	status, body, err := s.call(ctx, "LIST", target, nil)
	switch {
	case err != nil:
		return nil, err
	case status == http.StatusNotFound:
		return names, nil
	case status != http.StatusOK:
		return nil, answered(status)
	}
	var r struct{ Data struct{ Keys []string } }
	if err := json.Unmarshal(body, &r); err != nil {
		return nil, kleidouchos.Errorf(kleidouchos.Unavailable, nil, "the store's list answer is not what a key-value store version 2 gives")
	}
	for _, k := range r.Data.Keys {
		full := folder + k
		switch {
		case !strings.HasSuffix(k, "/"):
			names = append(names, full)
		case strings.HasPrefix(full, prefix) || strings.HasPrefix(prefix, full):
			if names, err = s.walk(ctx, full, prefix, names); err != nil {
				return nil, err
			}
		}
	}
	return names, nil
}

// secretURL is name's URL under kind, "data" or "metadata". A name with an empty
// or dot part is not_found: it would climb out of the mount once the URL is cleaned.
func (s *store) secretURL(kind, name string) (string, error) {
	escaped, ok := escape(name)
	if !ok {
		return "", noSecret(name)
	}
	return s.base.JoinPath("v1", s.mount, kind).String() + "/" + escaped, nil
}

// escape percent-encodes each part of name, and reports whether every part is
// neither empty, "." nor "..".
func escape(name string) (string, bool) {
	segs := strings.Split(name, "/")
	ok := true
	for i, seg := range segs {
		ok = ok && seg != "" && seg != "." && seg != ".."
		segs[i] = url.PathEscape(seg)
	}
	return strings.Join(segs, "/"), ok
}

// call sends one request with the current token. When the store refuses the
// token, it signs in again once, shared with concurrent calls, and a second
// refusal is denied. Any other answer is the caller's to read.
func (s *store) call(ctx context.Context, method, target string, payload []byte) (int, []byte, error) {
	token, gen, err := s.current(ctx)
	if err != nil {
		return 0, nil, err
	}
	for refreshed := false; ; refreshed = true {
		status, body, err := s.do(ctx, method, target, token, payload)
		if err != nil || (status != http.StatusUnauthorized && status != http.StatusForbidden) {
			return status, body, err
		}
		if refreshed {
			return 0, nil, kleidouchos.Errorf(kleidouchos.Denied, nil, "the store refused the caller")
		}
		if token, gen, err = s.refresh(ctx, gen); err != nil {
			return 0, nil, err
		}
	}
}

func noSecret(name string) error {
	return kleidouchos.Errorf(kleidouchos.NotFound, nil, "no secret %q", name)
}

func answered(status int) error {
	return kleidouchos.Errorf(kleidouchos.Unavailable, nil, "the store answered with status %d", status)
}

func parse(body []byte) (*kleidouchos.Secret, error) {
	var r struct {
		Data struct{ Data json.RawMessage }
	}
	if err := json.Unmarshal(body, &r); err != nil {
		return nil, notKV2()
	}
	if len(r.Data.Data) == 0 || string(r.Data.Data) == "null" { // a deleted version
		return nil, kleidouchos.Errorf(kleidouchos.NotFound, nil, "the version read is deleted")
	}
	return kleidouchos.NewSecret(r.Data.Data), nil
}

func notKV2() error {
	return kleidouchos.Errorf(kleidouchos.Unavailable, nil, "the store's answer is not what a key-value store version 2 gives")
}

// do sends one request. A caller's cancellation or deadline comes back as the context's error.
func (s *store) do(ctx context.Context, method, target, token string, payload []byte) (int, []byte, error) {
	req, err := http.NewRequestWithContext(ctx, method, target, bytes.NewReader(payload))
	if err != nil {
		return 0, nil, kleidouchos.Errorf(kleidouchos.InvalidConfig, nil, "the request cannot be made")
	}
	if token != "" {
		req.Header.Set("X-Vault-Token", token)
	}
	resp, err := s.client.Do(req)
	if err == nil {
		defer resp.Body.Close()
		var body []byte
		if body, err = io.ReadAll(io.LimitReader(resp.Body, maxBody)); err == nil {
			return resp.StatusCode, body, nil
		}
	}
	if ctx.Err() != nil {
		return 0, nil, ctx.Err()
	}
	return 0, nil, kleidouchos.Errorf(kleidouchos.Unavailable, err, "the store could not be reached")
}

// lock takes signingIn, or gives up when ctx ends.
func (s *store) lock(ctx context.Context) error {
	select {
	case s.signingIn <- struct{}{}:
		return nil
	case <-ctx.Done():
		return ctx.Err()
	}
}

func (s *store) unlock() { <-s.signingIn }

func (s *store) current(ctx context.Context) (string, int, error) {
	if err := s.lock(ctx); err != nil {
		return "", 0, err
	}
	defer s.unlock()
	if s.token == "" {
		return s.signIn(ctx)
	}
	return s.token, s.gen, nil
}

// refresh signs in again unless another read already did since generation stale.
func (s *store) refresh(ctx context.Context, stale int) (string, int, error) {
	if err := s.lock(ctx); err != nil {
		return "", 0, err
	}
	defer s.unlock()
	if s.gen != stale && s.token != "" {
		return s.token, s.gen, nil
	}
	return s.signIn(ctx)
}

// signIn is called with signingIn held.
func (s *store) signIn(ctx context.Context) (string, int, error) {
	file, err := os.ReadFile(s.tokenFile)
	if err != nil {
		return "", 0, kleidouchos.Errorf(kleidouchos.InvalidConfig, err, "cannot read the tokenFile")
	}
	token := strings.TrimSpace(string(file))
	if s.method == "kubernetes" {
		payload, _ := json.Marshal(map[string]string{"role": s.role, "jwt": token})
		status, body, err := s.do(ctx, http.MethodPost, s.base.JoinPath("v1", "auth", s.loginPath, "login").String(), "", payload)
		if err != nil {
			return "", 0, err
		}
		switch status {
		case http.StatusOK:
		case http.StatusBadRequest, http.StatusUnauthorized, http.StatusForbidden:
			return "", 0, kleidouchos.Errorf(kleidouchos.Denied, nil, "the store refused the sign-in")
		default:
			return "", 0, kleidouchos.Errorf(kleidouchos.Unavailable, nil, "the store answered the sign-in with status %d", status)
		}
		var r struct {
			Auth struct {
				ClientToken string `json:"client_token"`
			}
		}
		if json.Unmarshal(body, &r) != nil || r.Auth.ClientToken == "" {
			return "", 0, kleidouchos.Errorf(kleidouchos.Unavailable, nil, "the store's sign-in answer holds no token")
		}
		token = r.Auth.ClientToken
	}
	if token == "" {
		return "", 0, kleidouchos.Errorf(kleidouchos.InvalidConfig, nil, "the tokenFile is empty")
	}
	s.token = token
	s.gen++
	return s.token, s.gen, nil
}

func init() {
	factory := func(_ context.Context, cfg kleidouchos.Config) (kleidouchos.Store, error) {
		return newStore(cfg)
	}
	kleidouchos.Register("vault", factory)
	kleidouchos.Register("openbao", factory)
}

// plainPath reports whether p, a mount, names one path in the URL as written:
// JoinPath cleans the path, so an empty or dot part, even percent-encoded, would
// name another one, and a "?" or "#" would end the path.
func plainPath(p string) bool {
	for seg := range strings.SplitSeq(p, "/") {
		if seg == "" || seg == "." || seg == ".." {
			return false
		}
	}
	return !strings.ContainsAny(p, "%?#")
}
