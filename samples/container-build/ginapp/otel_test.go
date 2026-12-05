package main

import (
	"context"
	"log/slog"
	"net"
	"testing"
	"time"

	"go.opentelemetry.io/contrib/bridges/otelslog"
	collectlogs "go.opentelemetry.io/proto/otlp/collector/logs/v1"
	"google.golang.org/grpc"
)

type testLogCollector struct {
	collectlogs.UnimplementedLogsServiceServer
	exports chan *collectlogs.ExportLogsServiceRequest
}

func (c *testLogCollector) Export(_ context.Context, req *collectlogs.ExportLogsServiceRequest) (*collectlogs.ExportLogsServiceResponse, error) {
	c.exports <- req
	return &collectlogs.ExportLogsServiceResponse{}, nil
}

func TestOpenTelemetryExportsSlogRecords(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	server := grpc.NewServer()
	collector := &testLogCollector{exports: make(chan *collectlogs.ExportLogsServiceRequest, 1)}
	collectlogs.RegisterLogsServiceServer(server, collector)
	serveErr := make(chan error, 1)
	go func() { serveErr <- server.Serve(listener) }()
	t.Cleanup(func() {
		server.Stop()
		if err := <-serveErr; err != nil {
			t.Errorf("collector server: %v", err)
		}
	})

	t.Setenv("OTEL_SDK_DISABLED", "false")
	t.Setenv("OTEL_EXPORTER_OTLP_ENDPOINT", "http://"+listener.Addr().String())
	t.Setenv("OTEL_EXPORTER_OTLP_INSECURE", "false")
	t.Setenv("OTEL_EXPORTER_OTLP_TRACES_INSECURE", "true")
	t.Setenv("OTEL_EXPORTER_OTLP_METRICS_INSECURE", "true")
	t.Setenv("OTEL_EXPORTER_OTLP_LOGS_ENDPOINT", "http://"+listener.Addr().String())
	t.Setenv("OTEL_EXPORTER_OTLP_LOGS_INSECURE", "true")

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	shutdown, enabled, err := initOpenTelemetry(ctx)
	if err != nil || !enabled {
		t.Fatalf("initialize OpenTelemetry: enabled=%t, err=%v", enabled, err)
	}
	slog.New(otelslog.NewHandler("ginapp-test")).Info("telemetry smoke test")
	if err := shutdown(ctx); err != nil {
		t.Fatalf("flush OpenTelemetry: %v", err)
	}

	select {
	case req := <-collector.exports:
		for _, resource := range req.GetResourceLogs() {
			for _, scope := range resource.GetScopeLogs() {
				for _, record := range scope.GetLogRecords() {
					if record.GetBody().GetStringValue() == "telemetry smoke test" {
						return
					}
				}
			}
		}
		t.Fatal("export did not contain the slog record")
	case <-ctx.Done():
		t.Fatal("timed out waiting for the slog record")
	}
}
