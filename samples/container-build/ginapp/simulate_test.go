package main

import (
	"encoding/json"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"testing"

	"github.com/gin-gonic/gin"
)

func TestSimulateCountsUnresolvedFlagsSeparately(t *testing.T) {
	gin.SetMode(gin.TestMode)
	store := NewFlagStore(seedFlags)
	metrics, err := newFlagMetrics(store)
	if err != nil {
		t.Fatal(err)
	}
	api := &flagAPI{store: store, metrics: metrics, logger: slog.New(slog.DiscardHandler)}
	admin := &adminAPI{api: api}
	router := gin.New()
	setupRoutes(router, api, admin)
	server := httptest.NewServer(router)
	defer server.Close()
	admin.baseURL, admin.client = server.URL, server.Client()

	// Product pages (about a third of 200 visits) ask the bulk endpoint for this flag, which then answers
	// 200 with a FLAG_NOT_FOUND result for it.
	const deleted = "search.semantic-ranking"
	store.Delete(deleted)
	resp, err := http.Post(server.URL+"/admin/simulate?shoppers=200", "application/json", nil)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	var summary simulationSummary
	if err := json.NewDecoder(resp.Body).Decode(&summary); err != nil || resp.StatusCode != http.StatusOK {
		t.Fatalf("simulate returned %d: %v", resp.StatusCode, err)
	}

	if variants, ok := summary.Served[deleted]; ok {
		t.Errorf("served[%q] = %v, want the deleted flag left out of the served variants", deleted, variants)
	}
	if summary.Unresolved[deleted][ErrorFlagNotFound] == 0 {
		t.Errorf("unresolved = %v, want FLAG_NOT_FOUND results for %q", summary.Unresolved, deleted)
	}
	served := 0
	for _, variants := range summary.Served {
		for _, n := range variants {
			served += n
		}
	}
	if summary.Evaluations != served {
		t.Errorf("evaluations = %d, want %d (served variants only)", summary.Evaluations, served)
	}
}
