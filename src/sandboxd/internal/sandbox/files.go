package sandbox

import (
	"context"
	"fmt"
	"io"
	"strings"
)

// Minimum charge per file in the storage quota. See
// openspec/specs/sandbox-execution "Storage Quota".
const minFileChargeBytes = 256 * 1024

func chargedSize(size int64) int64 {
	if size < minFileChargeBytes {
		return minFileChargeBytes
	}
	return size
}

func walkUsage(root string) int64 {
	var total int64
	_ = walkDir(root, func(_ string, size int64) {
		total += chargedSize(size)
	})
	return total
}

func (s *Store) quotaBytes() int64 { return s.cfg.StorageQuotaMb * 1024 * 1024 }

// CheckPutQuota validates a PUT /file against the storage quota before any
// bytes are written. It returns status 507 when the write would exceed it.
func (s *Store) CheckPutQuota(callerDir, targetPath string, incomingLength int64) error {
	if !strings.HasPrefix(targetPath, "/storage/") {
		return nil
	}
	usage := walkUsage(callerDir)
	// A pre-existing target is replaced, so its current charge will be freed.
	if size, err := fileSizeOnDisk(callerDir, targetPath); err == nil {
		usage -= chargedSize(size)
	}
	if usage+chargedSize(incomingLength) > s.quotaBytes() {
		return &FileError{Status: 507, Err: "storage quota exceeded"}
	}
	return nil
}

// TransferFileOut streams a sandbox file to the caller. The container path is
// resolved and confined here.
func (s *Store) TransferFileOut(ctx context.Context, sessionID, sandboxPath string) (io.ReadCloser, int64, error) {
	sess, err := s.Session(sessionID)
	if err != nil {
		return nil, 0, err
	}
	resolved, err := s.docker.ResolvePath(ctx, sess.ContainerID, sandboxPath, false)
	if err != nil {
		return nil, 0, err
	}
	return s.docker.GetFile(ctx, sess.ContainerID, resolved)
}

// TransferFileIn streams a file into the container. Path resolution, dedupe
// naming and the storage quota all happen here, never trusting a caller path.
func (s *Store) TransferFileIn(
	ctx context.Context,
	sessionID, sandboxPath string,
	content io.Reader, length int64, dedupe bool,
) (string, error) {
	if length <= 0 {
		return "", &FileError{Status: 411, Err: "Content-Length is required"}
	}
	sess, err := s.Session(sessionID)
	if err != nil {
		return "", err
	}
	resolved, err := s.docker.ResolvePath(ctx, sess.ContainerID, sandboxPath, true)
	if err != nil {
		return "", err
	}

	if dedupe {
		resolved, err = s.uniquePath(ctx, sess.ContainerID, resolved)
		if err != nil {
			return "", err
		}
	}

	if err := s.CheckPutQuota(s.HostStorageDir(sess.CallerID), resolved, length); err != nil {
		return "", err
	}

	if err := s.docker.PutFile(ctx, sess.ContainerID, resolved, content, length); err != nil {
		return "", err
	}
	return resolved, nil
}

func (s *Store) uniquePath(ctx context.Context, containerID, full string) (string, error) {
	if _, exists, err := s.docker.FileSize(ctx, containerID, full); err != nil {
		return "", err
	} else if !exists {
		return full, nil
	}
	dot := strings.LastIndex(full, ".")
	slash := strings.LastIndex(full, "/")
	stem, ext := full, ""
	if dot > slash {
		stem, ext = full[:dot], full[dot:]
	}
	for i := 1; i < 10000; i++ {
		candidate := fmt.Sprintf("%s_%d%s", stem, i, ext)
		if _, exists, err := s.docker.FileSize(ctx, containerID, candidate); err != nil {
			return "", err
		} else if !exists {
			return candidate, nil
		}
	}
	return "", &FileError{Status: 500, Err: "could not find a unique file name"}
}
