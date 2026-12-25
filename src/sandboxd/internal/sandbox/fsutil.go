package sandbox

import (
	"os"
	"path/filepath"
	"strings"
)

// walkDir calls fn for every regular file under root. Symlinks are not followed
// (the quota counts what the sandbox actually stored).
func walkDir(root string, fn func(path string, size int64)) error {
	return filepath.WalkDir(root, func(path string, d os.DirEntry, err error) error {
		if err != nil {
			return nil
		}
		if d.Type().IsRegular() {
			if info, err := d.Info(); err == nil {
				fn(path, info.Size())
			}
		}
		return nil
	})
}

// walkTree calls fn for root and each entry below it with a root-relative path. It uses
// filepath.WalkDir (Lstat semantics), so symlinks are never followed.
func walkTree(root string, fn func(rel string, d os.DirEntry, info os.FileInfo) error) error {
	return filepath.WalkDir(root, func(path string, d os.DirEntry, err error) error {
		if err != nil {
			return err
		}
		rel, err := filepath.Rel(root, path)
		if err != nil {
			return err
		}
		info, err := d.Info()
		if err != nil {
			return err
		}
		return fn(rel, d, info)
	})
}

// fileSizeOnDisk maps a sandbox path under /storage to the caller's host
// storage directory, refusing symlink escapes.
func fileSizeOnDisk(callerDir, sandboxPath string) (int64, error) {
	if !strings.HasPrefix(sandboxPath, "/storage/") {
		return 0, os.ErrNotExist
	}
	rel := strings.TrimPrefix(sandboxPath, "/storage/")
	root, err := os.OpenRoot(callerDir)
	if err != nil {
		return 0, err
	}
	defer root.Close()
	info, err := root.Stat(rel)
	if err != nil {
		return 0, err
	}
	if !info.Mode().IsRegular() {
		return 0, os.ErrNotExist
	}
	return info.Size(), nil
}
