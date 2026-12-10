package main

import (
	"context"
	"crypto/tls"
	"errors"
	"net"
	"net/http"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/quic-go/quic-go"
	"github.com/quic-go/quic-go/http3"

	"github.com/darthShadow/shunpike/engine"
	"github.com/darthShadow/shunpike/engine/peerhttp3"
)

// Silo-Gateway-Error values.
const (
	gwPathNotReady    = "path_not_ready"
	gwPinMismatch     = "pin_mismatch"
	gwUpstreamTimeout = "upstream_timeout"
	gwUpstreamFailed  = "upstream_failed"
	gwStopping        = "stopping"
)

// dialTimeout bounds one QUIC dial and handshake. The gateway dials only
// after it has seen a confirmed direct path, where a handshake takes a few
// round trips; a dial that needs longer is a path that does not work.
const dialTimeout = 5 * time.Second

var (
	errStopping     = errors.New("helper stopping")
	errPathNotReady = errors.New("no confirmed direct path")
	errPinMismatch  = errors.New("the server's key is not tls_pin")
)

// clientPolicy is the module's client policy with the capability document's
// advice applied. The initial stream window stays at the module's 4 MiB,
// which never exceeds a maximum of 4 to 128 MiB.
func clientPolicy(p policySpec) peerhttp3.Policy {
	pol := peerhttp3.DefaultClientPolicy()
	if p.ackDecimation != nil {
		pol.ACKDecimation = *p.ackDecimation
	}
	if p.receiveWindowMiB != nil {
		pol.MaxStreamReceiveWindow = uint64(*p.receiveWindowMiB) << 20
	}
	return pol
}

// dialError marks a failure before a connection existed: the dial, the
// handshake, or the engine's lease check.
type dialError struct{ err error }

func (e *dialError) Error() string { return "direct dial: " + e.err.Error() }
func (e *dialError) Unwrap() error { return e.err }

// directTransport carries requests to one API host identity (node key and
// pin) under one policy over the engine's packet connection. It is what
// peerhttp3.Transport does for one host, built from the same parts
// (peerhttp3.PinnedTLS, Policy.QUICConfig, a quic.Transport on
// Engine.PacketConn and Engine.TrackConnection), with two differences the
// gateway needs:
//
//   - A failed dial returns at once. peerhttp3.Transport.RoundTrip waits up to
//     the 20-second handshake timeout after a failed dial for Resolve to name
//     another identity (transport.go:69-95). The helper never changes the
//     identity of a transport: an update replaces the whole transport.
//   - A pin mismatch is reported as such, from the TLS verification itself.
//
// Its fields are fixed at construction, so a changed host or policy means a
// new directTransport; closing the old one closes its connections.
type directTransport struct {
	engine *engine.Engine
	host   hostSpec
	policy peerhttp3.Policy

	mu          sync.Mutex
	udp         *quic.Transport
	h3          *http3.Transport
	closed      bool
	pinMismatch atomic.Bool
}

func newDirectTransport(e *engine.Engine, host hostSpec, pol peerhttp3.Policy) *directTransport {
	return &directTransport{engine: e, host: host, policy: pol}
}

func (t *directTransport) init() (*http3.Transport, error) {
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.closed {
		return nil, net.ErrClosed
	}
	if t.h3 != nil {
		return t.h3, nil
	}
	if err := t.policy.Validate(); err != nil {
		return nil, err
	}
	tlsConfig := peerhttp3.PinnedTLS(t.host.pin)
	verify := tlsConfig.VerifyConnection
	tlsConfig.VerifyConnection = func(cs tls.ConnectionState) error {
		if err := verify(cs); err != nil {
			t.pinMismatch.Store(true)
			return err
		}
		return nil
	}
	tlsConfig.NextProtos = []string{http3.NextProtoH3}
	t.udp = &quic.Transport{Conn: t.engine.PacketConn()}
	udp, key := t.udp, t.host.nodeKey
	t.h3 = &http3.Transport{
		TLSClientConfig: tlsConfig,
		QUICConfig:      t.policy.QUICConfig(),
		// The gateway always asks for identity; this keeps the HTTP/3
		// client from asking for gzip and decoding it on its own.
		DisableCompression: true,
		Dial: func(ctx context.Context, _ string, conf *tls.Config, qc *quic.Config) (*quic.Conn, error) {
			ctx, cancel := context.WithTimeout(ctx, dialTimeout)
			defer cancel()
			c, err := udp.Dial(ctx, engine.Addr{Key: key}, conf, qc)
			if err != nil {
				if t.pinMismatch.Load() {
					return nil, &dialError{errPinMismatch}
				}
				return nil, &dialError{err}
			}
			if err := t.engine.TrackConnection(c); err != nil {
				return nil, &dialError{err}
			}
			return c, nil
		},
	}
	return t.h3, nil
}

// RoundTrip sends r over the direct path. r's URL host is only a name: the
// dial always goes to the transport's node key.
func (t *directTransport) RoundTrip(r *http.Request) (*http.Response, error) {
	h3, err := t.init()
	if err != nil {
		return nil, err
	}
	return h3.RoundTrip(r)
}

// close closes the transport's connections and its QUIC transport. It never
// closes the engine's packet connection.
func (t *directTransport) close() {
	t.mu.Lock()
	defer t.mu.Unlock()
	if t.closed {
		return
	}
	t.closed = true
	if t.h3 != nil {
		_ = t.h3.Close()
	}
	if t.udp != nil {
		_ = t.udp.Close()
	}
}

// classify maps a failed round trip to a Silo-Gateway-Error value.
//
// pin_mismatch: the server's certificate key is not tls_pin.
//
// path_not_ready: the direct path cannot carry the request now:
//   - the dial or the QUIC handshake failed or timed out (dialError), or the
//     engine refused the connection because the peer lease is gone,
//   - the QUIC connection died: idle timeout (the path stopped carrying
//     packets), stateless reset, version negotiation, a connection-level
//     transport error, or a connection close from either side (which
//     includes the engine closing it when the lease ended or the key
//     changed); http3 reports a close as an http3.Error that wraps the
//     quic.ApplicationError,
//   - the transport was closed under the request (the host or policy changed).
//
// upstream_failed: anything else, chiefly a request stream that failed on a
// connection that stays up (a stream reset or an HTTP/3 error on the stream).
//
// The caller decides upstream_timeout and stopping before it calls classify.
func classify(err error) string {
	switch {
	case err == nil:
		return gwUpstreamFailed
	case errors.Is(err, errStopping):
		return gwStopping
	case errors.Is(err, errPinMismatch):
		return gwPinMismatch
	case errors.Is(err, errPathNotReady), errors.Is(err, net.ErrClosed):
		return gwPathNotReady
	}
	if _, ok := errors.AsType[*dialError](err); ok {
		return gwPathNotReady
	}
	if _, ok := errors.AsType[*quic.HandshakeTimeoutError](err); ok {
		return gwPathNotReady
	}
	if _, ok := errors.AsType[*quic.IdleTimeoutError](err); ok {
		return gwPathNotReady
	}
	if _, ok := errors.AsType[*quic.StatelessResetError](err); ok {
		return gwPathNotReady
	}
	if _, ok := errors.AsType[*quic.VersionNegotiationError](err); ok {
		return gwPathNotReady
	}
	if _, ok := errors.AsType[*quic.TransportError](err); ok {
		return gwPathNotReady
	}
	if _, ok := errors.AsType[*quic.ApplicationError](err); ok {
		return gwPathNotReady
	}
	if strings.Contains(err.Error(), "no peer lease") {
		return gwPathNotReady
	}
	return gwUpstreamFailed
}

// upstream is what the gateway needs from the engine side. Tests replace it.
type upstream interface {
	// ready returns nil once the API host is a current peer with a confirmed
	// direct path, waiting at most readyWait for one; otherwise
	// errPathNotReady, errStopping or the context's error.
	ready(ctx context.Context) error
	// directNow reports a confirmed direct path at this moment.
	directNow() bool
	// roundTrip sends r to the API host.
	roundTrip(r *http.Request) (*http.Response, error)
}
