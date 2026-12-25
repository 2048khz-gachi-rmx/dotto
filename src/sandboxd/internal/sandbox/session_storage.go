package sandbox

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"syscall"
	"time"
)

const (
	wipeMarkerName    = "FILES WIPED BY SANDBOX DAEMON DUE TO FILESIZE CONSTRAINTS"
	createdMarkerName = ".created"
	callersFileName   = ".callers.json"
	firstCallerUID    = 100000
	callersFileMode   = 0o600
)

func (s *Store) sessionRootLocked(sessionID string) string {
	return filepath.Join(s.cfg.SessionBase, sessionID)
}

func (s *Store) sessionWorkDirLocked(sessionID string) string {
	return filepath.Join(s.sessionRootLocked(sessionID), "work")
}

// callerUIDLocked returns the caller's stable unprivileged UID, assigning a sequential one on
// first use and persisting the root-only caller map. Caller with Store.mu held.
func (s *Store) callerUIDLocked(callerID string) (int, error) {
	if err := os.MkdirAll(s.cfg.SessionBase, 0o755); err != nil {
		return 0, fmt.Errorf("provision session base: %w", err)
	}

	if s.callerUIDs == nil {
		s.callerUIDs = make(map[string]int)
		s.nextUID = firstCallerUID
		path := filepath.Join(s.cfg.SessionBase, callersFileName)
		data, err := os.ReadFile(path)
		if err == nil {
			if err := json.Unmarshal(data, &s.callerUIDs); err != nil {
				return 0, fmt.Errorf("read %s: %w", path, err)
			}
			for _, uid := range s.callerUIDs {
				if uid >= s.nextUID {
					s.nextUID = uid + 1
				}
			}
		} else if !errors.Is(err, os.ErrNotExist) {
			return 0, fmt.Errorf("read %s: %w", path, err)
		}
	}

	if uid, ok := s.callerUIDs[callerID]; ok {
		return uid, nil
	}

	uid := s.nextUID
	s.nextUID++
	s.callerUIDs[callerID] = uid

	data, err := json.MarshalIndent(s.callerUIDs, "", "  ")
	if err != nil {
		return 0, err
	}
	path := filepath.Join(s.cfg.SessionBase, callersFileName)
	tmp := path + ".tmp"
	if err := os.WriteFile(tmp, data, callersFileMode); err != nil {
		delete(s.callerUIDs, callerID)
		s.nextUID = uid
		return 0, err
	}
	if err := os.Chmod(tmp, callersFileMode); err != nil {
		_ = os.Remove(tmp)
		delete(s.callerUIDs, callerID)
		s.nextUID = uid
		return 0, err
	}
	if err := os.Rename(tmp, path); err != nil {
		_ = os.Remove(tmp)
		delete(s.callerUIDs, callerID)
		s.nextUID = uid
		return 0, err
	}
	if err := os.Chmod(path, callersFileMode); err != nil {
		return 0, err
	}
	return uid, nil
}

// prepareSessionRootLocked creates or reuses the session root/work, preserving the creation
// marker on reuse, and hardlink-forks the source work when forkFrom is set.
func (s *Store) prepareSessionRootLocked(sessionID string, uid int, forkFrom string) (createdRoot bool, err error) {
	root := s.sessionRootLocked(sessionID)
	work := s.sessionWorkDirLocked(sessionID)

	if forkFrom != "" {
		if _, err := os.Lstat(work); err == nil {
			return false, &FileError{Status: 409, Err: "target session work already exists"}
		} else if !errors.Is(err, os.ErrNotExist) {
			return false, err
		}
		if _, err := os.Lstat(root); err == nil {
			if err := os.RemoveAll(root); err != nil {
				return false, fmt.Errorf("remove stale target root: %w", err)
			}
		} else if !errors.Is(err, os.ErrNotExist) {
			return false, err
		}
		if err := s.createSessionRootLocked(root, work, uid); err != nil {
			return false, err
		}
		createdRoot = true

		sourceWork := s.sessionWorkDirLocked(forkFrom)
		if _, err := os.Lstat(sourceWork); err == nil {
			if err := ForkWorkTree(sourceWork, work, uid); err != nil {
				_ = os.RemoveAll(root)
				return false, fmt.Errorf("fork work tree: %w", err)
			}
		} else if !errors.Is(err, os.ErrNotExist) {
			_ = os.RemoveAll(root)
			return false, err
		}
		return createdRoot, nil
	}

	info, err := os.Lstat(root)
	if errors.Is(err, os.ErrNotExist) {
		if err := s.createSessionRootLocked(root, work, uid); err != nil {
			return false, err
		}
		return true, nil
	}
	if err != nil {
		return false, err
	}
	if !info.IsDir() {
		return false, fmt.Errorf("session root %s is not a directory", root)
	}

	// Existing session (same-author continuation or a retry): keep the original creation marker,
	// ensuring work exists and is owned by the caller without touching its contents.
	if _, err := os.Lstat(filepath.Join(root, createdMarkerName)); errors.Is(err, os.ErrNotExist) {
		if err := writeCreationMarker(root, s.now()); err != nil {
			return false, err
		}
	}
	if _, err := os.Lstat(work); errors.Is(err, os.ErrNotExist) {
		if err := os.Mkdir(work, 0o755); err != nil {
			return false, err
		}
		if err := os.Chown(work, uid, uid); err != nil {
			return false, err
		}
	} else if err != nil {
		return false, err
	}
	return false, nil
}

func (s *Store) createSessionRootLocked(root, work string, uid int) error {
	if err := os.MkdirAll(root, 0o755); err != nil {
		return err
	}
	if err := writeCreationMarker(root, s.now()); err != nil {
		_ = os.RemoveAll(root)
		return err
	}
	if err := os.Mkdir(work, 0o755); err != nil {
		_ = os.RemoveAll(root)
		return err
	}
	if err := os.Chown(work, uid, uid); err != nil {
		_ = os.RemoveAll(root)
		return err
	}
	return nil
}

func writeCreationMarker(root string, now time.Time) error {
	path := filepath.Join(root, createdMarkerName)
	if err := os.WriteFile(path, []byte(now.UTC().Format(time.RFC3339Nano)), 0o444); err != nil {
		return err
	}
	return os.Chmod(path, 0o444)
}

// ForkWorkTree populates target with real directories owned by uid and hardlinks to the source's
// regular files. Symlinks, special files and the wipe marker are skipped; a missing source leaves
// target empty.
func ForkWorkTree(source, target string, uid int) error {
	started := time.Now()
	entries := 0
	err := walkTree(source, func(rel string, d os.DirEntry, info os.FileInfo) error {
		if rel == "." {
			return nil
		}
		entries++
		if rel == wipeMarkerName {
			return nil
		}
		if info.Mode()&os.ModeSymlink != 0 {
			return nil
		}
		dest := filepath.Join(target, rel)
		if info.IsDir() {
			mode := info.Mode().Perm() | 0o700
			if err := os.Mkdir(dest, mode); err != nil && !errors.Is(err, os.ErrExist) {
				return err
			}
			if err := os.Chmod(dest, mode); err != nil {
				return err
			}
			return os.Chown(dest, uid, uid)
		}
		if !info.Mode().IsRegular() {
			return nil
		}
		return os.Link(filepath.Join(source, rel), dest)
	})
	if err != nil {
		return err
	}
	log.Printf("fork: linked %d entries from %s to %s in %s", entries, source, target, time.Since(started))
	return nil
}

// replaceWorkFromLocked swaps an active session's /work in place for a hardlink view of the source
// session's work. A missing or wiped source leaves /work empty. Caller holds Store.mu.
func (s *Store) replaceWorkFromLocked(sessionID, forkFrom string, uid int) error {
	work := s.sessionWorkDirLocked(sessionID)
	if _, err := os.Lstat(work); errors.Is(err, os.ErrNotExist) {
		if err := os.Mkdir(work, 0o755); err != nil {
			return err
		}
		if err := os.Chown(work, uid, uid); err != nil {
			return err
		}
	} else if err != nil {
		return err
	}

	entries, err := os.ReadDir(work)
	if err != nil {
		return err
	}
	for _, entry := range entries {
		if err := os.RemoveAll(filepath.Join(work, entry.Name())); err != nil {
			return fmt.Errorf("clear work for fork: %w", err)
		}
	}

	sourceWork := s.sessionWorkDirLocked(forkFrom)
	if _, err := os.Lstat(sourceWork); err == nil {
		if err := ForkWorkTree(sourceWork, work, uid); err != nil {
			return fmt.Errorf("fork work tree: %w", err)
		}
	} else if !errors.Is(err, os.ErrNotExist) {
		return err
	}
	return nil
}

// WipeSessionWorkLocked removes every entry under a session's work directory and leaves only the
// zero-byte, read-only constraint marker owned by the daemon. Caller holds Store.mu.
func WipeSessionWork(work string) error {
	entries, err := os.ReadDir(work)
	if err != nil {
		return err
	}
	for _, entry := range entries {
		if err := os.RemoveAll(filepath.Join(work, entry.Name())); err != nil {
			return err
		}
	}
	marker := filepath.Join(work, wipeMarkerName)
	f, err := os.OpenFile(marker, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o444)
	if err != nil {
		return err
	}
	if err := f.Close(); err != nil {
		return err
	}
	return os.Chmod(marker, 0o444)
}

type inodeKey struct {
	dev uint64
	ino uint64
}

type sessionSize struct {
	key    string
	work   string
	inodes map[inodeKey]int64
	size   int64
}

// pruneBySizeLocked enforces the session size boundary before a container starts. It walks all
// session work trees once, deduplicates hardlinks by (dev, ino), counts st_blocks*512, and wipes
// the largest sessions until the unique total is at or below threshold*(1-percent/100).
func (s *Store) pruneBySizeLocked() {
	thresholdBytes := s.cfg.SessionThresholdMb * 1024 * 1024
	boundary := thresholdBytes * int64(100-s.cfg.SessionPerSessionPercent) / 100

	sessions, inodeSizes := scanSessionStorage(s.cfg.SessionBase)
	var total int64
	for _, size := range inodeSizes {
		total += size
	}
	if total <= boundary {
		return
	}

	sort.Slice(sessions, func(i, j int) bool {
		if sessions[i].size != sessions[j].size {
			return sessions[i].size > sessions[j].size
		}
		return sessions[i].key < sessions[j].key
	})

	refs := make(map[inodeKey]int)
	for _, session := range sessions {
		for inode := range session.inodes {
			refs[inode]++
		}
	}

	for _, session := range sessions {
		if total <= boundary {
			return
		}
		wipe := s.wipeWork
		if wipe == nil {
			wipe = WipeSessionWork
		}
		if err := wipe(session.work); err != nil {
			log.Printf("session prune: wipe %s failed, aborting size pruning: %v", session.key, err)
			return
		}
		log.Printf("session prune: wiped %s (%d bytes) to stay under size limit", session.key, session.size)
		for inode := range session.inodes {
			refs[inode]--
			if refs[inode] == 0 {
				total -= inodeSizes[inode]
				delete(refs, inode)
			}
		}
	}
}

func scanSessionStorage(base string) ([]sessionSize, map[inodeKey]int64) {
	entries, err := os.ReadDir(base)
	if err != nil {
		return nil, map[inodeKey]int64{}
	}

	inodeSizes := make(map[inodeKey]int64)
	var sessions []sessionSize
	for _, entry := range entries {
		if !entry.IsDir() || strings.HasPrefix(entry.Name(), ".") {
			continue
		}
		work := filepath.Join(base, entry.Name(), "work")
		if info, err := os.Lstat(work); err != nil || !info.IsDir() {
			continue
		}

		inodes := make(map[inodeKey]int64)
		_ = walkTree(work, func(rel string, d os.DirEntry, info os.FileInfo) error {
			if rel == wipeMarkerName || !info.Mode().IsRegular() {
				return nil
			}
			st, ok := info.Sys().(*syscall.Stat_t)
			if !ok {
				return nil
			}
			key := inodeKey{dev: uint64(st.Dev), ino: uint64(st.Ino)}
			blocks := st.Blocks * 512
			if blocks < 0 {
				blocks = 0
			}
			inodes[key] = blocks
			inodeSizes[key] = blocks
			return nil
		})

		var size int64
		for _, bytes := range inodes {
			size += bytes
		}
		sessions = append(sessions, sessionSize{
			key:    entry.Name(),
			work:   work,
			inodes: inodes,
			size:   size,
		})
	}
	return sessions, inodeSizes
}

// SweepStaleSessions deletes session directories older than SessionMaxAge by creation marker.
func (s *Store) SweepStaleSessions() {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.sweepStaleSessionsLocked()
}

func (s *Store) sweepStaleSessionsLocked() {
	entries, err := os.ReadDir(s.cfg.SessionBase)
	if err != nil {
		if !errors.Is(err, os.ErrNotExist) {
			log.Printf("session sweep: read %s: %v", s.cfg.SessionBase, err)
		}
		return
	}
	now := s.now()
	for _, entry := range entries {
		if !entry.IsDir() || strings.HasPrefix(entry.Name(), ".") {
			continue
		}
		root := filepath.Join(s.cfg.SessionBase, entry.Name())
		marker := filepath.Join(root, createdMarkerName)
		data, err := os.ReadFile(marker)
		if err != nil {
			log.Printf("session sweep: read creation marker for %s: %v", entry.Name(), err)
			continue
		}
		created, err := time.Parse(time.RFC3339Nano, strings.TrimSpace(string(data)))
		if err != nil {
			// Tolerate unix-nanosecond markers as well.
			if secs, parseErr := strconv.ParseInt(strings.TrimSpace(string(data)), 10, 64); parseErr == nil {
				created = time.Unix(secs, 0)
			} else {
				log.Printf("session sweep: invalid creation marker for %s: %v", entry.Name(), err)
				continue
			}
		}
		if now.Sub(created) <= s.cfg.SessionMaxAge {
			continue
		}
		if err := os.RemoveAll(root); err != nil {
			log.Printf("session sweep: delete %s failed: %v", entry.Name(), err)
			continue
		}
		log.Printf("session sweep: deleted stale session %s (created %s)", entry.Name(), created.Format(time.RFC3339))
	}
}

// RunSessionSweeper periodically prunes stale sessions until ctx is cancelled.
func (s *Store) RunSessionSweeper(ctx context.Context) {
	interval := s.cfg.SessionSweepInterval
	if interval <= 0 {
		interval = time.Hour
	}
	ticker := time.NewTicker(interval)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			s.SweepStaleSessions()
		}
	}
}

// CheckSessionCapacity logs a startup warning when the session storage base is missing, is not
// tmpfs, or has less free space than the configured threshold target.
func (s *Store) CheckSessionCapacity() {
	if err := os.MkdirAll(s.cfg.SessionBase, 0o755); err != nil {
		log.Printf("warning: could not create session storage base %s: %v", s.cfg.SessionBase, err)
		return
	}
	var st syscall.Statfs_t
	if err := syscall.Statfs(s.cfg.SessionBase, &st); err != nil {
		log.Printf("warning: could not stat session storage base %s: %v", s.cfg.SessionBase, err)
		return
	}
	const tmpfsMagic = 0x01021994
	if st.Type != tmpfsMagic {
		log.Printf("warning: session storage base %s is not on tmpfs", s.cfg.SessionBase)
	}
	freeBytes := int64(st.Bavail) * int64(st.Bsize)
	threshold := s.cfg.SessionThresholdMb * 1024 * 1024
	if freeBytes < threshold {
		log.Printf(
			"warning: session storage base %s has %d MiB free, below the %d MiB session threshold",
			s.cfg.SessionBase, freeBytes/(1024*1024), s.cfg.SessionThresholdMb)
	}
}
