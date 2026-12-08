// Package conformance runs the cases in the repository's conformance/ directory
// against a provider, as conformance/README.md describes.
package conformance

import (
	"encoding/base64"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"slices"
)

// Value is a seeded value: a JSON string, or {"base64": "..."} for bytes.
type Value []byte

func (v *Value) UnmarshalJSON(b []byte) error {
	var s string
	if json.Unmarshal(b, &s) == nil {
		*v = []byte(s)
		return nil
	}
	var o struct{ Base64 string }
	if err := json.Unmarshal(b, &o); err != nil {
		return err
	}
	d, err := base64.StdEncoding.DecodeString(o.Base64)
	*v = d
	return err
}

type Case struct {
	Name       string
	Providers  []string
	Covers     []string
	Config     map[string]any
	Seed       map[string]Value
	Outside    map[string]Value
	Symlinks   map[string]string
	FileFor    map[string]string
	Token      string
	Store      string
	Cached     *struct{ TtlMs int }
	ExpectOpen *struct{ Error string }
	Steps      []Step
}

type Step struct {
	Get         *string
	Fresh       bool
	Signal      string
	LimitMs     int `json:"limitMs"`
	Concurrent  int
	Set         map[string]Value
	Delete      *string
	RevokeToken bool `json:"revoke_token"`
	Expect      Expect
}

type Expect struct {
	Bytes       *string
	Base64      *string
	Fields      *map[string]string
	Error       string
	FieldsError string
	Stopped     bool
	ElapsedMs   *struct{ Min, Max int }
	Signins     *int
}

// Load reads every *.json file in dir, the cases that list provider.
func Load(dir, provider string) ([]Case, error) {
	files, err := filepath.Glob(filepath.Join(dir, "*.json"))
	if err != nil {
		return nil, err
	}
	var out []Case
	for _, f := range files {
		b, err := os.ReadFile(f)
		if err != nil {
			return nil, err
		}
		var doc struct{ Cases []Case }
		if err := json.Unmarshal(b, &doc); err != nil {
			return nil, fmt.Errorf("%s: %w", f, err)
		}
		for _, c := range doc.Cases {
			if slices.Contains(c.Providers, provider) {
				out = append(out, c)
			}
		}
	}
	return out, nil
}
