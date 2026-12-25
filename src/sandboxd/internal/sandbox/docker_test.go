package sandbox

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
)

func TestCreateContainerRequestHasBindWorkNumericUserAndNoWorkTmpfs(t *testing.T) {
	var captured map[string]any
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost || !strings.HasPrefix(r.URL.Path, "/containers/create") {
			t.Errorf("unexpected request %s %s", r.Method, r.URL.Path)
		}
		if err := json.NewDecoder(r.Body).Decode(&captured); err != nil {
			t.Errorf("decode create body: %v", err)
		}
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"Id":"cid123"}`))
	}))
	defer srv.Close()

	cfg := DefaultConfig()
	cfg.Network = "testnet"
	cfg.UseGVisor = false
	api := &API{baseURL: srv.URL, client: srv.Client()}
	id, err := api.CreateContainer(context.Background(), ContainerSpec{
		Name:       "sandbox-42-abc123-deadbeef",
		SessionID:  "42-abc123",
		Config:     cfg,
		CallerDir:  "/var/lib/dotto-sandbox/42",
		WorkDir:    "/dev/shm/dotto-sessions/42-abc123/work",
		User:       "100000:100000",
		ResolvConf: "/var/lib/dotto-sandbox/.sessions/42-abc123/resolv.conf",
		GaiConf:    "/var/lib/dotto-sandbox/.sessions/42-abc123/gai.conf",
	})
	if err != nil {
		t.Fatalf("CreateContainer: %v", err)
	}
	if id != "cid123" {
		t.Fatalf("id = %q", id)
	}

	if captured["User"] != "100000:100000" {
		t.Fatalf("User = %v", captured["User"])
	}
	hc, _ := captured["HostConfig"].(map[string]any)
	if hc == nil {
		t.Fatalf("HostConfig missing: %+v", captured)
	}
	tmpfs, _ := hc["Tmpfs"].(map[string]any)
	if _, ok := tmpfs["/work"]; ok {
		t.Fatalf("HostConfig.Tmpfs unexpectedly contains /work: %+v", tmpfs)
	}
	if _, ok := tmpfs["/tmp"]; !ok {
		t.Fatalf("HostConfig.Tmpfs missing /tmp: %+v", tmpfs)
	}
	bindsAny, _ := hc["Binds"].([]any)
	var binds []string
	for _, b := range bindsAny {
		binds = append(binds, b.(string))
	}
	joined := strings.Join(binds, "\n")
	for _, want := range []string{
		"/var/lib/dotto-sandbox/42:/storage",
		"/dev/shm/dotto-sessions/42-abc123/work:/work",
		"resolv.conf:/etc/resolv.conf:ro",
	} {
		if !strings.Contains(joined, want) {
			t.Fatalf("Binds missing %q: %v", want, binds)
		}
	}
	if hc["ReadonlyRootfs"] != true {
		t.Fatalf("ReadonlyRootfs = %v", hc["ReadonlyRootfs"])
	}
	if hc["NanoCpus"].(float64) != cfg.CPUCount*1e9 {
		t.Fatalf("NanoCpus = %v", hc["NanoCpus"])
	}
	labels, _ := captured["Labels"].(map[string]any)
	if labels["dotto-sandbox"] != "true" || labels["dotto-session-id"] != "42-abc123" {
		t.Fatalf("labels = %+v", labels)
	}
}

func TestCreateContainerDoesNotForceRemoveOnConflict(t *testing.T) {
	var deletes int32
	var posts int32
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodDelete {
			atomic.AddInt32(&deletes, 1)
		}
		if r.Method == http.MethodPost {
			atomic.AddInt32(&posts, 1)
		}
		w.WriteHeader(http.StatusConflict)
		_, _ = w.Write([]byte(`{"message":"container name already in use"}`))
	}))
	defer srv.Close()

	api := &API{baseURL: srv.URL, client: srv.Client()}
	_, err := api.CreateContainer(context.Background(), ContainerSpec{
		Name:      "sandbox-1-abc123-aaaaaa",
		SessionID: "1-abc123",
		Config:    DefaultConfig(),
		CallerDir: "/tmp/caller",
		WorkDir:   "/tmp/work",
		User:      "100000:100000",
	})
	if err == nil {
		t.Fatal("expected conflict error")
	}
	if atomic.LoadInt32(&deletes) != 0 {
		t.Fatalf("force-delete was called %d times on 409", deletes)
	}
	if atomic.LoadInt32(&posts) != 1 {
		t.Fatalf("POST was retried %d times", posts)
	}
}
