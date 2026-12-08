package kleidouchos_test

import (
	"os"
	"path/filepath"
	"testing"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	"github.com/native-sherlock/kleidouchos/go/file"
	"github.com/native-sherlock/kleidouchos/go/internal/conformance"
	"github.com/native-sherlock/kleidouchos/go/memory"
)

const cases = "../conformance"

type memFixture struct{ values map[string][]byte }

func (f *memFixture) Config() kleidouchos.Config {
	return kleidouchos.Config{"provider": "memory", "values": f.values}
}
func (*memFixture) Prepare(kleidouchos.Config) error { return nil }
func (f *memFixture) Set(n string, v []byte) error   { f.values[n] = v; return nil }
func (*memFixture) RevokeToken() error               { return conformance.ErrSkip }
func (*memFixture) Signins() int                     { return 0 }

func TestConformanceMemory(t *testing.T) {
	_ = memory.New // the import registers the provider
	conformance.Run(t, cases, "memory", func(t *testing.T, c *conformance.Case) (conformance.Fixture, error) {
		f := &memFixture{map[string][]byte{}}
		for n, v := range c.Seed {
			f.values[n] = v
		}
		return f, nil
	})
}

type fileFixture struct {
	root, dir string
	fileFor   map[string]string
}

func (f *fileFixture) Config() kleidouchos.Config {
	cfg := kleidouchos.Config{"provider": "file", "dir": f.dir}
	if f.fileFor != nil {
		cfg["fileFor"] = func(n string) string {
			if m, ok := f.fileFor[n]; ok {
				return m
			}
			return n
		}
	}
	return cfg
}
func (*fileFixture) Prepare(kleidouchos.Config) error { return nil }
func (f *fileFixture) Set(n string, v []byte) error   { return write(filepath.Join(f.dir, n), v) }
func (*fileFixture) RevokeToken() error               { return conformance.ErrSkip }
func (*fileFixture) Signins() int                     { return 0 }

func write(p string, v []byte) error {
	if err := os.MkdirAll(filepath.Dir(p), 0o755); err != nil {
		return err
	}
	return os.WriteFile(p, v, 0o600)
}

func TestConformanceFile(t *testing.T) {
	_ = file.New
	conformance.Run(t, cases, "file", func(t *testing.T, c *conformance.Case) (conformance.Fixture, error) {
		root := t.TempDir()
		f := &fileFixture{root: root, dir: filepath.Join(root, "dir"), fileFor: c.FileFor}
		if err := os.MkdirAll(f.dir, 0o755); err != nil {
			return nil, err
		}
		for n, v := range c.Seed {
			if err := f.Set(n, v); err != nil {
				return nil, err
			}
		}
		for n, v := range c.Outside {
			if err := write(filepath.Join(root, n), v); err != nil {
				return nil, err
			}
		}
		for link, target := range c.Symlinks {
			if err := os.Symlink(target, filepath.Join(f.dir, link)); err != nil {
				return nil, err
			}
		}
		return f, nil
	})
}
