// Package file is the "file" provider: one file per secret under a directory.
package file

import (
	"context"
	"errors"
	"io/fs"
	"os"
	"path"
	"strings"
	"syscall"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

type store struct {
	dir     string
	fileFor func(string) string
}

// New reads <dir>/<fileFor(name)>, or <dir>/<name> when fileFor is nil. Every
// call reads afresh, so a mounted Kubernetes Secret's updates are seen.
func New(dir string, fileFor func(string) string) kleidouchos.Store {
	return &store{dir, fileFor}
}

func (s *store) Get(_ context.Context, name string, _ *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	notFound := kleidouchos.Errorf(kleidouchos.NotFound, nil, "no secret %q", name)
	file := name
	if s.fileFor != nil {
		file = s.fileFor(name)
	}
	// A path that leads outside dir, or that no file can have, is refused by name,
	// before any file is touched.
	file = path.Clean(file)
	if name == "" || file == "." || file == ".." || strings.HasPrefix(file, "../") || path.IsAbs(file) || strings.ContainsRune(file, 0) {
		return nil, notFound
	}
	// os.Root also refuses a symlink that leads outside dir.
	root, err := os.OpenRoot(s.dir)
	if err != nil {
		return nil, kleidouchos.Errorf(kleidouchos.Unavailable, err, "cannot open the directory")
	}
	defer root.Close()
	b, err := root.ReadFile(file)
	switch {
	case err == nil:
		return kleidouchos.NewSecret(b), nil
	case errors.Is(err, fs.ErrNotExist), errors.Is(err, syscall.EISDIR), errors.Is(err, syscall.ENOTDIR),
		strings.HasSuffix(err.Error(), "path escapes from parent"): // os.Root has no error value for it
		return nil, notFound
	case errors.Is(err, fs.ErrPermission):
		return nil, kleidouchos.Errorf(kleidouchos.Denied, err, "no permission to read %q", name)
	}
	return nil, kleidouchos.Errorf(kleidouchos.Unavailable, err, "cannot read %q", name)
}

// The setting "dir" is required; "fileFor", a func(string) string, is optional.
func init() {
	kleidouchos.Register("file", func(_ context.Context, cfg kleidouchos.Config) (kleidouchos.Store, error) {
		dir, err := cfg.String("dir")
		if err != nil {
			return nil, err
		}
		if dir == "" {
			return nil, kleidouchos.Errorf(kleidouchos.InvalidConfig, nil, `missing setting "dir"`)
		}
		var fileFor func(string) string
		if v, ok := cfg["fileFor"]; ok && v != nil {
			if fileFor, ok = v.(func(string) string); !ok {
				return nil, kleidouchos.Errorf(kleidouchos.InvalidConfig, nil, `setting "fileFor" must be a func(string) string`)
			}
		}
		return New(dir, fileFor), nil
	})
}
