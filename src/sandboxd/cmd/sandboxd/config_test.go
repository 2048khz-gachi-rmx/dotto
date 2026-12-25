package main

import (
	"os"
	"strings"
	"testing"
	"time"
)

var sessionEnvKeys = []string{
	"SANDBOX_SESSION_BASE",
	"SANDBOX_SESSION_THRESHOLD_MB",
	"SANDBOX_SESSION_PER_SESSION_PERCENT",
	"SANDBOX_SESSION_MAX_AGE",
	"SANDBOX_SESSION_SWEEP_INTERVAL",
}

func clearSessionEnv(t *testing.T) {
	t.Helper()
	for _, key := range sessionEnvKeys {
		key := key
		old, had := os.LookupEnv(key)
		_ = os.Unsetenv(key)
		t.Cleanup(func() {
			if had {
				_ = os.Setenv(key, old)
			} else {
				_ = os.Unsetenv(key)
			}
		})
	}
}

func TestSessionConfigDefaults(t *testing.T) {
	clearSessionEnv(t)
	cfg, err := configFromEnv()
	if err != nil {
		t.Fatalf("configFromEnv() error = %v", err)
	}
	if cfg.SessionBase != "/dev/shm/dotto-sessions" {
		t.Fatalf("SessionBase = %q", cfg.SessionBase)
	}
	if cfg.SessionThresholdMb != 2048 {
		t.Fatalf("SessionThresholdMb = %d", cfg.SessionThresholdMb)
	}
	if cfg.SessionPerSessionPercent != 25 {
		t.Fatalf("SessionPerSessionPercent = %d", cfg.SessionPerSessionPercent)
	}
	if cfg.SessionMaxAge != 24*time.Hour {
		t.Fatalf("SessionMaxAge = %s", cfg.SessionMaxAge)
	}
	if cfg.SessionSweepInterval != time.Hour {
		t.Fatalf("SessionSweepInterval = %s", cfg.SessionSweepInterval)
	}
}

func TestSessionConfigOverrides(t *testing.T) {
	clearSessionEnv(t)
	t.Setenv("SANDBOX_SESSION_BASE", "/tmp/custom-sessions")
	t.Setenv("SANDBOX_SESSION_THRESHOLD_MB", "512")
	t.Setenv("SANDBOX_SESSION_PER_SESSION_PERCENT", "10")
	t.Setenv("SANDBOX_SESSION_MAX_AGE", "6h")
	t.Setenv("SANDBOX_SESSION_SWEEP_INTERVAL", "5m")

	cfg, err := configFromEnv()
	if err != nil {
		t.Fatalf("configFromEnv() error = %v", err)
	}
	if cfg.SessionBase != "/tmp/custom-sessions" || cfg.SessionThresholdMb != 512 ||
		cfg.SessionPerSessionPercent != 10 || cfg.SessionMaxAge != 6*time.Hour ||
		cfg.SessionSweepInterval != 5*time.Minute {
		t.Fatalf("overrides not applied: %+v", cfg)
	}
}

func TestSessionConfigInvalidValuesFailNamingSetting(t *testing.T) {
	cases := []struct {
		key   string
		value string
	}{
		{"SANDBOX_SESSION_BASE", "   "},
		{"SANDBOX_SESSION_THRESHOLD_MB", "0"},
		{"SANDBOX_SESSION_THRESHOLD_MB", "-1"},
		{"SANDBOX_SESSION_THRESHOLD_MB", "abc"},
		{"SANDBOX_SESSION_PER_SESSION_PERCENT", "-1"},
		{"SANDBOX_SESSION_PER_SESSION_PERCENT", "101"},
		{"SANDBOX_SESSION_PER_SESSION_PERCENT", "abc"},
		{"SANDBOX_SESSION_MAX_AGE", "0s"},
		{"SANDBOX_SESSION_MAX_AGE", "-1h"},
		{"SANDBOX_SESSION_MAX_AGE", "abc"},
		{"SANDBOX_SESSION_SWEEP_INTERVAL", "0s"},
		{"SANDBOX_SESSION_SWEEP_INTERVAL", "-1h"},
		{"SANDBOX_SESSION_SWEEP_INTERVAL", "abc"},
	}
	for _, tc := range cases {
		t.Run(tc.key+"="+tc.value, func(t *testing.T) {
			clearSessionEnv(t)
			t.Setenv(tc.key, tc.value)
			_, err := configFromEnv()
			if err == nil {
				t.Fatalf("configFromEnv() succeeded with %s=%q", tc.key, tc.value)
			}
			if !strings.Contains(err.Error(), tc.key) {
				t.Fatalf("error %q does not name %s", err, tc.key)
			}
		})
	}
}
