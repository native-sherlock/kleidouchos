package kleidouchos_test

import (
	"bytes"
	"context"
	"fmt"
	"io/fs"
	"maps"
	"os"
	"path/filepath"
	"testing"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
	"github.com/native-sherlock/kleidouchos/go/file"
	"github.com/native-sherlock/kleidouchos/go/internal/conformance"
	"github.com/native-sherlock/kleidouchos/go/memory"
)

const cases = "../conformance"

type memFixture struct {
	provider string
	values   map[string][]byte
}

func (f *memFixture) Config() kleidouchos.Config {
	return kleidouchos.Config{"provider": f.provider, "values": f.values}
}
func (*memFixture) Prepare(kleidouchos.Config) error { return nil }
func (f *memFixture) Set(n string, v []byte) error   { f.values[n] = v; return nil }
func (*memFixture) RevokeToken() error               { return conformance.ErrSkip }
func (*memFixture) Signins() int                     { return 0 }

func TestConformanceMemory(t *testing.T) { runMemory(t, "memory") }

// getOnly has only Get, whatever its Store has.
type getOnly struct{ kleidouchos.Store }

func TestConformanceMemoryReadOnly(t *testing.T) {
	kleidouchos.Register("memory-read-only", func(_ context.Context, cfg kleidouchos.Config) (kleidouchos.Store, error) {
		return getOnly{memory.New(cfg["values"].(map[string][]byte))}, nil
	})
	runMemory(t, "memory-read-only")
}

func runMemory(t *testing.T, provider string) {
	conformance.Run(t, cases, provider, func(t *testing.T, c *conformance.Case) (conformance.Fixture, error) {
		f := &memFixture{provider, map[string][]byte{}}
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
		if c.ReadOnly && os.Geteuid() == 0 {
			return nil, fmt.Errorf("%w: permissions do not stop root", conformance.ErrSkip)
		}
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
		t.Cleanup(func() { checkOutside(t, root, f.dir, c.Outside) })
		if c.ReadOnly {
			t.Cleanup(func() { chmodDirs(f.dir, 0o755) }) // before checkOutside and TempDir's removal
			if err := chmodDirs(f.dir, 0o555); err != nil {
				return nil, err
			}
		}
		return f, nil
	})
}

// checkOutside fails t unless the files under root but outside dir are exactly
// want, unchanged, so a call that reached outside dir fails the case.
func checkOutside(t *testing.T, root, dir string, want map[string]conformance.Value) {
	got := map[string]conformance.Value{}
	err := filepath.WalkDir(root, func(p string, d fs.DirEntry, err error) error {
		switch {
		case err != nil:
			return err
		case p == dir:
			return filepath.SkipDir
		case d.IsDir():
			return nil
		}
		rel, _ := filepath.Rel(root, p)
		got[filepath.ToSlash(rel)], err = os.ReadFile(p)
		return err
	})
	if err != nil || !maps.EqualFunc(got, want, func(a, b conformance.Value) bool { return bytes.Equal(a, b) }) {
		t.Errorf("the files outside dir changed (err %v)", err)
	}
}

// chmodDirs sets the mode of dir and of every folder in it.
func chmodDirs(dir string, mode os.FileMode) error {
	return filepath.WalkDir(dir, func(p string, d fs.DirEntry, err error) error {
		if err == nil && d.IsDir() {
			err = os.Chmod(p, mode)
		}
		return err
	})
}
