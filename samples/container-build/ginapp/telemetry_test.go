package main

import (
	"bytes"
	"context"
	"net"
	"sync"
	"testing"
	"time"

	collectlogs "go.opentelemetry.io/proto/otlp/collector/logs/v1"
	collectmetrics "go.opentelemetry.io/proto/otlp/collector/metrics/v1"
	collecttrace "go.opentelemetry.io/proto/otlp/collector/trace/v1"
	"google.golang.org/grpc"
)

// testLogCollector records the OTLP log exports it receives.
type testLogCollector struct {
	collectlogs.UnimplementedLogsServiceServer
	mu       sync.Mutex
	requests []*collectlogs.ExportLogsServiceRequest
}

func (c *testLogCollector) Export(_ context.Context, req *collectlogs.ExportLogsServiceRequest) (*collectlogs.ExportLogsServiceResponse, error) {
	c.mu.Lock()
	defer c.mu.Unlock()
	c.requests = append(c.requests, req)
	return &collectlogs.ExportLogsServiceResponse{}, nil
}

func (c *testLogCollector) received() []*collectlogs.ExportLogsServiceRequest {
	c.mu.Lock()
	defer c.mu.Unlock()
	return append([]*collectlogs.ExportLogsServiceRequest(nil), c.requests...)
}

// The trace and metric collectors accept exports so that shutting down every provider succeeds.
type testTraceCollector struct {
	collecttrace.UnimplementedTraceServiceServer
}

func (testTraceCollector) Export(context.Context, *collecttrace.ExportTraceServiceRequest) (*collecttrace.ExportTraceServiceResponse, error) {
	return &collecttrace.ExportTraceServiceResponse{}, nil
}

type testMetricCollector struct {
	collectmetrics.UnimplementedMetricsServiceServer
}

func (testMetricCollector) Export(context.Context, *collectmetrics.ExportMetricsServiceRequest) (*collectmetrics.ExportMetricsServiceResponse, error) {
	return &collectmetrics.ExportMetricsServiceResponse{}, nil
}

func TestSetupTelemetryExportsSlogRecordsWithTraceContext(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	server := grpc.NewServer()
	logs := &testLogCollector{}
	collectlogs.RegisterLogsServiceServer(server, logs)
	collecttrace.RegisterTraceServiceServer(server, testTraceCollector{})
	collectmetrics.RegisterMetricsServiceServer(server, testMetricCollector{})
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
	t.Setenv("OTEL_EXPORTER_OTLP_INSECURE", "true")
	t.Setenv("OTEL_SERVICE_NAME", "flags-test")

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	logger, shutdown, err := setupTelemetry(ctx)
	if err != nil {
		t.Fatalf("set up OpenTelemetry: %v", err)
	}

	spanCtx, span := tracer.Start(ctx, "telemetry smoke test")
	logger.InfoContext(spanCtx, "telemetry smoke test")
	span.End()
	if err := shutdown(ctx); err != nil {
		t.Fatalf("flush OpenTelemetry: %v", err)
	}

	traceID, spanID := span.SpanContext().TraceID(), span.SpanContext().SpanID()
	for _, req := range logs.received() {
		for _, resourceLogs := range req.GetResourceLogs() {
			for _, scope := range resourceLogs.GetScopeLogs() {
				for _, record := range scope.GetLogRecords() {
					if record.GetBody().GetStringValue() != "telemetry smoke test" {
						continue
					}
					if !bytes.Equal(record.GetTraceId(), traceID[:]) || !bytes.Equal(record.GetSpanId(), spanID[:]) {
						t.Errorf("log record isn't correlated with the active span: trace %x span %x, want %s %s",
							record.GetTraceId(), record.GetSpanId(), traceID, spanID)
					}
					for _, attr := range resourceLogs.GetResource().GetAttributes() {
						if attr.GetKey() == "service.name" && attr.GetValue().GetStringValue() == "flags-test" {
							return
						}
					}
					t.Fatal("log resource doesn't carry service.name from OTEL_SERVICE_NAME")
				}
			}
		}
	}
	t.Fatal("no OTLP log export contained the slog record")
}
