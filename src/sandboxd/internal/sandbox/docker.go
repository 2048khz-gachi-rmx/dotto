package sandbox

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	dialTimeout    = 10 * time.Second
	inspectTimeout = 5 * time.Second
	killTimeout    = 5 * time.Second
)

// ExecSpec is one command execution request.
type ExecSpec struct {
	ContainerID string
	WorkDir     string
	Command     string
	Timeout     int
	PgidFile    string
}

// DockerClient is the minimal Docker Engine API surface sandboxd uses. The
// interface exists so the store can be tested without a daemon.
type DockerClient interface {
	CreateContainer(ctx context.Context, spec ContainerSpec) (string, error)
	StartContainer(ctx context.Context, id string) error
	Inspect(ctx context.Context, id string) (ContainerInfo, error)
	ListSandboxContainers(ctx context.Context) ([]ContainerInfo, error)
	StopAndRemove(ctx context.Context, id string) error
	ImageExists(ctx context.Context, image string) (bool, error)
	Exec(ctx context.Context, spec ExecSpec) (ExecResult, error)
	KillProcessGroup(ctx context.Context, containerID, pgidFile string) error
	DirExists(ctx context.Context, containerID, path string) (bool, error)
	GetFile(ctx context.Context, containerID, path string) (io.ReadCloser, int64, error)
	PutFile(ctx context.Context, containerID, path string, content io.Reader, length int64) error
	ResolvePath(ctx context.Context, containerID, raw string, forWrite bool) (string, error)
	FileSize(ctx context.Context, containerID, path string) (int64, bool, error)
}

// ContainerSpec is the fully-resolved container template for one session.
type ContainerSpec struct {
	Name       string
	SessionID  string
	Config     Config
	CallerDir  string
	ResolvConf string
	GaiConf    string
}

// ContainerInfo is the subset of inspect/list data the store needs.
type ContainerInfo struct {
	ID        string
	SessionID string
	Created   time.Time
	Running   bool
}

// API is a minimal Docker Engine API client speaking HTTP over a Unix socket
// or TCP. Only the endpoints sandboxd needs exist here.
type API struct {
	host    string
	unix    bool
	baseURL string
	client  *http.Client
}

func NewAPI(host string) (*API, error) {
	if host == "" {
		host = "unix:///var/run/docker.sock"
	}
	if strings.HasPrefix(host, "unix://") {
		path := strings.TrimPrefix(host, "unix://")
		transport := &http.Transport{
			DialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
				d := net.Dialer{Timeout: dialTimeout}
				return d.DialContext(ctx, "unix", path)
			},
		}
		return &API{
			host:    path,
			unix:    true,
			baseURL: "http://docker",
			client:  &http.Client{Transport: transport},
		}, nil
	}
	base := host
	if !strings.HasPrefix(base, "http://") && !strings.HasPrefix(base, "https://") {
		base = "http://" + strings.TrimPrefix(base, "tcp://")
	}
	return &API{baseURL: strings.TrimRight(base, "/"), client: &http.Client{}}, nil
}

func (a *API) do(ctx context.Context, method, path string, body io.Reader, contentType string) (*http.Response, error) {
	req, err := http.NewRequestWithContext(ctx, method, a.baseURL+path, body)
	if err != nil {
		return nil, err
	}
	if contentType != "" {
		req.Header.Set("Content-Type", contentType)
	}
	return a.client.Do(req)
}

func dockerError(resp *http.Response) error {
	body, _ := io.ReadAll(io.LimitReader(resp.Body, 4096))
	var payload struct {
		Message string `json:"message"`
	}
	_ = json.Unmarshal(body, &payload)
	msg := strings.TrimSpace(string(body))
	if payload.Message != "" {
		msg = payload.Message
	}
	return fmt.Errorf("docker %s: %s", resp.Status, msg)
}

type containerConfig struct {
	Image      string            `json:"Image"`
	User       string            `json:"User,omitempty"`
	Labels     map[string]string `json:"Labels,omitempty"`
	Cmd        []string          `json:"Cmd,omitempty"`
	WorkingDir string            `json:"WorkingDir,omitempty"`
}

type hostConfig struct {
	NanoCPUs       int64             `json:"NanoCpus"`
	Memory         int64             `json:"Memory"`
	MemorySwap     int64             `json:"MemorySwap"`
	PidsLimit      int64             `json:"PidsLimit"`
	ReadonlyRootfs bool              `json:"ReadonlyRootfs"`
	CapDrop        []string          `json:"CapDrop"`
	SecurityOpt    []string          `json:"SecurityOpt"`
	DNS            []string          `json:"Dns,omitempty"`
	AutoRemove     bool              `json:"AutoRemove"`
	Binds          []string          `json:"Binds,omitempty"`
	Tmpfs          map[string]string `json:"Tmpfs,omitempty"`
	NetworkMode    string            `json:"NetworkMode,omitempty"`
	Runtime        string            `json:"Runtime,omitempty"`
}

type createRequest struct {
	HostConfig *hostConfig `json:"HostConfig"`
	containerConfig
}

func (a *API) CreateContainer(ctx context.Context, spec ContainerSpec) (string, error) {
	cfg := spec.Config
	binds := []string{
		fmt.Sprintf("%s:/storage", spec.CallerDir),
		fmt.Sprintf("%s:/etc/resolv.conf:ro", spec.ResolvConf),
		fmt.Sprintf("%s:/etc/gai.conf:ro", spec.GaiConf),
	}

	hc := &hostConfig{
		NanoCPUs:       int64(cfg.CPUCount * 1_000_000_000),
		Memory:         cfg.MemoryMb * 1024 * 1024,
		MemorySwap:     cfg.MemoryMb * 1024 * 1024,
		PidsLimit:      cfg.PidsLimit,
		ReadonlyRootfs: true,
		CapDrop:        []string{"ALL"},
		SecurityOpt:    []string{"no-new-privileges:true"},
		AutoRemove:     true,
		Binds:          binds,
		Tmpfs: map[string]string{
			"/work": fmt.Sprintf("size=%dM,mode=1777,exec", cfg.WorkTmpfsMb),
			"/tmp":  "size=64M",
		},
		NetworkMode: "default",
		DNS:         cfg.DNSServers,
	}
	if cfg.UseGVisor && cfg.RuntimeName != "" {
		hc.Runtime = cfg.RuntimeName
	}
	if cfg.Network != "" {
		hc.NetworkMode = cfg.Network
	}

	body := createRequest{
		HostConfig: hc,
		containerConfig: containerConfig{
			Image:      cfg.Image,
			User:       "dotto",
			Labels:     map[string]string{"dotto-sandbox": "true", "dotto-session-id": spec.SessionID},
			Cmd:        []string{"sleep", "infinity"},
			WorkingDir: "/work",
		},
	}

	raw, err := json.Marshal(body)
	if err != nil {
		return "", err
	}
	query := url.Values{}
	query.Set("name", spec.Name)
	return a.createWithName(ctx, strings.NewReader(string(raw)), query, spec.Name, true)
}

func (a *API) createWithName(ctx context.Context, body io.Reader, query url.Values, name string, retry bool) (string, error) {
	raw, err := io.ReadAll(body)
	if err != nil {
		return "", err
	}
	resp, err := a.do(ctx, http.MethodPost, "/containers/create?"+query.Encode(), bytes.NewReader(raw), "application/json")
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()
	if resp.StatusCode == http.StatusConflict && retry {
		// A container from a crashed prior run holds the name; drop it and retry once.
		_ = a.removeByName(ctx, name)
		return a.createWithName(ctx, bytes.NewReader(raw), query, name, false)
	}
	if resp.StatusCode >= 300 {
		return "", dockerError(resp)
	}
	return decodeID(resp.Body)
}

func decodeID(r io.Reader) (string, error) {
	var out struct {
		ID string `json:"Id"`
	}
	if err := json.NewDecoder(r).Decode(&out); err != nil {
		return "", err
	}
	return out.ID, nil
}

func (a *API) removeByName(ctx context.Context, name string) error {
	resp, err := a.do(ctx, http.MethodDelete, "/containers/"+url.PathEscape(name)+"?force=true", nil, "")
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 && resp.StatusCode != http.StatusNotFound && resp.StatusCode != http.StatusConflict {
		return dockerError(resp)
	}
	return nil
}

func (a *API) StartContainer(ctx context.Context, id string) error {
	resp, err := a.do(ctx, http.MethodPost, "/containers/"+url.PathEscape(id)+"/start", nil, "")
	if err != nil {
		return err
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 && resp.StatusCode != http.StatusNotModified {
		return dockerError(resp)
	}
	return nil
}

func (a *API) Inspect(ctx context.Context, id string) (ContainerInfo, error) {
	resp, err := a.do(ctx, http.MethodGet, "/containers/"+url.PathEscape(id)+"/json", nil, "")
	if err != nil {
		return ContainerInfo{}, err
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 {
		return ContainerInfo{}, dockerError(resp)
	}
	var payload struct {
		ID      string `json:"Id"`
		Created string `json:"Created"`
		State   struct {
			Running bool `json:"Running"`
		} `json:"State"`
		Config struct {
			Labels map[string]string `json:"Labels"`
		} `json:"Config"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&payload); err != nil {
		return ContainerInfo{}, err
	}
	created, _ := time.Parse(time.RFC3339Nano, payload.Created)
	return ContainerInfo{
		ID:        payload.ID,
		SessionID: payload.Config.Labels["dotto-session-id"],
		Created:   created,
		Running:   payload.State.Running,
	}, nil
}

func (a *API) ListSandboxContainers(ctx context.Context) ([]ContainerInfo, error) {
	filters, _ := json.Marshal(map[string]map[string]bool{"label": {"dotto-sandbox=true": true}})
	query := url.Values{}
	query.Set("filters", string(filters))
	resp, err := a.do(ctx, http.MethodGet, "/containers/json?"+query.Encode(), nil, "")
	if err != nil {
		return nil, err
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 {
		return nil, dockerError(resp)
	}
	var payload []struct {
		ID      string            `json:"Id"`
		Created int64             `json:"Created"`
		Labels  map[string]string `json:"Labels"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&payload); err != nil {
		return nil, err
	}
	out := make([]ContainerInfo, 0, len(payload))
	for _, item := range payload {
		out = append(out, ContainerInfo{
			ID:        item.ID,
			SessionID: item.Labels["dotto-session-id"],
			Created:   time.Unix(item.Created, 0),
			Running:   true,
		})
	}
	return out, nil
}

func (a *API) StopAndRemove(ctx context.Context, id string) error {
	resp, err := a.do(ctx, http.MethodPost, "/containers/"+url.PathEscape(id)+"/stop?t=5", nil, "")
	if err != nil {
		return err
	}
	body, _ := io.ReadAll(io.LimitReader(resp.Body, 2048))
	resp.Body.Close()
	if resp.StatusCode >= 300 && resp.StatusCode != http.StatusNotModified && resp.StatusCode != http.StatusNotFound && resp.StatusCode != http.StatusConflict {
		return fmt.Errorf("docker stop %s (%d): %s", resp.Status, resp.StatusCode, strings.TrimSpace(string(body)))
	}
	del, err := a.do(ctx, http.MethodDelete, "/containers/"+url.PathEscape(id)+"?force=true", nil, "")
	if err != nil {
		return err
	}
	defer del.Body.Close()
	// 409: a concurrent removal (e.g. AutoRemove on stop) is already in progress.
	if del.StatusCode >= 300 && del.StatusCode != http.StatusNotFound && del.StatusCode != http.StatusConflict {
		return dockerError(del)
	}
	return nil
}

func (a *API) ImageExists(ctx context.Context, image string) (bool, error) {
	resp, err := a.do(ctx, http.MethodGet, "/images/"+url.PathEscape(image)+"/json", nil, "")
	if err != nil {
		return false, err
	}
	defer resp.Body.Close()
	if resp.StatusCode == http.StatusNotFound {
		return false, nil
	}
	if resp.StatusCode >= 300 {
		return false, dockerError(resp)
	}
	return true, nil
}

// --- Exec plumbing ---------------------------------------------------------

type streamFrame struct {
	stream byte
	data   []byte
	err    error
}

// readDemux decodes Docker's multiplexed stdout/stderr frames:
// [stream][0][0][0][size big-endian 4 bytes] followed by payload.
func readDemux(r *bufio.Reader, out chan<- streamFrame, done <-chan struct{}) {
	defer close(out)
	send := func(f streamFrame) bool {
		select {
		case out <- f:
			return true
		case <-done:
			return false
		}
	}
	for {
		header := make([]byte, 8)
		if _, err := io.ReadFull(r, header); err != nil {
			if err != io.EOF {
				send(streamFrame{err: err})
			}
			return
		}
		size := int(header[4])<<24 | int(header[5])<<16 | int(header[6])<<8 | int(header[7])
		if size < 0 || size > 16*1024*1024 {
			send(streamFrame{err: fmt.Errorf("invalid docker stream frame size %d", size)})
			return
		}
		buf := make([]byte, size)
		if _, err := io.ReadFull(r, buf); err != nil {
			send(streamFrame{err: err})
			return
		}
		if !send(streamFrame{stream: header[0], data: buf}) {
			return
		}
	}
}

func (a *API) execCreate(ctx context.Context, containerID string, cmd []string, workDir string, attachStdin bool) (string, error) {
	payload, _ := json.Marshal(map[string]any{
		"AttachStdin":  attachStdin,
		"AttachStdout": true,
		"AttachStderr": true,
		"Tty":          false,
		"Cmd":          cmd,
		"WorkingDir":   workDir,
	})
	resp, err := a.do(ctx, http.MethodPost, "/containers/"+url.PathEscape(containerID)+"/exec",
		bytes.NewReader(payload), "application/json")
	if err != nil {
		return "", err
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 {
		return "", dockerError(resp)
	}
	return decodeID(resp.Body)
}

func (a *API) execInspect(ctx context.Context, execID string) (bool, int, error) {
	ctx, cancel := context.WithTimeout(ctx, inspectTimeout)
	defer cancel()
	resp, err := a.do(ctx, http.MethodGet, "/exec/"+url.PathEscape(execID)+"/json", nil, "")
	if err != nil {
		return false, 0, err
	}
	defer resp.Body.Close()
	if resp.StatusCode >= 300 {
		return false, 0, dockerError(resp)
	}
	var info struct {
		Running  bool `json:"Running"`
		ExitCode int  `json:"ExitCode"`
	}
	if err := json.NewDecoder(resp.Body).Decode(&info); err != nil {
		return false, 0, err
	}
	return info.Running, info.ExitCode, nil
}

func (a *API) dial(ctx context.Context) (net.Conn, error) {
	d := net.Dialer{Timeout: dialTimeout}
	if a.unix {
		return d.DialContext(ctx, "unix", a.host)
	}
	addr := strings.TrimPrefix(strings.TrimPrefix(a.baseURL, "http://"), "https://")
	return d.DialContext(ctx, "tcp", addr)
}

// execStream is an open exec whose multiplexed output is being demuxed.
type execStream struct {
	id     string
	conn   net.Conn
	frames chan streamFrame
	done   chan struct{}
	once   sync.Once
}

func (e *execStream) Close() {
	e.once.Do(func() {
		close(e.done)
		_ = e.conn.Close()
	})
}

// openExec creates and starts an exec, optionally streaming `length` bytes of
// stdin, and returns a stream of demultiplexed output frames.
func (a *API) openExec(
	ctx context.Context, containerID string, cmd []string, workDir string,
	stdin io.Reader, length int64,
) (*execStream, error) {
	execID, err := a.execCreate(ctx, containerID, cmd, workDir, stdin != nil)
	if err != nil {
		return nil, err
	}

	conn, err := a.dial(ctx)
	if err != nil {
		return nil, err
	}
	// Unblock reads/writes if the caller's context ends (HTTP client gone).
	stopCancel := context.AfterFunc(ctx, func() { _ = conn.Close() })

	body := []byte(`{"Detach":false,"Tty":false}`)
	_, writeErr := fmt.Fprintf(conn,
		"POST /exec/%s/start HTTP/1.1\r\nHost: docker\r\nContent-Type: application/json\r\nContent-Length: %d\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n%s",
		url.PathEscape(execID), len(body), body)
	var reader *bufio.Reader
	if writeErr == nil {
		reader = bufio.NewReader(conn)
		var resp *http.Response
		resp, writeErr = http.ReadResponse(reader, &http.Request{Method: http.MethodPost})
		if writeErr == nil && resp.StatusCode >= 300 {
			msg, _ := io.ReadAll(io.LimitReader(resp.Body, 2048))
			writeErr = fmt.Errorf("docker exec start: %s: %s", resp.Status, strings.TrimSpace(string(msg)))
		}
	}
	if writeErr != nil {
		stopCancel()
		_ = conn.Close()
		return nil, writeErr
	}

	if stdin != nil {
		// Half-close stdin after exactly the declared bytes so the helper sees
		// EOF; the raw Docker hijack has no framing for EOF otherwise.
		if _, err := io.CopyN(conn, stdin, length); err != nil {
			stopCancel()
			_ = conn.Close()
			return nil, err
		}
		if cw, ok := conn.(interface{ CloseWrite() error }); ok {
			_ = cw.CloseWrite()
		}
	}

	stream := &execStream{
		id:     execID,
		conn:   conn,
		frames: make(chan streamFrame, 16),
		done:   make(chan struct{}),
	}
	go readDemux(reader, stream.frames, stream.done)
	return stream, nil
}

// wait polls exec inspect until the exec is no longer running, then returns
// its exit code.
func (a *API) wait(ctx context.Context, execID string, timeout time.Duration) (int, error) {
	deadline := time.Now().Add(timeout)
	for {
		running, code, err := a.execInspect(ctx, execID)
		if err != nil {
			return -1, err
		}
		if !running {
			return code, nil
		}
		if time.Now().After(deadline) {
			return -1, context.DeadlineExceeded
		}
		select {
		case <-ctx.Done():
			return -1, ctx.Err()
		case <-time.After(50 * time.Millisecond):
		}
	}
}

// captureExec runs a short command and returns its exit code and stdout.
func (a *API) captureExec(ctx context.Context, containerID string, cmd []string, workDir string) (int, string, error) {
	stream, err := a.openExec(ctx, containerID, cmd, workDir, nil, 0)
	if err != nil {
		return -1, "", err
	}
	defer stream.Close()

	var stdout tailBuffer
	stdout.init(4096)
	for frame := range stream.frames {
		if frame.err != nil {
			return -1, "", frame.err
		}
		if frame.stream == 1 {
			stdout.write(frame.data)
		}
	}
	code, err := a.wait(context.Background(), stream.id, inspectTimeout)
	if err != nil {
		return -1, "", err
	}
	return code, strings.TrimSpace(stdout.rawText()), nil
}

// Exec runs dotto-exec inside the container, demultiplexes the stream and
// returns the exit code. The timeout is enforced from the sidecar: on expiry
// or ctx cancellation the recorded process group is killed (SIGTERM, then
// SIGKILL after a short grace period).
func (a *API) Exec(ctx context.Context, spec ExecSpec) (ExecResult, error) {
	stream, err := a.openExec(ctx, spec.ContainerID,
		[]string{"/usr/local/bin/dotto-exec", spec.PgidFile, spec.Command},
		spec.WorkDir, nil, 0)
	if err != nil {
		return ExecResult{}, err
	}
	defer stream.Close()

	var stdout, stderr tailBuffer
	stdout.init(4 * maxOutputChars)
	stderr.init(4 * maxOutputChars)

	var killOnce sync.Once
	var killDone chan struct{}
	killGroup := func() {
		killOnce.Do(func() {
			killDone = make(chan struct{})
			go func() {
				defer close(killDone)
				killCtx, cancel := context.WithTimeout(context.Background(), killTimeout)
				defer cancel()
				_ = a.killExecProcess(killCtx, spec.ContainerID, spec.PgidFile)
			}()
		})
	}

	timer := time.NewTimer(time.Duration(spec.Timeout) * time.Second)
	defer timer.Stop()
	poll := time.NewTicker(100 * time.Millisecond)
	defer poll.Stop()

	timedOut := false
	cancelled := false
	exitCode := -1
	finished := false
	var deadline time.Time

	for !finished {
		select {
		case frame, ok := <-stream.frames:
			if !ok {
				finished = true
				break
			}
			if frame.err != nil {
				finished = true
				break
			}
			if frame.stream == 1 {
				stdout.write(frame.data)
			} else {
				stderr.write(frame.data)
			}
		case <-timer.C:
			if !timedOut && !cancelled {
				timedOut = true
				killGroup()
				deadline = time.Now().Add(3 * time.Second)
			}
		case <-ctx.Done():
			if !cancelled {
				cancelled = true
				killGroup()
				deadline = time.Now().Add(3 * time.Second)
			}
		case <-poll.C:
			if !deadline.IsZero() {
				select {
				case <-killDone:
				default:
					if time.Now().After(deadline) {
						finished = true
					}
					continue
				}
			}
			running, code, err := a.execInspect(context.Background(), stream.id)
			if err == nil && !running {
				exitCode = code
				finished = true
			} else if !deadline.IsZero() && time.Now().After(deadline) {
				finished = true
			}
		}
	}

	if cancelled {
		_, _ = a.wait(context.Background(), stream.id, killTimeout)
		return ExecResult{ExitCode: -1, Stderr: "Command cancelled."}, context.Canceled
	}
	if timedOut {
		exitCode = -1
		stderr.write([]byte("\nCommand timed out after " + strconv.Itoa(spec.Timeout) + "s"))
	} else if exitCode == -1 {
		if code, err := a.wait(context.Background(), stream.id, inspectTimeout); err == nil {
			exitCode = code
		}
	}
	if exitCode == 124 || exitCode == 137 || exitCode == 143 {
		// GNU timeout exit statuses can survive from older wrappers; treat them
		// as a timeout when the deadline was not the cause (shouldn't happen).
		if !timedOut {
			exitCode = -1
		}
	}

	so := stdout.text(maxOutputChars)
	se := stderr.text(maxOutputChars)
	so, se = capOutput(so, se)
	return ExecResult{ExitCode: exitCode, Stdout: so, Stderr: se}, nil
}

// killExecProcess sends SIGTERM then SIGKILL to the process group named in the
// pgid file and removes the file.
func (a *API) killExecProcess(ctx context.Context, containerID, pgidFile string) error {
	const script = `i=0
while [ ! -s "$1" ] && [ $i -lt 40 ]; do sleep 0.05; i=$((i+1)); done
p=$(cat "$1" 2>/dev/null) || exit 0
kill -TERM -"$p" 2>/dev/null || true
sleep 0.3
kill -KILL -"$p" 2>/dev/null || true
rm -f "$1"`
	_, _, err := a.captureExec(ctx, containerID,
		[]string{"/bin/sh", "-c", script, "sh", pgidFile}, "/tmp")
	return err
}

// KillProcessGroup kills the process group named by the pgid file. Used by
// the store's storage-quota watchdog.
func (a *API) KillProcessGroup(ctx context.Context, containerID, pgidFile string) error {
	return a.killExecProcess(ctx, containerID, pgidFile)
}

// DirExists reports whether a directory exists in the container.
func (a *API) DirExists(ctx context.Context, containerID, path string) (bool, error) {
	code, _, err := a.captureExec(ctx, containerID, []string{"/usr/bin/test", "-d", path}, "/")
	if err != nil {
		return false, err
	}
	return code == 0, nil
}

// GetFile streams a file out with `cat` over exec. Docker's archive endpoint
// only serves directories (a file path returns 404 on modern engines), and exec
// runs as the same unprivileged user that owns the file.
func (a *API) GetFile(ctx context.Context, containerID, path string) (io.ReadCloser, int64, error) {
	stream, err := a.openExec(ctx, containerID, []string{"/usr/bin/cat", "--", path}, "/", nil, 0)
	if err != nil {
		return nil, 0, err
	}

	first, ok := <-stream.frames
	if !ok {
		stream.Close()
		code, err := a.wait(context.Background(), stream.id, inspectTimeout)
		if err != nil {
			return nil, 0, err
		}
		if code == 0 {
			return io.NopCloser(strings.NewReader("")), 0, nil
		}
		return nil, 0, &FileError{Status: 404, Err: "not found"}
	}
	if first.err != nil {
		stream.Close()
		return nil, 0, first.err
	}
	if first.stream == 2 {
		msg := string(first.data)
		stream.Close()
		if strings.Contains(msg, "No such file") {
			return nil, 0, &FileError{Status: 404, Err: "not found"}
		}
		return nil, 0, &FileError{Status: 400, Err: strings.TrimSpace(msg)}
	}

	size, exists, _ := a.FileSize(ctx, containerID, path)
	if !exists {
		size = -1
	}

	pr, pw := io.Pipe()
	go func() {
		defer stream.Close()
		var writeErr error
		if first.stream == 1 {
			_, writeErr = pw.Write(first.data)
		}
		if writeErr == nil {
			for frame := range stream.frames {
				if frame.err != nil {
					writeErr = frame.err
					break
				}
				if frame.stream == 1 {
					if _, err := pw.Write(frame.data); err != nil {
						writeErr = err
						break
					}
				}
			}
		}
		_ = pw.CloseWithError(writeErr)
	}()
	return pr, size, nil
}

// PutFile writes one file into the container. Docker's archive endpoint can
// only write as root onto the container rootfs, which is read-only here, so the
// bytes are streamed over exec stdin to an unprivileged shell that writes a
// sibling temp file, verifies the byte count, and renames it into place. A
// cancelled or failed upload never exposes a partial target.
func (a *API) PutFile(ctx context.Context, containerID, path string, content io.Reader, length int64) error {
	dir := path[:strings.LastIndex(path, "/")]
	name := path[strings.LastIndex(path, "/")+1:]
	if dir == "" {
		dir = "/"
	}
	temp := path + ".part." + strconv.FormatInt(time.Now().UnixNano(), 36)

	script := `mkdir -p "$1" || exit 1
trap 'rm -f "$2"' EXIT
head -c "$4" > "$2" || exit 1
[ "$(wc -c < "$2")" -eq "$4" ] || exit 1
mv -f "$2" "$1/$3"`
	cmd := []string{"/bin/sh", "-c", script, "sh", dir, temp, name, strconv.FormatInt(length, 10)}

	stream, err := a.openExec(ctx, containerID, cmd, "/", content, length)
	if err != nil {
		a.removePath(context.Background(), containerID, temp)
		return err
	}
	defer stream.Close()

	var stderr bytes.Buffer
	ctxDone := ctx.Done()
	for {
		select {
		case frame, ok := <-stream.frames:
			if !ok {
				goto finished
			}
			if frame.err != nil {
				a.removePath(context.Background(), containerID, temp)
				return frame.err
			}
			if frame.stream == 2 && stderr.Len() < 4096 {
				stderr.Write(frame.data)
			}
		case <-ctxDone:
			a.removePath(context.Background(), containerID, temp)
			return ctx.Err()
		}
	}
finished:
	// Close the stream before removing the temp file so the shell would have
	// exited (its EXIT trap removes the temp file itself on failure).
	stream.Close()
	exitCode, err := a.wait(context.Background(), stream.id, inspectTimeout)
	if err != nil {
		a.removePath(context.Background(), containerID, temp)
		return err
	}
	if exitCode != 0 {
		a.removePath(context.Background(), containerID, temp)
		return &FileError{Status: 500, Err: "write failed: " + strings.TrimSpace(stderr.String())}
	}
	return nil
}

func (a *API) removePath(ctx context.Context, containerID, path string) {
	_, _, _ = a.captureExec(ctx, containerID, []string{"/usr/bin/rm", "-f", "--", path}, "/")
}

// validateRawPath rejects empty, relative, over-long, NUL-bearing and `..`
// paths before any filesystem access.
func validateRawPath(raw string) error {
	if raw == "" || !strings.HasPrefix(raw, "/") || strings.ContainsRune(raw, 0) || len(raw) > 4096 {
		return &FileError{Status: 400, Err: "invalid path"}
	}
	for _, part := range strings.Split(raw, "/") {
		if part == ".." {
			return &FileError{Status: 400, Err: "invalid path"}
		}
	}
	return nil
}

func pathAllowed(p string) bool {
	for _, root := range []string{"/work", "/storage"} {
		if p == root || strings.HasPrefix(p, root+"/") {
			return true
		}
	}
	return false
}

// ResolvePath resolves a sandbox path inside the container with realpath, so
// symlinks cannot escape /work or /storage. Writes resolve the parent.
func (a *API) ResolvePath(ctx context.Context, containerID, raw string, forWrite bool) (string, error) {
	if err := validateRawPath(raw); err != nil {
		return "", err
	}

	var target string
	if forWrite {
		idx := strings.LastIndex(raw, "/")
		parent, base := raw[:idx+1], raw[idx+1:]
		if parent == "" {
			parent = "/"
		}
		if base == "" || base == "." || base == ".." {
			return "", &FileError{Status: 400, Err: "invalid path"}
		}
		resolvedParent, err := a.realpath(ctx, containerID, parent, false)
		if err != nil {
			return "", err
		}
		target = strings.TrimRight(resolvedParent, "/") + "/" + base
	} else {
		var err error
		target, err = a.realpath(ctx, containerID, raw, true)
		if err != nil {
			return "", err
		}
	}

	if !pathAllowed(target) {
		return "", &FileError{Status: 400, Err: "invalid path"}
	}
	return target, nil
}

// realpath runs coreutils realpath inside the container. With existing=true
// a missing path returns 404; otherwise the parent realpath is computed (-m).
func (a *API) realpath(ctx context.Context, containerID, path string, existing bool) (string, error) {
	args := []string{"/usr/bin/realpath", "-m", "--", path}
	if existing {
		args = []string{"/usr/bin/realpath", "--", path}
	}
	code, out, err := a.captureExec(ctx, containerID, args, "/")
	if err != nil {
		return "", err
	}
	if code != 0 {
		if existing {
			return "", &FileError{Status: 404, Err: "not found"}
		}
		return "", &FileError{Status: 400, Err: "invalid path"}
	}
	return out, nil
}

// FileSize returns the size of an existing file, or exists=false when missing.
func (a *API) FileSize(ctx context.Context, containerID, path string) (int64, bool, error) {
	code, out, err := a.captureExec(ctx, containerID, []string{"/usr/bin/stat", "-c", "%s", "--", path}, "/")
	if err != nil {
		return 0, false, err
	}
	if code != 0 {
		return 0, false, nil
	}
	size, err := strconv.ParseInt(strings.TrimSpace(out), 10, 64)
	if err != nil {
		return 0, false, err
	}
	return size, true, nil
}
