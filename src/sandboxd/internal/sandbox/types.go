package sandbox

import "time"

// Config is the fixed container template policy. It is read once at startup and
// never influenced by a client request: the bot can only choose the session id,
// the caller id, the command, and the file path.
type Config struct {
	Image            string
	Network          string
	UseGVisor        bool
	StorageBase      string
	DNSServers       []string
	CPUCount         float64
	MemoryMb         int64
	StorageQuotaMb   int64
	StartTimeout     time.Duration
	WallClockTimeout time.Duration
	PidsLimit        int64
	RuntimeName      string

	SessionBase              string
	SessionThresholdMb       int64
	SessionPerSessionPercent int
	SessionMaxAge            time.Duration
	SessionSweepInterval     time.Duration
}

func DefaultConfig() Config {
	return Config{
		Image:                    "dotto-sandbox:latest",
		Network:                  "sandbox",
		UseGVisor:                true,
		StorageBase:              "/var/lib/dotto-sandbox",
		DNSServers:               []string{"1.1.1.1", "8.8.8.8"},
		CPUCount:                 1,
		MemoryMb:                 1536,
		StorageQuotaMb:           200,
		StartTimeout:             30 * time.Second,
		WallClockTimeout:         15 * time.Minute,
		PidsLimit:                256,
		RuntimeName:              "runsc",
		SessionBase:              "/dev/shm/dotto-sessions",
		SessionThresholdMb:       2048,
		SessionPerSessionPercent: 25,
		SessionMaxAge:            24 * time.Hour,
		SessionSweepInterval:     1 * time.Hour,
	}
}

type ExecRequest struct {
	Command string `json:"command"`
	Cwd     string `json:"cwd"`
	Timeout string `json:"timeout"`
}

type ExecResult struct {
	ExitCode int    `json:"exitCode"`
	Stdout   string `json:"stdout"`
	Stderr   string `json:"stderr"`
}

type EnsureRequest struct {
	CallerId          string `json:"callerId"`
	ForkFromSessionId string `json:"forkFromSessionId,omitempty"`
}

type EnsureResponse struct {
	SessionId   string `json:"sessionId"`
	ContainerId string `json:"containerId"`
}

type FileError struct {
	Status int
	Err    string
}

func (e *FileError) Error() string { return e.Err }
