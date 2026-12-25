package sandbox

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"testing"
	"time"
)

type fakeDocker struct {
	mu         sync.Mutex
	created    []ContainerSpec
	started    []string
	stopped    []string
	running    map[string]bool
	execCalls  int
	list       []ContainerInfo
	createHook func(context.Context, ContainerSpec) (string, error)
	stopHook   func(context.Context, string) error
}

func (f *fakeDocker) CreateContainer(ctx context.Context, spec ContainerSpec) (string, error) {
	f.mu.Lock()
	f.created = append(f.created, spec)
	hook := f.createHook
	f.mu.Unlock()
	if hook != nil {
		return hook(ctx, spec)
	}
	return "cid-" + spec.SessionID, nil
}
func (f *fakeDocker) StartContainer(_ context.Context, id string) error {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.started = append(f.started, id)
	if f.running == nil {
		f.running = map[string]bool{}
	}
	f.running[id] = true
	return nil
}
func (f *fakeDocker) Inspect(_ context.Context, id string) (ContainerInfo, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	return ContainerInfo{ID: id, Running: f.running[id]}, nil
}
func (f *fakeDocker) ListSandboxContainers(context.Context) ([]ContainerInfo, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	return append([]ContainerInfo(nil), f.list...), nil
}
func (f *fakeDocker) StopAndRemove(ctx context.Context, id string) error {
	f.mu.Lock()
	f.stopped = append(f.stopped, id)
	hook := f.stopHook
	if f.running == nil {
		f.running = map[string]bool{}
	}
	delete(f.running, id)
	f.mu.Unlock()
	if hook != nil {
		return hook(ctx, id)
	}
	return nil
}
func (f *fakeDocker) ImageExists(context.Context, string) (bool, error) { return true, nil }
func (f *fakeDocker) Exec(_ context.Context, spec ExecSpec) (ExecResult, error) {
	f.mu.Lock()
	f.execCalls++
	f.mu.Unlock()
	return ExecResult{ExitCode: 0, Stdout: "ok"}, nil
}
func (f *fakeDocker) KillProcessGroup(context.Context, string, string) error { return nil }
func (f *fakeDocker) GetFile(context.Context, string, string) (io.ReadCloser, int64, error) {
	return io.NopCloser(strings.NewReader("data")), 4, nil
}
func (f *fakeDocker) PutFile(context.Context, string, string, io.Reader, int64) error { return nil }
func (f *fakeDocker) ResolvePath(_ context.Context, _, raw string, forWrite bool) (string, error) {
	if !pathAllowed(raw) {
		return "", &FileError{Status: 400, Err: "invalid path"}
	}
	return raw, nil
}
func (f *fakeDocker) FileSize(context.Context, string, string) (int64, bool, error) {
	return 0, false, nil
}
func (f *fakeDocker) DirExists(context.Context, string, string) (bool, error) { return true, nil }

func (f *fakeDocker) createdSpecs() []ContainerSpec {
	f.mu.Lock()
	defer f.mu.Unlock()
	return append([]ContainerSpec(nil), f.created...)
}
func (f *fakeDocker) stoppedIDs() []string {
	f.mu.Lock()
	defer f.mu.Unlock()
	return append([]string(nil), f.stopped...)
}

func tempDir(t *testing.T) string {
	t.Helper()
	d := t.TempDir()
	if err := os.Chmod(d, 0o755); err != nil {
		t.Fatal(err)
	}
	// Make the test's temp parents traversable for unprivileged child processes.
	for parent := filepath.Dir(d); strings.HasPrefix(parent, os.TempDir()); parent = filepath.Dir(parent) {
		_ = os.Chmod(parent, 0o755)
		if parent == os.TempDir() {
			break
		}
	}
	return d
}

func testConfig(t *testing.T) Config {
	t.Helper()
	cfg := DefaultConfig()
	cfg.StorageBase = tempDir(t)
	cfg.SessionBase = tempDir(t)
	cfg.StartTimeout = 2 * time.Second
	cfg.Network = "test"
	return cfg
}

func ensure(t *testing.T, store *Store, id, caller, forkFrom string) *Session {
	t.Helper()
	sess, err := store.EnsureForCaller(context.Background(), id, caller, forkFrom)
	if err != nil {
		t.Fatalf("Ensure(%q, %q, %q): %v", id, caller, forkFrom, err)
	}
	return sess
}

func writeSized(t *testing.T, path string, size int) {
	t.Helper()
	if err := os.MkdirAll(filepath.Dir(path), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(path, bytes.Repeat([]byte{'x'}, size), 0o644); err != nil {
		t.Fatal(err)
	}
}

func readMarker(t *testing.T, root string) string {
	t.Helper()
	data, err := os.ReadFile(filepath.Join(root, createdMarkerName))
	if err != nil {
		t.Fatalf("read creation marker: %v", err)
	}
	return string(data)
}

func TestEnsureCreatesHardenedContainerAndReuses(t *testing.T) {
	cfg := testConfig(t)
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)

	sess := ensure(t, store, "sess1", "42", "")
	if sess.ContainerID != "cid-sess1" {
		t.Fatalf("unexpected container id %q", sess.ContainerID)
	}
	specs := docker.createdSpecs()
	if len(specs) != 1 {
		t.Fatalf("created %d containers", len(specs))
	}
	spec := specs[0]
	if spec.Config.MemoryMb != cfg.MemoryMb {
		t.Fatal("template config was not applied")
	}
	if spec.CallerDir != filepath.Join(cfg.StorageBase, "42") {
		t.Fatalf("caller dir = %q", spec.CallerDir)
	}
	if spec.WorkDir != filepath.Join(cfg.SessionBase, "sess1", "work") {
		t.Fatalf("work dir = %q", spec.WorkDir)
	}
	if spec.User != "100000:100000" {
		t.Fatalf("numeric caller user = %q", spec.User)
	}
	if !strings.HasPrefix(spec.Name, "sandbox-sess1-") || len(spec.Name) <= len("sandbox-sess1-") {
		t.Fatalf("container name missing random suffix: %q", spec.Name)
	}
	if spec.Config.Network != "test" {
		t.Fatal("network missing from spec")
	}

	if _, err := os.Stat(spec.WorkDir); err != nil {
		t.Fatalf("session work dir not created: %v", err)
	}
	marker := readMarker(t, filepath.Join(cfg.SessionBase, "sess1"))
	if _, err := time.Parse(time.RFC3339Nano, marker); err != nil {
		t.Fatalf("creation marker %q not a timestamp: %v", marker, err)
	}
	callersPath := filepath.Join(cfg.SessionBase, callersFileName)
	info, err := os.Stat(callersPath)
	if err != nil {
		t.Fatalf("caller map missing: %v", err)
	}
	if info.Mode().Perm() != 0o600 {
		t.Fatalf("caller map mode = %o, want 600", info.Mode().Perm())
	}

	again := ensure(t, store, "sess1", "42", "")
	if again.ContainerID != sess.ContainerID || len(docker.createdSpecs()) != 1 {
		t.Fatal("second ensure should reuse the session")
	}

	if _, err := store.EnsureForCaller(context.Background(), "sess1", "99", ""); err == nil {
		t.Fatal("expected conflict for another caller")
	}
	var fe *FileError
	if _, err := store.EnsureForCaller(context.Background(), "sess1", "99", ""); !errors.As(err, &fe) || fe.Status != 409 {
		t.Fatalf("expected 409 conflict, got %v", err)
	}
}

func TestSessionCreationMarkerStableAndCallerUIDsSequential(t *testing.T) {
	cfg := testConfig(t)
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)
	t0 := time.Date(2026, 12, 1, 12, 0, 0, 0, time.UTC)
	now := t0
	store.now = func() time.Time { return now }

	ensure(t, store, "s-one", "42", "")
	root := filepath.Join(cfg.SessionBase, "s-one")
	marker := readMarker(t, root)
	firstSpec := docker.createdSpecs()[0]
	if firstSpec.User != "100000:100000" {
		t.Fatalf("first caller uid = %q", firstSpec.User)
	}

	work := filepath.Join(root, "work")
	writeSized(t, filepath.Join(work, "keep.txt"), 10)
	if err := store.Dispose(context.Background(), "s-one"); err != nil {
		t.Fatal(err)
	}

	now = t0.Add(10 * time.Hour)
	ensure(t, store, "s-one", "42", "")
	if got := readMarker(t, root); got != marker {
		t.Fatalf("creation marker moved from %q to %q", marker, got)
	}
	if _, err := os.Stat(filepath.Join(work, "keep.txt")); err != nil {
		t.Fatalf("continuation lost work: %v", err)
	}

	ensure(t, store, "s-two", "43", "")
	specs := docker.createdSpecs()
	if specs[len(specs)-1].User != "100001:100001" {
		t.Fatalf("second caller uid = %q", specs[len(specs)-1].User)
	}
	data, err := os.ReadFile(filepath.Join(cfg.SessionBase, callersFileName))
	if err != nil {
		t.Fatal(err)
	}
	var callers map[string]int
	if err := json.Unmarshal(data, &callers); err != nil {
		t.Fatal(err)
	}
	if callers["42"] != 100000 || callers["43"] != 100001 {
		t.Fatalf("caller map = %v", callers)
	}
}

func TestDisposeAndReaperPreserveWorkAndCallerStorage(t *testing.T) {
	cfg := testConfig(t)
	cfg.WallClockTimeout = time.Hour
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)
	now := time.Date(2026, 12, 1, 12, 0, 0, 0, time.UTC)
	store.now = func() time.Time { return now }

	ensure(t, store, "s2", "7", "")
	workFile := filepath.Join(cfg.SessionBase, "s2", "work", "file.txt")
	writeSized(t, workFile, 10)
	storageFile := filepath.Join(cfg.StorageBase, "7", "storage.txt")
	writeSized(t, storageFile, 10)

	if err := store.Dispose(context.Background(), "s2"); err != nil {
		t.Fatal(err)
	}
	for _, path := range []string{workFile, storageFile} {
		if _, err := os.Stat(path); err != nil {
			t.Fatalf("dispose removed %s: %v", path, err)
		}
	}
	if _, err := os.Stat(filepath.Join(cfg.StorageBase, ".sessions", "s2")); !os.IsNotExist(err) {
		t.Fatalf("session scratch should be removed, err=%v", err)
	}

	ensure(t, store, "s3", "7", "")
	reaperWork := filepath.Join(cfg.SessionBase, "s3", "work", "still.txt")
	writeSized(t, reaperWork, 10)
	docker.mu.Lock()
	docker.stopped = nil
	docker.list = []ContainerInfo{{ID: "cid-s3", SessionID: "s3", Created: now.Add(-2 * time.Hour)}}
	docker.mu.Unlock()
	store.sweep(context.Background())

	if stopped := docker.stoppedIDs(); len(stopped) != 1 || stopped[0] != "cid-s3" {
		t.Fatalf("stopped = %v", stopped)
	}
	for _, path := range []string{reaperWork, storageFile} {
		if _, err := os.Stat(path); err != nil {
			t.Fatalf("reaper removed %s: %v", path, err)
		}
	}
	if _, err := os.Stat(filepath.Join(cfg.StorageBase, ".sessions", "s3")); !os.IsNotExist(err) {
		t.Fatalf("reaper scratch should be removed, err=%v", err)
	}
}

func TestInvalidSessionIDsRejected(t *testing.T) {
	store := NewStore(testConfig(t), &fakeDocker{running: map[string]bool{}})
	for _, id := range []string{"", "../x", "a/b", strings.Repeat("a", 65), "a b"} {
		if _, err := store.EnsureForCaller(context.Background(), id, "1", ""); err == nil {
			t.Fatalf("accepted invalid session id %q", id)
		}
	}
}

func TestExecuteValidatesAndDelegates(t *testing.T) {
	cfg := testConfig(t)
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)
	ensure(t, store, "s3", "1", "")
	res, err := store.Execute(context.Background(), "s3", ExecRequest{Command: "echo hi", Cwd: "/work", Timeout: "short"})
	if err != nil {
		t.Fatal(err)
	}
	if res.ExitCode != 0 || res.Stdout != "ok" {
		t.Fatalf("unexpected result %+v", res)
	}
	if _, err := store.Execute(context.Background(), "s3", ExecRequest{Command: "echo hi", Cwd: "/work/../etc"}); err == nil {
		t.Fatal("cwd traversal accepted")
	}
	if _, err := store.Execute(context.Background(), "missing", ExecRequest{Command: "true"}); err == nil {
		t.Fatal("missing session accepted")
	}
}

func callerUID(t *testing.T, workDir string) int {
	t.Helper()
	info, err := os.Stat(workDir)
	if err != nil {
		t.Fatal(err)
	}
	st, ok := info.Sys().(*syscall.Stat_t)
	if !ok {
		t.Fatal("no stat_t")
	}
	return int(st.Uid)
}

func runAs(uid int, script string) error {
	cmd := exec.Command("/bin/sh", "-c", script)
	cmd.SysProcAttr = &syscall.SysProcAttr{Credential: &syscall.Credential{
		Uid: uint32(uid),
		Gid: uint32(uid),
	}}
	return cmd.Run()
}

func TestForkHardlinkTreeIsolationAndOwnership(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 4096
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)

	aliceID, bobID := "1-abc123", "2-def456"
	ensure(t, store, aliceID, "1", "")
	aliceWork := filepath.Join(cfg.SessionBase, aliceID, "work")
	aliceUID := callerUID(t, aliceWork)
	aliceFile := filepath.Join(aliceWork, "edit.png")
	writeSized(t, aliceFile, 11)
	nested := filepath.Join(aliceWork, "downloads", "video.mp4")
	writeSized(t, nested, 23)
	outside := filepath.Join(cfg.StorageBase, "outside.txt")
	writeSized(t, outside, 5)
	if err := os.Symlink(outside, filepath.Join(aliceWork, "escape")); err != nil {
		t.Fatal(err)
	}
	if os.Geteuid() == 0 {
		if err := os.Chown(aliceFile, aliceUID, aliceUID); err != nil {
			t.Fatal(err)
		}
		if err := os.Chmod(aliceFile, 0o644); err != nil {
			t.Fatal(err)
		}
	}
	if err := store.Dispose(context.Background(), aliceID); err != nil {
		t.Fatal(err)
	}
	writeSized(t, filepath.Join(cfg.StorageBase, "1", "alice-storage.txt"), 3)

	ensure(t, store, bobID, "2", aliceID)
	bobWork := filepath.Join(cfg.SessionBase, bobID, "work")
	bobUID := callerUID(t, bobWork)
	if bobUID == aliceUID {
		t.Fatalf("bob and alice share uid %d", bobUID)
	}
	bobFile := filepath.Join(bobWork, "edit.png")
	ainfo, err := os.Stat(aliceFile)
	if err != nil {
		t.Fatal(err)
	}
	binfo, err := os.Stat(bobFile)
	if err != nil {
		t.Fatalf("forked file missing: %v", err)
	}
	if !os.SameFile(ainfo, binfo) {
		t.Fatal("forked file is not a hardlink to source")
	}
	if _, err := os.Lstat(filepath.Join(bobWork, "escape")); !os.IsNotExist(err) {
		t.Fatalf("symlink was copied: %v", err)
	}
	nestedInfo, err := os.Stat(filepath.Join(bobWork, "downloads"))
	if err != nil || !nestedInfo.IsDir() {
		t.Fatalf("nested dir not real directory: %v", err)
	}
	if got := callerUID(t, filepath.Join(bobWork, "downloads")); got != bobUID {
		t.Fatalf("nested dir uid = %d, want bob %d", got, bobUID)
	}
	if os.Geteuid() == 0 {
		finfo, _ := os.Stat(bobFile)
		st := finfo.Sys().(*syscall.Stat_t)
		if int(st.Uid) != aliceUID {
			t.Fatalf("linked file uid = %d, want alice %d", st.Uid, aliceUID)
		}
		if finfo.Mode().Perm() != 0o644 {
			t.Fatalf("linked file mode = %o", finfo.Mode().Perm())
		}
		if err := runAs(bobUID, "cat "+bobFile+" >/dev/null"); err != nil {
			t.Fatalf("bob could not read linked file: %v", err)
		}
		if err := runAs(bobUID, "printf x >> "+bobFile); err == nil {
			t.Fatal("bob wrote alice's linked file")
		}
		if err := runAs(bobUID, "chmod 0600 "+bobFile); err == nil {
			t.Fatal("bob chmod'ed alice's linked file")
		}
	}

	// Owner in-place write propagates to the other hardlink.
	if err := os.WriteFile(aliceFile, []byte("changed-by-alice"), 0o644); err != nil {
		t.Fatal(err)
	}
	if got, err := os.ReadFile(bobFile); err != nil || string(got) != "changed-by-alice" {
		t.Fatalf("bob link did not observe alice's write: %q %v", got, err)
	}

	// Local unlink/replace leaves Alice's link intact.
	if os.Geteuid() == 0 {
		if err := runAs(bobUID, "rm "+bobFile); err != nil {
			t.Fatalf("bob could not unlink own link: %v", err)
		}
	} else if err := os.Remove(bobFile); err != nil {
		t.Fatal(err)
	}
	writeSized(t, bobFile, 4)
	if got, err := os.ReadFile(aliceFile); err != nil || string(got) != "changed-by-alice" {
		t.Fatalf("bob's local override changed alice's file: %q %v", got, err)
	}

	// Destructive rm -rf in Bob's workspace leaves Alice's tree intact.
	if os.Geteuid() == 0 {
		if err := runAs(bobUID, "rm -rf "+bobWork+"/*"); err != nil {
			t.Fatalf("bob rm -rf failed: %v", err)
		}
	} else {
		entries, _ := os.ReadDir(bobWork)
		for _, e := range entries {
			_ = os.RemoveAll(filepath.Join(bobWork, e.Name()))
		}
	}
	for _, path := range []string{aliceFile, nested, outside} {
		if _, err := os.Stat(path); err != nil {
			t.Fatalf("bob's destructive rm removed %s: %v", path, err)
		}
	}
	// Bob's storage is Bob's caller storage, not Alice's.
	specs := docker.createdSpecs()
	last := specs[len(specs)-1]
	if last.CallerDir != filepath.Join(cfg.StorageBase, "2") {
		t.Fatalf("fork caller dir = %q", last.CallerDir)
	}
}

func TestForkMissingOrWipedSourceIsEmpty(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 4096
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)

	// Missing source directory.
	ensure(t, store, "1-missing", "1", "")
	if err := store.Dispose(context.Background(), "1-missing"); err != nil {
		t.Fatal(err)
	}
	if err := os.RemoveAll(filepath.Join(cfg.SessionBase, "1-missing")); err != nil {
		t.Fatal(err)
	}
	ensure(t, store, "2-frommissing", "2", "1-missing")
	entries, err := os.ReadDir(filepath.Join(cfg.SessionBase, "2-frommissing", "work"))
	if err != nil || len(entries) != 0 {
		t.Fatalf("missing source should fork empty: entries=%v err=%v", entries, err)
	}

	// Wiped source with only the marker.
	ensure(t, store, "1-wiped", "1", "")
	sourceWork := filepath.Join(cfg.SessionBase, "1-wiped", "work")
	writeSized(t, filepath.Join(sourceWork, "big.bin"), 100)
	if err := WipeSessionWork(sourceWork); err != nil {
		t.Fatal(err)
	}
	if err := store.Dispose(context.Background(), "1-wiped"); err != nil {
		t.Fatal(err)
	}
	ensure(t, store, "2-fromwiped", "2", "1-wiped")
	entries, err = os.ReadDir(filepath.Join(cfg.SessionBase, "2-fromwiped", "work"))
	if err != nil || len(entries) != 0 {
		t.Fatalf("wiped source should fork empty without marker: entries=%v err=%v", entries, err)
	}
}

func TestForkBusyConflictAndAbortedRetry(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 4096
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)

	ensure(t, store, "1-active", "1", "")
	workFile := filepath.Join(cfg.SessionBase, "1-active", "work", "a.txt")
	writeSized(t, workFile, 8)

	var fe *FileError
	if _, err := store.EnsureForCaller(context.Background(), "2-busy", "2", "1-active"); !errors.As(err, &fe) || fe.Status != 409 {
		t.Fatalf("expected 409 busy for active source, got %v", err)
	}
	if stopped := docker.stoppedIDs(); len(stopped) != 0 {
		t.Fatalf("busy fork disposed source: %v", stopped)
	}
	if _, err := store.Session("1-active"); err != nil {
		t.Fatalf("source session no longer active: %v", err)
	}

	if err := store.Dispose(context.Background(), "1-active"); err != nil {
		t.Fatal(err)
	}

	// Existing target work conflicts.
	ensure(t, store, "2-target", "2", "")
	if err := store.Dispose(context.Background(), "2-target"); err != nil {
		t.Fatal(err)
	}
	if _, err := store.EnsureForCaller(context.Background(), "2-target", "2", "1-active"); !errors.As(err, &fe) || fe.Status != 409 {
		t.Fatalf("expected conflict for existing target work, got %v", err)
	}

	// Aborted start removes the unstarted target root so retry forks cleanly.
	fail := true
	docker.mu.Lock()
	docker.createHook = func(_ context.Context, spec ContainerSpec) (string, error) {
		if fail && spec.SessionID == "2-retry" {
			return "", errors.New("docker create failed")
		}
		return "cid-" + spec.SessionID, nil
	}
	docker.mu.Unlock()
	if _, err := store.EnsureForCaller(context.Background(), "2-retry", "2", "1-active"); err == nil {
		t.Fatal("expected create failure")
	}
	if _, err := os.Stat(filepath.Join(cfg.SessionBase, "2-retry")); !os.IsNotExist(err) {
		t.Fatalf("aborted target root remained: %v", err)
	}
	fail = false
	ensure(t, store, "2-retry", "2", "1-active")
	entries, err := os.ReadDir(filepath.Join(cfg.SessionBase, "2-retry", "work"))
	if err != nil || len(entries) != 1 || entries[0].Name() != "a.txt" {
		t.Fatalf("retry did not fork cleanly: entries=%v err=%v", entries, err)
	}
}

func makeManualSession(t *testing.T, cfg Config, key string, files map[string]int) string {
	t.Helper()
	root := filepath.Join(cfg.SessionBase, key)
	work := filepath.Join(root, "work")
	if err := os.MkdirAll(work, 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(root, createdMarkerName),
		[]byte(time.Now().UTC().Format(time.RFC3339Nano)), 0o444); err != nil {
		t.Fatal(err)
	}
	for rel, size := range files {
		writeSized(t, filepath.Join(work, rel), size)
	}
	return work
}

func assertWiped(t *testing.T, work string) {
	t.Helper()
	entries, err := os.ReadDir(work)
	if err != nil {
		t.Fatalf("read wiped work: %v", err)
	}
	if len(entries) != 1 || entries[0].Name() != wipeMarkerName {
		t.Fatalf("wiped work entries = %v", entries)
	}
	info, err := entries[0].Info()
	if err != nil {
		t.Fatal(err)
	}
	if info.Size() != 0 || info.Mode().Perm() != 0o444 {
		t.Fatalf("marker size=%d mode=%o", info.Size(), info.Mode().Perm())
	}
}

func TestScanSessionStorageDedupesHardlinksAndUsesBlocks(t *testing.T) {
	cfg := testConfig(t)
	aWork := makeManualSession(t, cfg, "a-sess", nil)
	fileA := filepath.Join(aWork, "shared.bin")
	writeSized(t, fileA, 100*1024)
	if err := os.Chmod(fileA, 0o644); err != nil {
		t.Fatal(err)
	}
	info, err := os.Stat(fileA)
	if err != nil {
		t.Fatal(err)
	}
	blocks := info.Sys().(*syscall.Stat_t).Blocks * 512

	bWork := makeManualSession(t, cfg, "b-sess", nil)
	if err := os.MkdirAll(bWork, 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.Link(fileA, filepath.Join(bWork, "shared.bin")); err != nil {
		t.Fatal(err)
	}

	// A sparse file's logical size is huge, but only allocated blocks count.
	sparse := filepath.Join(aWork, "sparse.bin")
	f, err := os.OpenFile(sparse, os.O_CREATE|os.O_WRONLY, 0o644)
	if err != nil {
		t.Fatal(err)
	}
	if err := f.Truncate(100 << 20); err != nil {
		t.Fatal(err)
	}
	_ = f.Close()
	sparseInfo, err := os.Stat(sparse)
	if err != nil {
		t.Fatal(err)
	}
	sparseBlocks := sparseInfo.Sys().(*syscall.Stat_t).Blocks * 512

	sessions, inodeSizes := scanSessionStorage(cfg.SessionBase)
	if len(sessions) != 2 {
		t.Fatalf("sessions = %+v", sessions)
	}
	var total int64
	for _, size := range inodeSizes {
		total += size
	}
	if total != blocks+sparseBlocks {
		t.Fatalf("unique total = %d, want %d (blocks=%d sparse=%d)", total, blocks+sparseBlocks, blocks, sparseBlocks)
	}
	if blocks > 0 && total >= 2*blocks+sparseBlocks {
		t.Fatalf("hardlinked inode counted twice: total=%d", total)
	}
	if sparseBlocks >= 100<<20 {
		t.Fatalf("sparse file counted logical size: %d", sparseBlocks)
	}
}

func TestSizePruningBoundaryTieBreakAndRepeatedWipes(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 1
	cfg.SessionPerSessionPercent = 0 // boundary = 1 MiB
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)

	// Below the boundary: untouched.
	belowWork := makeManualSession(t, cfg, "below", map[string]int{"small.bin": 500 * 1024})
	ensure(t, store, "trigger1", "9", "")
	if _, err := os.Stat(filepath.Join(belowWork, "small.bin")); err != nil {
		t.Fatalf("below-boundary session was wiped: %v", err)
	}

	// Tie-break: lexicographically smallest key is wiped first when both are the same size.
	cfg2 := testConfig(t)
	cfg2.SessionThresholdMb = 1
	cfg2.SessionPerSessionPercent = 0
	store2 := NewStore(cfg2, &fakeDocker{running: map[string]bool{}})
	aWork := makeManualSession(t, cfg2, "a-sess", map[string]int{"f.bin": 600 * 1024})
	zWork := makeManualSession(t, cfg2, "z-sess", map[string]int{"f.bin": 600 * 1024})
	ensure(t, store2, "m-trigger", "9", "")
	assertWiped(t, aWork)
	if _, err := os.Stat(filepath.Join(zWork, "f.bin")); err != nil {
		t.Fatalf("tie-break wiped wrong session z-sess: %v", err)
	}

	// Repeated wipes: 3 * 600 KiB = 1800 KiB > 1 MiB; wiping two leaves 600 KiB <= boundary.
	cfg3 := testConfig(t)
	cfg3.SessionThresholdMb = 1
	cfg3.SessionPerSessionPercent = 0
	store3 := NewStore(cfg3, &fakeDocker{running: map[string]bool{}})
	w1 := makeManualSession(t, cfg3, "a-one", map[string]int{".hidden": 600 * 1024 / 2, "f.bin": 600 * 1024 / 2})
	w2 := makeManualSession(t, cfg3, "b-two", map[string]int{"f.bin": 600 * 1024})
	w3 := makeManualSession(t, cfg3, "c-three", map[string]int{"f.bin": 600 * 1024})
	ensure(t, store3, "d-trigger", "9", "")
	assertWiped(t, w1) // also proves hidden entries are removed
	assertWiped(t, w2)
	if _, err := os.Stat(filepath.Join(w3, "f.bin")); err != nil {
		t.Fatalf("smallest remaining should be kept: %v", err)
	}
}

func TestSizePressureWipesActiveSessionAndMarkerAllowsContinuation(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 1
	cfg.SessionPerSessionPercent = 0
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)

	ensure(t, store, "s-active", "1", "")
	activeWork := filepath.Join(cfg.SessionBase, "s-active", "work")
	writeSized(t, filepath.Join(activeWork, "big.bin"), 1200*1024)

	ensure(t, store, "s-trigger", "2", "")
	assertWiped(t, activeWork)
	if _, err := store.Session("s-active"); err != nil {
		t.Fatalf("active session should still exist: %v", err)
	}

	if err := store.Dispose(context.Background(), "s-active"); err != nil {
		t.Fatal(err)
	}
	ensure(t, store, "s-active", "1", "")
	assertWiped(t, activeWork)
}

func TestSizePruningDoesNotFollowSymlinksAndAbortsOnWipeFailure(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 1
	cfg.SessionPerSessionPercent = 0
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)

	outsideDir := tempDir(t)
	outsideFile := filepath.Join(outsideDir, "outside.bin")
	writeSized(t, outsideFile, 700*1024)

	linkWork := makeManualSession(t, cfg, "a-links", nil)
	if err := os.Symlink(outsideFile, filepath.Join(linkWork, "escape")); err != nil {
		t.Fatal(err)
	}
	sessions, _ := scanSessionStorage(cfg.SessionBase)
	for _, session := range sessions {
		if session.key == "a-links" && session.size != 0 {
			t.Fatalf("symlink was measured: %+v", session)
		}
	}

	bigWork := makeManualSession(t, cfg, "b-big", map[string]int{"big.bin": 1200 * 1024})
	ensure(t, store, "c-trigger", "2", "")
	assertWiped(t, bigWork)
	if _, err := os.Stat(outsideFile); err != nil {
		t.Fatalf("symlink target was touched: %v", err)
	}

	// Failed wipe aborts rather than looping or wedging the daemon.
	cfg2 := testConfig(t)
	cfg2.SessionThresholdMb = 1
	cfg2.SessionPerSessionPercent = 0
	store2 := NewStore(cfg2, &fakeDocker{running: map[string]bool{}})
	f1 := makeManualSession(t, cfg2, "a-one", map[string]int{"f.bin": 600 * 1024})
	_ = makeManualSession(t, cfg2, "b-two", map[string]int{"f.bin": 600 * 1024})
	var wipeCalls int32
	store2.wipeWork = func(string) error {
		atomic.AddInt32(&wipeCalls, 1)
		return errors.New("wipe failed")
	}
	ensure(t, store2, "c-trigger", "2", "")
	if wipeCalls != 1 {
		t.Fatalf("wipe calls = %d, want 1 (abort on failure)", wipeCalls)
	}
	if _, err := os.Stat(filepath.Join(f1, "f.bin")); err != nil {
		t.Fatalf("failed wipe removed file: %v", err)
	}
}

func TestPruneExactBoundaryAndConcurrentEnsuresWithPressureSerialize(t *testing.T) {
	// Exact boundary: total == threshold*(1-percent/100) is left untouched.
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 1
	cfg.SessionPerSessionPercent = 0 // boundary exactly 1 MiB
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)
	exactWork := makeManualSession(t, cfg, "exact", nil)
	if err := os.MkdirAll(exactWork, 0o755); err != nil {
		t.Fatal(err)
	}
	exactFile := filepath.Join(exactWork, "one.bin")
	writeSized(t, exactFile, 1024*1024)
	info, err := os.Stat(exactFile)
	if err != nil {
		t.Fatal(err)
	}
	exactBytes := info.Sys().(*syscall.Stat_t).Blocks * 512
	// Only meaningful if the filesystem allocates exactly the requested bytes at 1 MiB.
	if exactBytes == 1024*1024 {
		ensure(t, store, "trigger-exact", "9", "")
		if _, err := os.Stat(exactFile); err != nil {
			t.Fatalf("exact-boundary session wiped: %v", err)
		}
	}

	// Concurrent ensures under pressure serialize pruning and never double-wipe/corrupt.
	cfg2 := testConfig(t)
	cfg2.SessionThresholdMb = 1
	cfg2.SessionPerSessionPercent = 0
	docker2 := &fakeDocker{running: map[string]bool{}}
	var active, maxActive int32
	docker2.createHook = func(_ context.Context, spec ContainerSpec) (string, error) {
		a := atomic.AddInt32(&active, 1)
		for {
			m := atomic.LoadInt32(&maxActive)
			if a <= m || atomic.CompareAndSwapInt32(&maxActive, m, a) {
				break
			}
		}
		time.Sleep(25 * time.Millisecond)
		atomic.AddInt32(&active, -1)
		return "cid-" + spec.SessionID, nil
	}
	store2 := NewStore(cfg2, docker2)
	bigWork := makeManualSession(t, cfg2, "a-big", map[string]int{"big.bin": 1200 * 1024})
	var wg sync.WaitGroup
	errs := make(chan error, 2)
	for _, id := range []string{"b-one", "c-two"} {
		id := id
		wg.Add(1)
		go func() {
			defer wg.Done()
			_, err := store2.EnsureForCaller(context.Background(), id, "1", "a-big")
			// Both forks may succeed sequentially (the first pressure wipe empties the source) or one
			// may see the source still active; neither may crash or corrupt.
			if fe, ok := err.(*FileError); ok && fe.Status == 409 {
				err = nil
			}
			if err != nil {
				errs <- err
			}
		}()
	}
	wg.Wait()
	close(errs)
	for err := range errs {
		t.Fatalf("concurrent pressure ensure: %v", err)
	}
	assertWiped(t, bigWork)
	if m := atomic.LoadInt32(&maxActive); m != 1 {
		t.Fatalf("concurrent pressure ensure maxActive = %d, want 1", m)
	}
}

func TestSweepStaleSessionsStartupTimerSharedLinksAndUntouchedFiles(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 4096
	cfg.SessionMaxAge = 24 * time.Hour
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)
	t0 := time.Date(2026, 12, 1, 0, 0, 0, 0, time.UTC)
	now := t0
	store.now = func() time.Time { return now }

	ensure(t, store, "1-old", "1", "")
	oldWork := filepath.Join(cfg.SessionBase, "1-old", "work")
	oldFile := filepath.Join(oldWork, "edit.png")
	writeSized(t, oldFile, 16)
	_ = store.Dispose(context.Background(), "1-old")

	// Continued old session keeps its original creation marker and still expires.
	ensure(t, store, "1-continued", "1", "")
	continuedRoot := filepath.Join(cfg.SessionBase, "1-continued")
	now = t0.Add(23 * time.Hour)
	_ = store.Dispose(context.Background(), "1-continued")
	ensure(t, store, "1-continued", "1", "")
	if got := readMarker(t, continuedRoot); got != t0.Format(time.RFC3339Nano) {
		t.Fatalf("continued marker = %q", got)
	}
	_ = store.Dispose(context.Background(), "1-continued")

	// Recent session forked from old; shared hardlink must survive old's deletion.
	ensure(t, store, "1-recent", "1", "")
	_ = store.Dispose(context.Background(), "1-recent")
	ensure(t, store, "2-shared", "2", "1-old")
	sharedFile := filepath.Join(cfg.SessionBase, "2-shared", "work", "edit.png")
	if _, err := os.Stat(sharedFile); err != nil {
		t.Fatalf("fork shared missing: %v", err)
	}

	// A session with an invalid marker fails safely and does not stop the sweep.
	badRoot := filepath.Join(cfg.SessionBase, "bad-marker")
	writeSized(t, filepath.Join(badRoot, "work", "x"), 1)
	if err := os.WriteFile(filepath.Join(badRoot, createdMarkerName), []byte("not-a-time"), 0o444); err != nil {
		t.Fatal(err)
	}

	// Caller storage and caller map remain untouched.
	callerFile := filepath.Join(cfg.StorageBase, "1", "storage.bin")
	writeSized(t, callerFile, 7)
	callersBefore, err := os.ReadFile(filepath.Join(cfg.SessionBase, callersFileName))
	if err != nil {
		t.Fatal(err)
	}
	now = t0.Add(25 * time.Hour)
	store.SweepStaleSessions()

	for _, gone := range []string{"1-old", "1-continued"} {
		if _, err := os.Stat(filepath.Join(cfg.SessionBase, gone)); !os.IsNotExist(err) {
			t.Fatalf("stale session %s not deleted: %v", gone, err)
		}
	}
	if _, err := os.Stat(filepath.Join(cfg.SessionBase, "2-shared")); err != nil {
		t.Fatalf("recent shared session deleted: %v", err)
	}
	if _, err := os.Stat(sharedFile); err != nil {
		t.Fatalf("shared hardlink data lost: %v", err)
	}
	if _, err := os.Stat(filepath.Join(cfg.SessionBase, "1-recent")); err != nil {
		t.Fatalf("recent session deleted: %v", err)
	}
	if _, err := os.Stat(badRoot); err != nil {
		t.Fatalf("invalid-marker session should be left: %v", err)
	}
	if _, err := os.Stat(callerFile); err != nil {
		t.Fatalf("caller storage touched: %v", err)
	}
	callersAfter, err := os.ReadFile(filepath.Join(cfg.SessionBase, callersFileName))
	if err != nil || !bytes.Equal(callersBefore, callersAfter) {
		t.Fatalf("caller map changed: err=%v before=%s after=%s", err, callersBefore, callersAfter)
	}

	// Timer sweep deletes a session that crosses the age while running.
	cfgTimer := testConfig(t)
	cfgTimer.SessionMaxAge = time.Hour
	cfgTimer.SessionSweepInterval = 10 * time.Millisecond
	storeTimer := NewStore(cfgTimer, &fakeDocker{running: map[string]bool{}})
	timerNow := t0
	storeTimer.now = func() time.Time { return timerNow }
	ensure(t, storeTimer, "timer-old", "3", "")
	_ = storeTimer.Dispose(context.Background(), "timer-old")
	timerNow = t0.Add(2 * time.Hour)
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	go storeTimer.RunSessionSweeper(ctx)
	deadline := time.Now().Add(2 * time.Second)
	for {
		if _, err := os.Stat(filepath.Join(cfgTimer.SessionBase, "timer-old")); os.IsNotExist(err) {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("timer sweep did not delete stale session")
		}
		time.Sleep(10 * time.Millisecond)
	}
}

func TestEnsureDisposeSerializationUsesOneLifecycleMutex(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 4096
	docker := &fakeDocker{running: map[string]bool{}}
	var active, maxActive int32
	bump := func() {
		a := atomic.AddInt32(&active, 1)
		for {
			m := atomic.LoadInt32(&maxActive)
			if a <= m || atomic.CompareAndSwapInt32(&maxActive, m, a) {
				return
			}
		}
	}
	docker.createHook = func(_ context.Context, spec ContainerSpec) (string, error) {
		bump()
		time.Sleep(40 * time.Millisecond)
		atomic.AddInt32(&active, -1)
		return "cid-" + spec.SessionID, nil
	}
	docker.stopHook = func(context.Context, string) error {
		bump()
		time.Sleep(40 * time.Millisecond)
		atomic.AddInt32(&active, -1)
		return nil
	}
	store := NewStore(cfg, docker)

	var wg sync.WaitGroup
	for _, id := range []string{"c-one", "c-two", "c-three"} {
		id := id
		wg.Add(1)
		go func() {
			defer wg.Done()
			_, _ = store.EnsureForCaller(context.Background(), id, "1", "")
		}()
	}
	wg.Wait()
	if m := atomic.LoadInt32(&maxActive); m != 1 {
		t.Fatalf("max concurrent lifecycle ops = %d, want 1", m)
	}

	// Concurrent ensures for the same session create only one container.
	docker.mu.Lock()
	docker.created = nil
	docker.mu.Unlock()
	storeSame := NewStore(cfg, &fakeDocker{running: map[string]bool{}})
	for i := 0; i < 4; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			_, _ = storeSame.EnsureForCaller(context.Background(), "same", "1", "")
		}()
	}
	wg.Wait()
	if n := len(storeSame.docker.(*fakeDocker).createdSpecs()); n != 1 {
		t.Fatalf("concurrent same-session ensures created %d containers", n)
	}

	// Dispose during Ensure waits for the lifecycle mutex, then stops the created container.
	entered := make(chan struct{})
	release := make(chan struct{})
	docker2 := &fakeDocker{running: map[string]bool{}}
	docker2.createHook = func(_ context.Context, spec ContainerSpec) (string, error) {
		close(entered)
		<-release
		return "cid-" + spec.SessionID, nil
	}
	store2 := NewStore(cfg, docker2)
	ensureErr := make(chan error, 1)
	go func() {
		_, err := store2.EnsureForCaller(context.Background(), "serial", "1", "")
		ensureErr <- err
	}()
	<-entered
	disposeDone := make(chan error, 1)
	go func() { disposeDone <- store2.Dispose(context.Background(), "serial") }()
	time.Sleep(30 * time.Millisecond)
	if stopped := docker2.stoppedIDs(); len(stopped) != 0 {
		t.Fatalf("dispose ran while ensure held the lock: %v", stopped)
	}
	close(release)
	if err := <-ensureErr; err != nil {
		t.Fatal(err)
	}
	if err := <-disposeDone; err != nil {
		t.Fatal(err)
	}
	if stopped := docker2.stoppedIDs(); len(stopped) != 1 {
		t.Fatalf("dispose did not stop container after ensure: %v", stopped)
	}
}

func TestForkOnActiveSessionReplacesWorkInPlaceAndToleratesPrunedSource(t *testing.T) {
	cfg := testConfig(t)
	cfg.SessionThresholdMb = 4096
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)
	ctx := context.Background()

	run, err := store.EnsureForCaller(ctx, "1-running", "1", "")
	if err != nil {
		t.Fatal(err)
	}
	runWork := filepath.Join(cfg.SessionBase, "1-running", "work")
	writeSized(t, filepath.Join(runWork, "old.txt"), 7)

	source := "1-past"
	if _, err := store.EnsureForCaller(ctx, source, "1", ""); err != nil {
		t.Fatal(err)
	}
	sourceFile := filepath.Join(cfg.SessionBase, source, "work", "kept.txt")
	writeSized(t, sourceFile, 9)
	if err := store.Dispose(ctx, source); err != nil {
		t.Fatal(err)
	}

	same, err := store.EnsureForCaller(ctx, "1-running", "1", source)
	if err != nil {
		t.Fatal(err)
	}
	if same.ContainerID != run.ContainerID {
		t.Fatalf("fork on active session changed container: %s -> %s", run.ContainerID, same.ContainerID)
	}
	if _, err := os.Lstat(filepath.Join(runWork, "old.txt")); !os.IsNotExist(err) {
		t.Fatalf("stale work survived fork: %v", err)
	}
	keptInfo, err := os.Stat(filepath.Join(runWork, "kept.txt"))
	if err != nil {
		t.Fatal(err)
	}
	sourceInfo, err := os.Stat(sourceFile)
	if err != nil || !os.SameFile(sourceInfo, keptInfo) {
		t.Fatal("forked work was not hardlinked to source")
	}

	// A fork whose source work was GC'd leaves /work empty without failing the run.
	if err := os.RemoveAll(filepath.Join(cfg.SessionBase, source)); err != nil {
		t.Fatal(err)
	}
	if _, err := store.EnsureForCaller(ctx, "1-running", "1", source); err != nil {
		t.Fatalf("fork from pruned source failed: %v", err)
	}
	entries, err := os.ReadDir(runWork)
	if err != nil || len(entries) != 0 {
		t.Fatalf("pruned-source fork left entries: %v %v", entries, err)
	}
}
