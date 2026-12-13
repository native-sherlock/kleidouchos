// Package file is the "file" provider: one file per secret under a directory.
package file

import (
	"context"
	"crypto/rand"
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
// call reads afresh, so a mounted Kubernetes Secret's updates are seen. Set
// writes that file, Delete removes it, and List, without fileFor, names every
// regular file under dir. Every call goes through an os.Root, so none reaches
// outside dir, through a symlink either.
func New(dir string, fileFor func(string) string) kleidouchos.Store {
	return &store{dir, fileFor}
}

// open returns dir as an os.Root, and the path of name's file in it. A path
// that leads outside dir, or that no file can have, is refused by name, before
// any file is touched.
func (s *store) open(name string) (*os.Root, string, error) {
	file := name
	if s.fileFor != nil {
		file = s.fileFor(name)
	}
	file = path.Clean(file)
	if name == "" || file == "." || file == ".." || strings.HasPrefix(file, "../") || path.IsAbs(file) || strings.ContainsRune(file, 0) {
		return nil, "", noSecret(name)
	}
	root, err := s.root()
	return root, file, err
}

func (s *store) root() (*os.Root, error) {
	root, err := os.OpenRoot(s.dir)
	if err != nil {
		return nil, kleidouchos.Errorf(kleidouchos.Unavailable, err, "cannot open the directory")
	}
	return root, nil
}

// Get reads the current value only: a file keeps one, so any other version is unsupported.
func (s *store) Get(_ context.Context, name string, opts *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	if opts != nil && opts.Version != kleidouchos.Current {
		return nil, kleidouchos.Errorf(kleidouchos.Unsupported, nil, "a file keeps one value, so no version %d", opts.Version)
	}
	root, file, err := s.open(name)
	if err != nil {
		return nil, err
	}
	defer root.Close()
	b, err := root.ReadFile(file)
	if err != nil {
		return nil, failed(err, "read", name)
	}
	return kleidouchos.NewSecret(b), nil
}

// Set writes value to a new file, ..kleidouchos-<random>, in the target's
// folder, making missing folders 0700, syncs it to disk, then renames it over
// the target, so a reader sees the old value or the new one, never part of one.
func (s *store) Set(_ context.Context, name string, value []byte) error {
	root, file, err := s.open(name)
	if err != nil {
		return err
	}
	defer root.Close()
	// Rename replaces a symlink rather than follow it, so one that leads outside
	// dir is refused here, as Get refuses it.
	if _, err := root.Stat(file); err != nil && !errors.Is(err, fs.ErrNotExist) {
		return failed(err, "write", name)
	}
	dir := path.Dir(file)
	if err := root.MkdirAll(dir, 0o700); err != nil {
		return failed(err, "write", name)
	}
	tmp := path.Join(dir, "..kleidouchos-"+rand.Text())
	f, err := root.OpenFile(tmp, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0o600)
	if err != nil {
		return failed(err, "write", name)
	}
	if _, err = f.Write(value); err == nil {
		err = f.Sync() // on disk before the rename, so a crash cannot lose a write reported done
	}
	if cerr := f.Close(); err == nil {
		err = cerr
	}
	if err == nil {
		err = root.Rename(tmp, file)
	}
	if err != nil {
		root.Remove(tmp)
		return failed(err, "write", name)
	}
	return nil
}

// Delete removes the file and leaves its folders.
func (s *store) Delete(_ context.Context, name string) error {
	root, file, err := s.open(name)
	if err != nil {
		return err
	}
	defer root.Close()
	// Remove takes a symlink itself, so one that leads outside dir, dangling or
	// not, is refused here, as Get refuses it.
	if _, err := root.Stat(file); err != nil && !errors.Is(err, fs.ErrNotExist) && !errors.Is(err, syscall.ENOTDIR) {
		return failed(err, "delete", name)
	}
	// Lstat, so a symlink to a folder, or a dangling one, is removed like any link.
	fi, err := root.Lstat(file)
	switch {
	case errors.Is(err, fs.ErrNotExist), errors.Is(err, syscall.ENOTDIR):
		return nil
	case err != nil:
		return failed(err, "delete", name)
	case fi.IsDir():
		return nil // not a secret, and Remove would take an empty folder
	}
	if err := root.Remove(file); err != nil && !errors.Is(err, fs.ErrNotExist) {
		return failed(err, "delete", name)
	}
	return nil
}

// List names every regular file under dir by its path relative to dir. A
// symlink to a regular file inside dir counts, under its own name; one to a
// folder is not followed. An entry whose name begins with .., and all under
// it, is left out: Kubernetes names its own entries so, and Set its unfinished
// files. With fileFor, a path cannot be turned back into a name, so List is
// unsupported.
func (s *store) List(context.Context, string) ([]string, error) {
	if s.fileFor != nil {
		return nil, kleidouchos.Errorf(kleidouchos.Unsupported, nil, "a store with fileFor cannot list")
	}
	root, err := s.root()
	if err != nil {
		return nil, err
	}
	defer root.Close()
	fsys := root.FS()
	var names []string
	err = fs.WalkDir(fsys, ".", func(p string, d fs.DirEntry, err error) error {
		switch {
		case err != nil:
			return err
		case strings.HasPrefix(d.Name(), ".."):
			if d.IsDir() {
				return fs.SkipDir
			}
		case d.Type().IsRegular():
			names = append(names, p)
		case d.Type()&fs.ModeSymlink != 0:
			if fi, err := fs.Stat(fsys, p); err == nil && fi.Mode().IsRegular() {
				names = append(names, p)
			}
		}
		return nil
	})
	if errors.Is(err, fs.ErrPermission) {
		return nil, kleidouchos.Errorf(kleidouchos.Denied, err, "no permission to list the directory")
	}
	if err != nil {
		return nil, kleidouchos.Errorf(kleidouchos.Unavailable, err, "cannot list the directory")
	}
	return names, nil
}

func noSecret(name string) error {
	return kleidouchos.Errorf(kleidouchos.NotFound, nil, "no secret %q", name)
}

// failed gives an os.Root error its kind.
func failed(err error, call, name string) error {
	switch {
	case errors.Is(err, fs.ErrNotExist), errors.Is(err, fs.ErrExist), errors.Is(err, syscall.EISDIR), errors.Is(err, syscall.ENOTDIR),
		strings.HasSuffix(err.Error(), "path escapes from parent"): // os.Root has no error value for it
		return noSecret(name)
	case errors.Is(err, fs.ErrPermission), errors.Is(err, syscall.EROFS):
		return kleidouchos.Errorf(kleidouchos.Denied, err, "no permission to %s %q", call, name)
	}
	return kleidouchos.Errorf(kleidouchos.Unavailable, err, "cannot %s %q", call, name)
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
