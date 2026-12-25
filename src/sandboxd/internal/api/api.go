package api

import (
	"context"
	"crypto/subtle"
	"encoding/json"
	"errors"
	"io"
	"log"
	"net/http"
	"strconv"
	"strings"

	"github.com/2048khz-gachi-rmx/dotto/sandboxd/internal/sandbox"
)

// Server exposes the typed sandbox API. It never accepts container
// configuration from the client: the policy lives in sandbox.Config.
type Server struct {
	store *sandbox.Store
	token string
}

// NewServer builds the API handler. An empty token disables auth (the private
// docker_socket network is the boundary); a configured token must match
// X-Sandboxd-Token in constant time.
func NewServer(store *sandbox.Store, token string) *Server {
	return &Server{store: store, token: token}
}

func (s *Server) Handler() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("/healthz", s.handleHealth)
	mux.HandleFunc("/sessions/", s.handleSession)
	if s.token == "" {
		return mux
	}
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Path == "/healthz" {
			mux.ServeHTTP(w, r)
			return
		}
		supplied := r.Header.Get("X-Sandboxd-Token")
		if subtle.ConstantTimeCompare([]byte(supplied), []byte(s.token)) != 1 {
			writeJSON(w, http.StatusUnauthorized, map[string]string{"error": "unauthorized"})
			return
		}
		mux.ServeHTTP(w, r)
	})
}

func (s *Server) handleHealth(w http.ResponseWriter, r *http.Request) {
	writeJSON(w, http.StatusOK, map[string]string{"status": "ok"})
}

func (s *Server) handleSession(w http.ResponseWriter, r *http.Request) {
	rest := strings.TrimPrefix(r.URL.Path, "/sessions/")
	if rest == "" {
		writeError(w, &sandbox.FileError{Status: 400, Err: "missing session id"})
		return
	}
	parts := strings.SplitN(rest, "/", 2)
	sessionID := parts[0]
	action := ""
	if len(parts) == 2 {
		action = parts[1]
	}

	switch {
	case action == "ensure" && r.Method == http.MethodPost:
		s.handleEnsure(w, r, sessionID)
	case action == "execute" && r.Method == http.MethodPost:
		s.handleExecute(w, r, sessionID)
	case action == "file" && r.Method == http.MethodGet:
		s.handleGetFile(w, r, sessionID)
	case action == "file" && r.Method == http.MethodPut:
		s.handlePutFile(w, r, sessionID)
	case action == "" && r.Method == http.MethodDelete:
		s.handleDispose(w, r, sessionID)
	default:
		http.NotFound(w, r)
	}
}

func (s *Server) handleEnsure(w http.ResponseWriter, r *http.Request, sessionID string) {
	var req sandbox.EnsureRequest
	if r.Body != nil {
		_ = json.NewDecoder(io.LimitReader(r.Body, 1<<20)).Decode(&req)
	}
	sess, err := s.store.EnsureForCaller(r.Context(), sessionID, req.CallerId, req.ForkFromSessionId)
	if err != nil {
		writeError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, sandbox.EnsureResponse{
		SessionId:   sess.ID,
		ContainerId: sess.ContainerID,
	})
}

func (s *Server) handleExecute(w http.ResponseWriter, r *http.Request, sessionID string) {
	var req sandbox.ExecRequest
	if err := json.NewDecoder(io.LimitReader(r.Body, 4<<20)).Decode(&req); err != nil {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid json"})
		return
	}
	result, err := s.store.Execute(r.Context(), sessionID, req)
	if errors.Is(err, context.Canceled) {
		writeJSON(w, 499, result)
		return
	}
	if err != nil {
		writeError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, result)
}

func (s *Server) handleGetFile(w http.ResponseWriter, r *http.Request, sessionID string) {
	rawPath := r.URL.Query().Get("path")
	if rawPath == "" {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid path"})
		return
	}
	stream, length, err := s.store.TransferFileOut(r.Context(), sessionID, rawPath)
	if err != nil {
		writeError(w, err)
		return
	}
	defer stream.Close()

	w.Header().Set("Content-Type", "application/octet-stream")
	if length >= 0 {
		w.Header().Set("Content-Length", strconv.FormatInt(length, 10))
	} else {
		// Unknown size (file replaced during streaming): let the client read
		// until EOF rather than announce a stale length.
		w.Header().Del("Content-Length")
	}
	w.WriteHeader(http.StatusOK)
	if _, err := io.Copy(w, stream); err != nil {
		log.Printf("file out %s/%s: %v", sessionID, rawPath, err)
	}
}

func (s *Server) handlePutFile(w http.ResponseWriter, r *http.Request, sessionID string) {
	rawPath := r.URL.Query().Get("path")
	if rawPath == "" {
		writeJSON(w, http.StatusBadRequest, map[string]string{"error": "invalid path"})
		return
	}
	length := r.ContentLength
	if length <= 0 {
		writeJSON(w, http.StatusLengthRequired, map[string]string{"error": "Content-Length is required"})
		return
	}
	dedupe := false
	switch strings.ToLower(r.URL.Query().Get("dedupe")) {
	case "1", "true", "yes":
		dedupe = true
	}

	path, err := s.store.TransferFileIn(r.Context(), sessionID, rawPath, r.Body, length, dedupe)
	if err != nil {
		writeError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, map[string]string{"path": path})
}

func (s *Server) handleDispose(w http.ResponseWriter, r *http.Request, sessionID string) {
	if err := s.store.Dispose(r.Context(), sessionID); err != nil {
		writeError(w, err)
		return
	}
	writeJSON(w, http.StatusOK, map[string]string{"status": "disposed"})
}

func writeJSON(w http.ResponseWriter, status int, payload any) {
	data, _ := json.Marshal(payload)
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Content-Length", strconv.Itoa(len(data)))
	w.WriteHeader(status)
	_, _ = w.Write(data)
}

func writeError(w http.ResponseWriter, err error) {
	var fileErr *sandbox.FileError
	if errors.As(err, &fileErr) {
		writeJSON(w, fileErr.Status, map[string]string{"error": fileErr.Err})
		return
	}
	if errors.Is(err, sandbox.ErrNotFound) {
		writeJSON(w, http.StatusNotFound, map[string]string{"error": "not found"})
		return
	}
	if errors.Is(err, context.DeadlineExceeded) {
		writeJSON(w, http.StatusGatewayTimeout, map[string]string{"error": "timeout"})
		return
	}
	log.Printf("api error: %v", err)
	writeJSON(w, http.StatusInternalServerError, map[string]string{"error": err.Error()})
}
