package sandbox

import (
	"context"
	"io"
	"strings"
	"testing"
	"time"
)

type fakeDocker struct {
	created   []ContainerSpec
	started   []string
	stopped   []string
	running   map[string]bool
	execCalls int
}

func (f *fakeDocker) CreateContainer(_ context.Context, spec ContainerSpec) (string, error) {
	f.created = append(f.created, spec)
	return "cid-" + spec.SessionID, nil
}
func (f *fakeDocker) StartContainer(_ context.Context, id string) error {
	f.started = append(f.started, id)
	if f.running == nil {
		f.running = map[string]bool{}
	}
	f.running[id] = true
	return nil
}
func (f *fakeDocker) Inspect(_ context.Context, id string) (ContainerInfo, error) {
	return ContainerInfo{ID: id, Running: f.running[id]}, nil
}
func (f *fakeDocker) ListSandboxContainers(context.Context) ([]ContainerInfo, error) { return nil, nil }
func (f *fakeDocker) StopAndRemove(_ context.Context, id string) error {
	f.stopped = append(f.stopped, id)
	delete(f.running, id)
	return nil
}
func (f *fakeDocker) ImageExists(context.Context, string) (bool, error) { return true, nil }
func (f *fakeDocker) Exec(_ context.Context, spec ExecSpec) (ExecResult, error) {
	f.execCalls++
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

func testConfig(t *testing.T) Config {
	cfg := DefaultConfig()
	cfg.StorageBase = t.TempDir()
	cfg.StartTimeout = 2 * time.Second
	cfg.Network = "test"
	return cfg
}

func TestEnsureCreatesHardenedContainerAndReuses(t *testing.T) {
	cfg := testConfig(t)
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)

	sess, err := store.EnsureForCaller(context.Background(), "sess1", "42")
	if err != nil {
		t.Fatal(err)
	}
	if sess.ContainerID != "cid-sess1" {
		t.Fatalf("unexpected container id %q", sess.ContainerID)
	}
	if len(docker.created) != 1 {
		t.Fatalf("created %d containers", len(docker.created))
	}
	spec := docker.created[0]
	if spec.Config.MemoryMb != cfg.MemoryMb || spec.Config.WorkTmpfsMb != cfg.WorkTmpfsMb {
		t.Fatal("template config was not applied")
	}
	if spec.CallerDir != cfg.StorageBase+"/42" {
		t.Fatalf("caller dir = %q", spec.CallerDir)
	}
	if spec.Config.Network != "test" {
		t.Fatal("network missing from spec")
	}

	again, err := store.EnsureForCaller(context.Background(), "sess1", "42")
	if err != nil || again.ContainerID != sess.ContainerID {
		t.Fatalf("second ensure should reuse: %v", err)
	}
	if len(docker.created) != 1 {
		t.Fatal("second ensure created a container")
	}

	if _, err := store.EnsureForCaller(context.Background(), "sess1", "99"); err == nil {
		t.Fatal("expected conflict for another caller")
	}
}

func TestDisposeStopsContainerAndKeepsStorage(t *testing.T) {
	cfg := testConfig(t)
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)
	if _, err := store.EnsureForCaller(context.Background(), "s2", "7"); err != nil {
		t.Fatal(err)
	}
	if err := store.Dispose(context.Background(), "s2"); err != nil {
		t.Fatal(err)
	}
	if len(docker.stopped) != 1 || docker.stopped[0] != "cid-s2" {
		t.Fatalf("stopped = %v", docker.stopped)
	}
	if _, err := store.Session("s2"); err == nil {
		t.Fatal("session should be gone")
	}
}

func TestInvalidSessionIDsRejected(t *testing.T) {
	store := NewStore(testConfig(t), &fakeDocker{running: map[string]bool{}})
	for _, id := range []string{"", "../x", "a/b", strings.Repeat("a", 65), "a b"} {
		if _, err := store.EnsureForCaller(context.Background(), id, "1"); err == nil {
			t.Fatalf("accepted invalid session id %q", id)
		}
	}
}

func TestExecuteValidatesAndDelegates(t *testing.T) {
	cfg := testConfig(t)
	docker := &fakeDocker{running: map[string]bool{}}
	store := NewStore(cfg, docker)
	if _, err := store.EnsureForCaller(context.Background(), "s3", "1"); err != nil {
		t.Fatal(err)
	}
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
