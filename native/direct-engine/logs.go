package main

import (
	"context"
	"fmt"
	"log/slog"
	"regexp"
	"strings"
	"sync"
	"time"
)

const (
	maxLogMsg = 1024
	// Engine records are debug detail from magicsock. At most logBurst of
	// them pass at once, refilled at logRefill per second; the rest are
	// counted and reported as suppressed.
	logBurst  = 50
	logRefill = 5
)

// logSink turns diagnostics into log events. Every message passes redact,
// which removes the secrets the helper holds and every URL query, and is cut
// to maxLogMsg bytes.
type logSink struct {
	out *emitter

	mu         sync.Mutex
	secrets    []string // gateway token, node private key text
	ticket     string
	open       bool // engine records pass only after started
	tokens     float64
	last       time.Time
	suppressed int
}

func newLogSink(out *emitter) *logSink {
	return &logSink{out: out, tokens: logBurst, last: time.Now()}
}

func (s *logSink) addSecret(v string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if v != "" {
		s.secrets = append(s.secrets, v)
	}
}

func (s *logSink) setTicket(t string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.ticket = t
}

func (s *logSink) openEngine() {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.open = true
}

var urlQuery = regexp.MustCompile(`(?i)(\b[a-z][a-z0-9+.-]*://[^\s"'<>?]*)\?[^\s"'<>]*`)

func (s *logSink) redact(msg string) string {
	s.mu.Lock()
	secrets := append([]string(nil), s.secrets...)
	if s.ticket != "" {
		secrets = append(secrets, s.ticket)
	}
	s.mu.Unlock()
	for _, v := range secrets {
		msg = strings.ReplaceAll(msg, v, "[redacted]")
		msg = strings.ReplaceAll(msg, strings.ToLower(v), "[redacted]")
	}
	msg = urlQuery.ReplaceAllString(msg, "$1?[redacted]")
	if len(msg) > maxLogMsg {
		msg = msg[:maxLogMsg]
	}
	return strings.ToValidUTF8(msg, "?")
}

// log reports one of the helper's own diagnostics.
func (s *logSink) log(level, msg string) {
	s.out.emit(logEvent{Ev: "log", Level: level, Msg: s.redact(msg)})
}

// engineRecord reports one engine record, subject to the rate limit.
func (s *logSink) engineRecord(level, msg string) {
	s.mu.Lock()
	if !s.open {
		s.mu.Unlock()
		return
	}
	now := time.Now()
	s.tokens = min(logBurst, s.tokens+now.Sub(s.last).Seconds()*logRefill)
	s.last = now
	if s.tokens < 1 {
		s.suppressed++
		s.mu.Unlock()
		return
	}
	s.tokens--
	dropped := s.suppressed
	s.suppressed = 0
	s.mu.Unlock()
	if dropped > 0 {
		s.log("debug", fmt.Sprintf("%d engine log lines suppressed", dropped))
	}
	s.log(level, msg)
}

// engineHandler is the engine's slog handler. magicsock writes everything at
// Debug through it.
type engineHandler struct{ s *logSink }

func (h engineHandler) Enabled(context.Context, slog.Level) bool { return true }

func (h engineHandler) Handle(_ context.Context, r slog.Record) error {
	level := "debug"
	switch {
	case r.Level >= slog.LevelError:
		level = "error"
	case r.Level >= slog.LevelWarn:
		level = "warn"
	case r.Level >= slog.LevelInfo:
		level = "info"
	}
	msg := r.Message
	r.Attrs(func(a slog.Attr) bool {
		msg += " " + a.Key + "=" + a.Value.String()
		return true
	})
	h.s.engineRecord(level, msg)
	return nil
}

func (h engineHandler) WithAttrs([]slog.Attr) slog.Handler { return h }
func (h engineHandler) WithGroup(string) slog.Handler      { return h }

// stdLogWriter takes the standard log package's output, which quic-go and
// some Tailscale code write to, and passes each line through the same
// redaction and rate limit as engine records, instead of standard error.
type stdLogWriter struct{ s *logSink }

func (w stdLogWriter) Write(p []byte) (int, error) {
	for line := range strings.SplitSeq(strings.TrimRight(string(p), "\r\n"), "\n") {
		w.s.engineRecord("info", strings.TrimRight(line, "\r"))
	}
	return len(p), nil
}
