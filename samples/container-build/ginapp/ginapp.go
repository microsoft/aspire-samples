package main

import (
	"context"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"os"
	"os/signal"
	"strconv"
	"strings"
	"syscall"
	"time"

	"github.com/gin-gonic/gin"
)

// Shutdown drains in-flight requests and then flushes telemetry, each with its own deadline so that a slow request
// can't use up the flush time. Air waits longer than both together (kill_delay in .air.toml) before it force-kills the
// app on a hot reload.
const (
	drainTimeout = 5 * time.Second
	flushTimeout = 5 * time.Second
)

func main() {
	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGINT, syscall.SIGTERM)
	defer stop()

	logger, shutdownTelemetry, err := setupTelemetry(ctx)
	if err != nil {
		logger = slog.New(slog.NewTextHandler(os.Stdout, nil))
		logger.Warn("Continuing without OpenTelemetry: the exporters couldn't be created", "error", err)
		shutdownTelemetry = func(context.Context) error { return nil }
	}
	slog.SetDefault(logger)

	port, err := strconv.Atoi(os.Getenv("PORT"))
	if err != nil {
		logger.Error("Set the PORT environment variable to the port to listen on", "PORT", os.Getenv("PORT"))
		os.Exit(1)
	}

	store := NewFlagStore(seedFlags)
	metrics, err := newFlagMetrics(store)
	if err != nil {
		logger.Error("Failed to create the Contoso.FeatureFlags instruments", "error", err)
		os.Exit(1)
	}
	api := &flagAPI{store: store, metrics: metrics, logger: logger}

	// The AppHost sets FLAGS_ADMIN_ENABLED only in run mode. It enables the endpoints that change flags and the admin
	// endpoints behind the dashboard commands; without it the service lists and evaluates its catalog read-only.
	var admin *adminAPI
	if strings.EqualFold(os.Getenv("FLAGS_ADMIN_ENABLED"), "true") {
		admin = newAdminAPI(api, port)
	}

	router := gin.New()
	router.HandleMethodNotAllowed = true
	configureTrustedProxies(router, logger)
	setupMiddleware(router)
	setupRoutes(router, api, admin)

	server := &http.Server{Addr: fmt.Sprintf(":%d", port), Handler: router, ReadHeaderTimeout: 10 * time.Second}
	serverErr := make(chan error, 1)
	go func() { serverErr <- server.ListenAndServe() }()
	logger.Info("Feature flag service listening", "port", port, "flags", len(seedFlags), "admin_endpoints", admin != nil)

	select {
	case err := <-serverErr:
		if !errors.Is(err, http.ErrServerClosed) {
			logger.Error("Server failed", "error", err)
		}
	case <-ctx.Done():
		logger.Info("Shutting down; draining in-flight requests")
	}

	drainCtx, cancelDrain := context.WithTimeout(context.Background(), drainTimeout)
	defer cancelDrain()
	if err := server.Shutdown(drainCtx); err != nil {
		logger.Error("Graceful shutdown failed", "error", err)
	}
	flushCtx, cancelFlush := context.WithTimeout(context.Background(), flushTimeout)
	defer cancelFlush()
	if err := shutdownTelemetry(flushCtx); err != nil {
		fmt.Fprintf(os.Stderr, "Failed to flush telemetry: %v\n", err)
	}
}
