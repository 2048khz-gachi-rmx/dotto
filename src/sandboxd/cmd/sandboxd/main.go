package main

import (
	"context"
	"errors"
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

func configFromEnv() sandbox.Config {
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
	cfg.WorkTmpfsMb = envInt("SANDBOX_WORK_TMPFS_MB", cfg.WorkTmpfsMb)
	cfg.StorageQuotaMb = envInt("SANDBOX_STORAGE_QUOTA_MB", cfg.StorageQuotaMb)
	cfg.StartTimeout = envDuration("SANDBOX_START_TIMEOUT", cfg.StartTimeout)
	cfg.WallClockTimeout = envDuration("SANDBOX_WALL_CLOCK_TIMEOUT", cfg.WallClockTimeout)
	cfg.PidsLimit = envInt("SANDBOX_PIDS_LIMIT", cfg.PidsLimit)
	return cfg
}

func main() {
	cfg := configFromEnv()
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
	go store.RunReaper(ctx)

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
