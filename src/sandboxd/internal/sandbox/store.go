package sandbox

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"log"
	"os"
	"path/filepath"
	"regexp"
	"strconv"
	"strings"
	"sync"
	"time"
)

var sessionIDPattern = regexp.MustCompile(`^[A-Za-z0-9_.-]{1,64}$`)

// ErrNotFound means no session with that id exists.
var ErrNotFound = errors.New("session not found")

// Session is the sidecar-side state for one sandbox container.
type Session struct {
	ID          string
	CallerID    string
	ContainerID string
	CreatedAt   time.Time
}

// Store owns the session table and the Docker calls that back it.
type Store struct {
	cfg    Config
	docker DockerClient
	now    func() time.Time

	// One lifecycle mutex serialises Ensure/startSession, Dispose/StopAndRemove, reaping,
	// folding/forking and pruning. Execute only takes it briefly for a session lookup.
	mu         sync.Mutex
	sessions   map[string]*Session
	callerUIDs map[string]int
	nextUID    int
	wipeWork   func(string) error // test seam; defaults to WipeSessionWork
}

func NewStore(cfg Config, docker DockerClient) *Store {
	return &Store{
		cfg:      cfg,
		docker:   docker,
		now:      time.Now,
		sessions: make(map[string]*Session),
	}
}

func (s *Store) HostStorageDir(callerID string) string {
	return filepath.Join(s.cfg.StorageBase, callerID)
}

func validSessionID(id string) bool { return sessionIDPattern.MatchString(id) }

// Ensure creates and starts the session's container once. The lifecycle mutex is held across
// preparation, size pruning, and Docker creation so concurrent ensures/disposes serialize.
func (s *Store) Ensure(ctx context.Context, sessionID, callerID, forkFromSessionID string) (*Session, error) {
	if !validSessionID(sessionID) {
		return nil, &FileError{Status: 400, Err: "invalid session id"}
	}
	if callerID == "" || strings.ContainsAny(callerID, "/\\") || callerID == "." || callerID == ".." {
		return nil, &FileError{Status: 400, Err: "invalid caller id"}
	}
	if forkFromSessionID != "" && !validSessionID(forkFromSessionID) {
		return nil, &FileError{Status: 400, Err: "invalid fork source session id"}
	}

	s.mu.Lock()
	defer s.mu.Unlock()

	if sess, ok := s.sessions[sessionID]; ok {
		if forkFromSessionID == "" {
			return sess, nil
		}
		// ForkSession applies mid-run, inside an already-started container: replace this
		// session's /work in place with a hardlink view of the source session's work.
		if _, active := s.sessions[forkFromSessionID]; active {
			return nil, &FileError{Status: 409, Err: "fork source session is active"}
		}
		uid, err := s.callerUIDLocked(callerID)
		if err != nil {
			return nil, err
		}
		if err := s.replaceWorkFromLocked(sessionID, forkFromSessionID, uid); err != nil {
			return nil, err
		}
		return sess, nil
	}

	if forkFromSessionID != "" {
		if _, active := s.sessions[forkFromSessionID]; active {
			return nil, &FileError{Status: 409, Err: "fork source session is active"}
		}
	}

	uid, err := s.callerUIDLocked(callerID)
	if err != nil {
		return nil, err
	}

	createdRoot, err := s.prepareSessionRootLocked(sessionID, uid, forkFromSessionID)
	if err != nil {
		return nil, err
	}

	// Before creating the container, enforce the session size boundary. Wipes may include this
	// target session; its work directory then contains only the constraint marker.
	s.pruneBySizeLocked()

	workDir := s.sessionWorkDirLocked(sessionID)
	session, err := s.startSession(ctx, sessionID, callerID, workDir, uid)
	if err != nil {
		if createdRoot {
			_ = os.RemoveAll(s.sessionRootLocked(sessionID))
		}
		return nil, err
	}

	s.sessions[sessionID] = session
	return session, nil
}

// EnsureForCaller is like Ensure but refuses to reuse a session that was started
// for a different caller (defence against session id confusion from the bot).
func (s *Store) EnsureForCaller(ctx context.Context, sessionID, callerID, forkFromSessionID string) (*Session, error) {
	sess, err := s.Ensure(ctx, sessionID, callerID, forkFromSessionID)
	if err != nil {
		return nil, err
	}
	if sess.CallerID != callerID {
		return nil, &FileError{Status: 409, Err: "session belongs to another caller"}
	}
	return sess, nil
}

// startSession performs the create/start/ready sequence and tears down the
// container on any failure after creation.
func (s *Store) startSession(
	ctx context.Context, sessionID, callerID, workDir string, uid int,
) (*Session, error) {
	callerDir := s.HostStorageDir(callerID)
	if err := ensureCallerStorage(callerDir); err != nil {
		return nil, fmt.Errorf("provision caller storage: %w", err)
	}

	// Per-session scratch directory for resolver files; never mounted into the
	// sandbox, and cleaned up with the session.
	sessionScratch := filepath.Join(s.cfg.StorageBase, ".sessions", sessionID)
	if err := os.MkdirAll(sessionScratch, 0o755); err != nil {
		return nil, fmt.Errorf("provision session scratch: %w", err)
	}

	if err := s.writeResolverFiles(sessionScratch); err != nil {
		_ = os.RemoveAll(sessionScratch)
		return nil, err
	}

	containerName := fmt.Sprintf("sandbox-%s-%s", sessionID, randomSuffix())
	containerID, err := s.docker.CreateContainer(ctx, ContainerSpec{
		Name:       containerName,
		SessionID:  sessionID,
		Config:     s.cfg,
		CallerDir:  callerDir,
		WorkDir:    workDir,
		User:       fmt.Sprintf("%d:%d", uid, uid),
		ResolvConf: filepath.Join(sessionScratch, "resolv.conf"),
		GaiConf:    filepath.Join(sessionScratch, "gai.conf"),
	})
	if err != nil {
		_ = os.RemoveAll(sessionScratch)
		return nil, err
	}

	cleanup := func() {
		_ = s.docker.StopAndRemove(context.Background(), containerID)
		_ = os.RemoveAll(sessionScratch)
	}

	if err := s.docker.StartContainer(ctx, containerID); err != nil {
		cleanup()
		return nil, err
	}

	if err := s.waitReady(ctx, containerID); err != nil {
		cleanup()
		return nil, err
	}

	return &Session{
		ID:          sessionID,
		CallerID:    callerID,
		ContainerID: containerID,
		CreatedAt:   s.now(),
	}, nil
}

func randomSuffix() string {
	var b [6]byte
	if _, err := rand.Read(b[:]); err == nil {
		return hex.EncodeToString(b[:])
	}
	return strconv.FormatInt(time.Now().UnixNano(), 36)
}

// The container runs `sleep infinity` as PID 1, so "running" is the readiness
// signal: Docker only reports Running once that process is up.
func (s *Store) waitReady(ctx context.Context, containerID string) error {
	deadline := time.NewTimer(s.cfg.StartTimeout)
	defer deadline.Stop()
	ticker := time.NewTicker(100 * time.Millisecond)
	defer ticker.Stop()

	for {
		info, err := s.docker.Inspect(ctx, containerID)
		if err == nil && info.Running {
			return nil
		}
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-deadline.C:
			return fmt.Errorf("sandbox container %s did not become ready within %s", containerID, s.cfg.StartTimeout)
		case <-ticker.C:
		}
	}
}

func (s *Store) writeResolverFiles(dir string) error {
	var lines []string
	seen := map[string]bool{}
	for _, server := range s.cfg.DNSServers {
		if !seen[server] {
			seen[server] = true
			lines = append(lines, "nameserver "+server)
		}
	}
	lines = append(lines, "options timeout:2 attempts:2 edns0 trust-ad")
	if err := os.WriteFile(filepath.Join(dir, "resolv.conf"), []byte(strings.Join(lines, "\n")+"\n"), 0o644); err != nil {
		return err
	}
	return os.WriteFile(filepath.Join(dir, "gai.conf"),
		[]byte("# Prefer IPv4: the sandbox has no IPv6 route.\nprecedence ::ffff:0:0/96  100\n"), 0o644)
}

// Session looks up an active session.
func (s *Store) Session(sessionID string) (*Session, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if sess, ok := s.sessions[sessionID]; ok {
		return sess, nil
	}
	return nil, ErrNotFound
}

// Dispose stops and removes a session's container and clears its scratch files. Persistent caller
// storage and session work directories are deliberately left alone.
func (s *Store) Dispose(ctx context.Context, sessionID string) error {
	if !validSessionID(sessionID) {
		return &FileError{Status: 400, Err: "invalid session id"}
	}

	s.mu.Lock()
	defer s.mu.Unlock()

	sess, ok := s.sessions[sessionID]
	delete(s.sessions, sessionID)

	var err error
	if ok {
		err = s.docker.StopAndRemove(ctx, sess.ContainerID)
	}
	// Scratch is per-session, not per-container: remove even if the session is
	// not in memory (e.g. after a sidecar restart).
	_ = os.RemoveAll(filepath.Join(s.cfg.StorageBase, ".sessions", sessionID))
	return err
}

// Execute runs a shell command in the session's container. cwd is confined like
// any other sandbox path (relative values resolve against /work). Cancellation
// kills the process group before returning.
func (s *Store) Execute(ctx context.Context, sessionID string, req ExecRequest) (ExecResult, error) {
	if strings.TrimSpace(req.Command) == "" {
		return ExecResult{}, &FileError{Status: 400, Err: "command is required"}
	}
	sess, err := s.Session(sessionID)
	if err != nil {
		return ExecResult{}, err
	}

	cwd := req.Cwd
	if cwd == "" {
		cwd = "/work"
	} else if !strings.HasPrefix(cwd, "/") {
		cwd = "/work/" + strings.TrimPrefix(cwd, "./")
	}
	if err := validateRawPath(cwd); err != nil {
		return ExecResult{}, &FileError{Status: 400, Err: "invalid cwd"}
	}
	resolvedCwd, err := s.docker.ResolvePath(ctx, sess.ContainerID, cwd, false)
	if err != nil {
		if fe, ok := err.(*FileError); ok && fe.Status == 404 {
			return ExecResult{ExitCode: -1, Stderr: "Working directory does not exist: " + cwd}, nil
		}
		return ExecResult{}, err
	}
	cwd = resolvedCwd
	exists, err := s.docker.DirExists(ctx, sess.ContainerID, cwd)
	if err != nil {
		return ExecResult{}, err
	}
	if !exists {
		return ExecResult{ExitCode: -1, Stderr: "Working directory does not exist: " + cwd}, nil
	}

	seconds := timeoutSeconds(req.Timeout)
	pgidFile := "/tmp/.dotto-exec-" + strconv.FormatInt(time.Now().UnixNano(), 36) + ".pgid"

	// Storage-quota watchdog: a command that grows /storage past the quota is
	// killed, while a command that reduces usage is allowed to finish.
	callerDir := s.HostStorageDir(sess.CallerID)
	quota := s.quotaBytes()
	initialUsage := walkUsage(callerDir)
	breached := make(chan struct{}, 1)
	stopWatch := make(chan struct{})
	watchDone := make(chan struct{})
	defer func() { close(stopWatch); <-watchDone }()
	go func() {
		defer close(watchDone)
		ticker := time.NewTicker(time.Second)
		defer ticker.Stop()
		for {
			select {
			case <-stopWatch:
				return
			case <-ticker.C:
				usage := walkUsage(callerDir)
				if usage > quota && usage > initialUsage {
					select {
					case breached <- struct{}{}:
					default:
					}
					killCtx, cancel := context.WithTimeout(context.Background(), killTimeout)
					_ = s.docker.KillProcessGroup(killCtx, sess.ContainerID, pgidFile)
					cancel()
					return
				}
			}
		}
	}()

	result, err := s.docker.Exec(ctx, ExecSpec{
		ContainerID: sess.ContainerID,
		WorkDir:     cwd,
		Command:     req.Command,
		Timeout:     seconds,
		PgidFile:    pgidFile,
	})
	if err != nil {
		return ExecResult{}, err
	}
	select {
	case <-breached:
		result.ExitCode = -1
		result.Stderr += "\nStorage quota exceeded; process killed."
	default:
	}
	return result, nil
}

func timeoutSeconds(tier string) int {
	switch tier {
	case "short":
		return 5
	case "long":
		return 300
	default:
		return 20
	}
}

func ensureCallerStorage(dir string) error {
	if err := os.MkdirAll(dir, 0o777); err != nil {
		return err
	}
	return os.Chmod(dir, 0o777)
}

// RunReaper periodically stops containers whose wall-clock lifetime exceeded
// the configured limit, including ones started before a sidecar restart.
func (s *Store) RunReaper(ctx context.Context) {
	ticker := time.NewTicker(30 * time.Second)
	defer ticker.Stop()
	s.sweep(ctx)
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			s.sweep(ctx)
		}
	}
}

func (s *Store) sweep(ctx context.Context) {
	s.mu.Lock()
	defer s.mu.Unlock()

	containers, err := s.docker.ListSandboxContainers(ctx)
	if err != nil {
		log.Printf("reaper: list failed: %v", err)
		return
	}
	now := s.now()
	for _, c := range containers {
		if now.Sub(c.Created) <= s.cfg.WallClockTimeout {
			continue
		}
		log.Printf("reaper: stopping orphan container %s (session: %s, age: %s)", c.ID, c.SessionID, now.Sub(c.Created))
		if err := s.docker.StopAndRemove(ctx, c.ID); err != nil {
			log.Printf("reaper: stop %s failed: %v", c.ID, err)
		}
		if c.SessionID != "" {
			_ = os.RemoveAll(filepath.Join(s.cfg.StorageBase, ".sessions", c.SessionID))
		}
		if sess, ok := s.sessions[c.SessionID]; ok && sess.ContainerID == c.ID {
			delete(s.sessions, c.SessionID)
		}
	}
}
