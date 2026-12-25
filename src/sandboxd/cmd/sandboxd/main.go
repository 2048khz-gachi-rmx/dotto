package main

import (
	"context"
	"errors"
	"fmt"
	"log"
	"net"
	"net/http"
	"os"
	"os/signal"
	"strconv"
	"strings"
	"syscall"
	"time"

	"github.com/2048khz-gachi-rmx/dotto/sandboxd/internal/api"
	"github.com/2048khz-gachi-rmx/dotto/sandboxd/internal/sandbox"
)

func env(key, fallback string) string {
	if v, ok := os.LookupEnv(key); ok {
		return v
	}
	return fallback
}

func envInt(key string, fallback int64) int64 {
	if v := os.Getenv(key); v != "" {
		if n, err := strconv.ParseInt(v, 10, 64); err == nil {
			return n
		}
	}
	return fallback
}

func envFloat(key string, fallback float64) float64 {
	if v := os.Getenv(key); v != "" {
		if f, err := strconv.ParseFloat(v, 64); err == nil {
			return f
		}
	}
	return fallback
}

func envDuration(key string, fallback time.Duration) time.Duration {
	if v := os.Getenv(key); v != "" {
		if d, err := time.ParseDuration(v); err == nil {
			return d
		}
	}
	return fallback
}

func envBool(key string, fallback bool) bool {
	if v := os.Getenv(key); v != "" {
		return v == "1" || strings.EqualFold(v, "true")
	}
	return fallback
}

func configFromEnv() (sandbox.Config, error) {
	cfg := sandbox.DefaultConfig()
	cfg.Image = env("SANDBOX_IMAGE", cfg.Image)
	cfg.Network = env("SANDBOX_NETWORK", cfg.Network)
	cfg.UseGVisor = envBool("SANDBOX_USE_GVISOR", cfg.UseGVisor)
	cfg.StorageBase = env("SANDBOX_STORAGE_BASE", cfg.StorageBase)
	if dns := os.Getenv("SANDBOX_DNS_SERVERS"); dns != "" {
		cfg.DNSServers = nil
		for _, part := range strings.Split(dns, ",") {
			if s := strings.TrimSpace(part); s != "" {
				cfg.DNSServers = append(cfg.DNSServers, s)
			}
		}
	}
	cfg.CPUCount = envFloat("SANDBOX_CPU_COUNT", cfg.CPUCount)
	cfg.MemoryMb = envInt("SANDBOX_MEMORY_MB", cfg.MemoryMb)
	cfg.StorageQuotaMb = envInt("SANDBOX_STORAGE_QUOTA_MB", cfg.StorageQuotaMb)
	cfg.StartTimeout = envDuration("SANDBOX_START_TIMEOUT", cfg.StartTimeout)
	cfg.WallClockTimeout = envDuration("SANDBOX_WALL_CLOCK_TIMEOUT", cfg.WallClockTimeout)
	cfg.PidsLimit = envInt("SANDBOX_PIDS_LIMIT", cfg.PidsLimit)

	if err := loadSessionConfig(&cfg); err != nil {
		return cfg, err
	}
	return cfg, nil
}

func loadSessionConfig(cfg *sandbox.Config) error {
	if v, ok := os.LookupEnv("SANDBOX_SESSION_BASE"); ok {
		if strings.TrimSpace(v) == "" {
			return fmt.Errorf("SANDBOX_SESSION_BASE must not be empty")
		}
		cfg.SessionBase = v
	}
	if strings.TrimSpace(cfg.SessionBase) == "" {
		return fmt.Errorf("SANDBOX_SESSION_BASE must not be empty")
	}

	var err error
	if cfg.SessionThresholdMb, err = envIntStrict("SANDBOX_SESSION_THRESHOLD_MB", cfg.SessionThresholdMb); err != nil || cfg.SessionThresholdMb <= 0 {
		if err != nil {
			return err
		}
		return fmt.Errorf("SANDBOX_SESSION_THRESHOLD_MB must be positive (got %d)", cfg.SessionThresholdMb)
	}
	var pct int64
	if pct, err = envIntStrict("SANDBOX_SESSION_PER_SESSION_PERCENT", int64(cfg.SessionPerSessionPercent)); err != nil {
		return err
	}
	cfg.SessionPerSessionPercent = int(pct)
	if cfg.SessionPerSessionPercent < 0 || cfg.SessionPerSessionPercent > 100 {
		return fmt.Errorf("SANDBOX_SESSION_PER_SESSION_PERCENT must be between 0 and 100 (got %d)", cfg.SessionPerSessionPercent)
	}
	if cfg.SessionMaxAge, err = envDurationStrict("SANDBOX_SESSION_MAX_AGE", cfg.SessionMaxAge); err != nil || cfg.SessionMaxAge <= 0 {
		if err != nil {
			return err
		}
		return fmt.Errorf("SANDBOX_SESSION_MAX_AGE must be positive (got %s)", cfg.SessionMaxAge)
	}
	if cfg.SessionSweepInterval, err = envDurationStrict("SANDBOX_SESSION_SWEEP_INTERVAL", cfg.SessionSweepInterval); err != nil || cfg.SessionSweepInterval <= 0 {
		if err != nil {
			return err
		}
		return fmt.Errorf("SANDBOX_SESSION_SWEEP_INTERVAL must be positive (got %s)", cfg.SessionSweepInterval)
	}
	return nil
}

func envIntStrict(key string, fallback int64) (int64, error) {
	v, ok := os.LookupEnv(key)
	if !ok || v == "" {
		return fallback, nil
	}
	n, err := strconv.ParseInt(strings.TrimSpace(v), 10, 64)
	if err != nil {
		return 0, fmt.Errorf("%s: invalid integer %q: %w", key, v, err)
	}
	return n, nil
}

func envDurationStrict(key string, fallback time.Duration) (time.Duration, error) {
	v, ok := os.LookupEnv(key)
	if !ok || v == "" {
		return fallback, nil
	}
	d, err := time.ParseDuration(strings.TrimSpace(v))
	if err != nil {
		return 0, fmt.Errorf("%s: invalid duration %q: %w", key, v, err)
	}
	return d, nil
}

func main() {
	cfg, err := configFromEnv()
	if err != nil {
		log.Fatalf("configuration: %v", err)
	}
	log.SetFlags(log.LstdFlags | log.LUTC)

	dockerAPI, err := sandbox.NewAPI(os.Getenv("DOCKER_HOST"))
	if err != nil {
		log.Fatalf("docker client: %v", err)
	}

	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGINT, syscall.SIGTERM)
	defer stop()

	if exists, err := dockerAPI.ImageExists(ctx, cfg.Image); err == nil && !exists {
		log.Printf("warning: sandbox image %q is not present; sandbox starts will fail until it is pulled", cfg.Image)
	}

	store := sandbox.NewStore(cfg, dockerAPI)
	store.SweepStaleSessions()
	store.CheckSessionCapacity()
	go store.RunReaper(ctx)
	go store.RunSessionSweeper(ctx)

	target := env("SANDBOXD_LISTEN", ":8080")
	ln, err := net.Listen("tcp", target)
	if err != nil {
		log.Fatalf("listen %s: %v", target, err)
	}

	server := &http.Server{
		Handler:           api.NewServer(store, os.Getenv("SANDBOXD_TOKEN")).Handler(),
		ReadHeaderTimeout: 10 * time.Second,
	}

	go func() {
		<-ctx.Done()
		shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		_ = server.Shutdown(shutdownCtx)
	}()

	log.Printf("sandboxd listening on %s, image=%s network=%s gvisor=%v", target, cfg.Image, cfg.Network, cfg.UseGVisor)
	if err := server.Serve(ln); err != nil && !errors.Is(err, http.ErrServerClosed) {
		log.Fatalf("serve: %v", err)
	}
}
