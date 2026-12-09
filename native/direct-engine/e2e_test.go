//go:build windows

package main

import (
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/base64"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"math/big"
	"net"
	"net/http"
	"net/http/httptest"
	"slices"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/coder/websocket"
	"github.com/tailscale/wireguard-go/ipc/namedpipe"
	"tailscale.com/net/stun/stuntest"
	"tailscale.com/net/wsconn"
	"tailscale.com/types/key"

	"github.com/darthShadow/shunpike/coordination/protocol"
	"github.com/darthShadow/shunpike/coordination/server"
	"github.com/darthShadow/shunpike/coordination/signaling"
	"github.com/darthShadow/shunpike/engine"
	"github.com/darthShadow/shunpike/engine/peerhttp3"
)

var throughput = flag.Bool("throughput", false, "measure gateway throughput for a 512 MB body")

const coordPath = "/api/v2/direct-connections"

// Lab timings, short enough for a test: the refresh stays within a third of
// the lease and the hold is short, so a refused ticket shows within seconds.
const (
	labLease   = 10 * time.Second
	labRefresh = 3 * time.Second
	labHold    = time.Second
)

// synthetic is a deterministic body of a given size that is never held in
// memory: byte i is a mix of i.
type synthetic struct {
	size int64
	off  int64
}

func synthByte(i int64) byte { return byte(i*2654435761>>13) ^ byte(i>>20) }

func (s *synthetic) Read(p []byte) (int, error) {
	if s.off >= s.size {
		return 0, io.EOF
	}
	n := int64(len(p))
	if n > s.size-s.off {
		n = s.size - s.off
	}
	for i := range n {
		p[i] = synthByte(s.off + i)
	}
	s.off += n
	return int(n), nil
}

func (s *synthetic) Seek(off int64, whence int) (int64, error) {
	switch whence {
	case io.SeekStart:
	case io.SeekCurrent:
		off += s.off
	case io.SeekEnd:
		off += s.size
	}
	if off < 0 {
		return 0, errors.New("negative offset")
	}
	s.off = off
	return off, nil
}

// checkSynthetic reads r to its end and checks it equals bytes [from, from+n).
func checkSynthetic(r io.Reader, from, n int64) error {
	buf := make([]byte, 1<<20)
	var got int64
	for {
		k, err := r.Read(buf)
		for i := range k {
			if buf[i] != synthByte(from+got+int64(i)) {
				return fmt.Errorf("byte %d differs", from+got+int64(i))
			}
		}
		got += int64(k)
		if errors.Is(err, io.EOF) {
			break
		}
		if err != nil {
			return fmt.Errorf("after %d bytes: %w", got, err)
		}
	}
	if got != n {
		return fmt.Errorf("read %d bytes, want %d", got, n)
	}
	return nil
}

type loggedRequest struct {
	method, path string
	header       http.Header
	status       int
}

// lab is a Silo-like server on loopback: a coordination service over HTTPS
// with a ticket check in front of its routes, and an API host engine that
// serves HTTP/3 over the direct path.
type lab struct {
	t      *testing.T
	ctx    context.Context
	ts     *httptest.Server
	trust  *tls.Config
	stun   string
	srv    *server.Server
	dir    *server.Directory
	region *signaling.Region

	host    *engine.Engine
	hostPin string
	served  atomic.Int64

	mu      sync.Mutex
	tickets map[string]server.Principal
	log     []loggedRequest
}

func newLab(t *testing.T) *lab {
	t.Helper()
	ctx, cancel := context.WithCancel(context.Background())
	t.Cleanup(cancel)
	l := &lab{t: t, ctx: ctx, tickets: map[string]server.Principal{}}
	stunAddr, closeSTUN := stuntest.Serve(t)
	t.Cleanup(closeSTUN)
	l.stun = stunAddr.String()

	store := server.NewMemoryStore()
	srv, err := server.New(server.Options{Store: store, LeaseDuration: labLease, RefreshInterval: labRefresh, HoldTimeout: labHold, ReconcileInterval: time.Second})
	if err != nil {
		t.Fatal(err)
	}
	l.srv = srv
	l.dir = server.NewDirectory(store, server.DirectoryOptions{RefreshInterval: time.Second})
	if l.region, err = signaling.NewRegion(signaling.RegionOptions{Server: srv, Directory: l.dir}); err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { _ = l.region.Close() })
	go func() { _ = srv.Run(ctx) }()
	go func() { _ = l.dir.Run(ctx) }()

	mux := http.NewServeMux()
	mux.HandleFunc("POST "+coordPath+"/registration", l.registration)
	mux.HandleFunc("GET "+coordPath+"/netmap", l.netmap)
	mux.HandleFunc("GET "+coordPath+"/signal", l.signal)
	l.ts = httptest.NewUnstartedServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		sw := &statusWriter{ResponseWriter: w, status: http.StatusOK}
		mux.ServeHTTP(sw, r)
		l.mu.Lock()
		l.log = append(l.log, loggedRequest{r.Method, r.URL.Path, r.Header.Clone(), sw.status})
		l.mu.Unlock()
	}))
	l.ts.Config.ErrorLog = nil
	l.ts.StartTLS()
	t.Cleanup(l.ts.Close)
	pool := x509.NewCertPool()
	pool.AddCert(l.ts.Certificate())
	l.trust = &tls.Config{RootCAs: pool, MinVersion: tls.VersionTLS12}
	l.startHost()
	return l
}

type statusWriter struct {
	http.ResponseWriter
	status int
}

func (w *statusWriter) WriteHeader(code int) { w.status = code; w.ResponseWriter.WriteHeader(code) }

// Hijack lets the WebSocket upgrade through the status recorder.
func (w *statusWriter) Unwrap() http.ResponseWriter { return w.ResponseWriter }

func (l *lab) coordinationURL() string { return l.ts.URL + coordPath }

// principal is the ticket check: an unknown ticket is 401.
func (l *lab) principal(w http.ResponseWriter, r *http.Request) (server.Principal, bool) {
	l.mu.Lock()
	p, ok := l.tickets[r.Header.Get(ticketHeader)]
	l.mu.Unlock()
	if !ok {
		http.Error(w, "invalid_token", http.StatusUnauthorized)
		return p, false
	}
	p.Expires = time.Now().Add(time.Hour)
	return p, true
}

func fail(w http.ResponseWriter, err error) {
	switch {
	case errors.Is(err, server.ErrUnauthorized):
		http.Error(w, "unauthorized", http.StatusUnauthorized)
	case errors.Is(err, protocol.ErrInvalid):
		http.Error(w, "invalid", http.StatusUnprocessableEntity)
	case errors.Is(err, context.Canceled):
	default:
		w.Header().Set("Retry-After", "5")
		http.Error(w, "unavailable", http.StatusServiceUnavailable)
	}
}

func (l *lab) registration(w http.ResponseWriter, r *http.Request) {
	p, ok := l.principal(w, r)
	if !ok {
		return
	}
	reg, err := protocol.DecodeRegistration(r.Body)
	if err != nil {
		fail(w, err)
		return
	}
	if err := l.srv.Register(r.Context(), p, reg); err != nil {
		fail(w, err)
		return
	}
	w.WriteHeader(http.StatusNoContent)
}

func (l *lab) netmap(w http.ResponseWriter, r *http.Request) {
	p, ok := l.principal(w, r)
	if !ok {
		return
	}
	m, err := l.srv.Netmap(r.Context(), p, r.URL.Query().Get("version"))
	if err != nil {
		fail(w, err)
		return
	}
	w.Header().Set("Content-Type", "application/json")
	_ = json.NewEncoder(w).Encode(m)
}

type socketConn struct {
	net.Conn
	socket *websocket.Conn
}

func (c *socketConn) Close() error { return c.socket.CloseNow() }

func (l *lab) signal(w http.ResponseWriter, r *http.Request) {
	p, ok := l.principal(w, r)
	if !ok {
		return
	}
	if _, err := l.srv.Authorize(r.Context(), p); err != nil {
		fail(w, err)
		return
	}
	socket, err := websocket.Accept(w, r, &websocket.AcceptOptions{Subprotocols: []string{"derp"}})
	if err != nil {
		return
	}
	defer func() { _ = socket.CloseNow() }()
	conn := &socketConn{Conn: wsconn.NetConn(r.Context(), socket, websocket.MessageBinary, r.RemoteAddr), socket: socket}
	_ = l.region.Serve(r.Context(), conn, p)
}

// issue makes a ticket for the device with node key k.
func (l *lab) issue(k protocol.NodeKey) string {
	b := make([]byte, 24)
	_, _ = rand.Read(b)
	tk := "tkt." + base64.RawURLEncoding.EncodeToString(b)
	l.mu.Lock()
	l.tickets[tk] = server.Principal{Ref: server.DeviceRef{Account: "account", Device: "desktop"}, NodeKey: k}
	l.mu.Unlock()
	return tk
}

func (l *lab) revokeAll() {
	l.mu.Lock()
	clear(l.tickets)
	l.mu.Unlock()
}

func (l *lab) enroll(k protocol.NodeKey) {
	l.t.Helper()
	if _, err := l.srv.Enroll(l.ctx, server.DeviceRef{Account: "account", Device: "desktop"}, k, nil, time.Now().Add(time.Hour)); err != nil {
		l.t.Fatal(err)
	}
}

func (l *lab) requests() []loggedRequest {
	l.mu.Lock()
	defer l.mu.Unlock()
	return slices.Clone(l.log)
}

func hostTLS(t *testing.T) (*tls.Config, string) {
	t.Helper()
	k, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	tmpl := &x509.Certificate{SerialNumber: big.NewInt(1), DNSNames: []string{"api.invalid"}, NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(time.Hour), KeyUsage: x509.KeyUsageDigitalSignature, ExtKeyUsage: []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth}}
	der, err := x509.CreateCertificate(rand.Reader, tmpl, tmpl, &k.PublicKey, k)
	if err != nil {
		t.Fatal(err)
	}
	cert, _ := x509.ParseCertificate(der)
	sum := sha256.Sum256(cert.RawSubjectPublicKeyInfo)
	return &tls.Config{MinVersion: tls.VersionTLS13, Certificates: []tls.Certificate{{Certificate: [][]byte{der}, PrivateKey: k}}}, base64.StdEncoding.EncodeToString(sum[:])
}

// startHost runs the API host as the server does: its entry and
// confirmations are published to the store, the directory's devices are its
// peers, and peerhttp3 serves HTTP/3 over its packet connection.
func (l *lab) startHost() {
	t := l.t
	ctx, cancel := context.WithCancel(l.ctx)
	ready := make(chan struct{})
	priv := engine.NodePrivateFromBytes(key.NewNode().Raw32())
	e, err := engine.New(ctx, engine.Config{
		PrivateKey:    priv,
		StaticNetwork: true,
		STUNServers:   []string{l.stun},
		Signaling: &engine.Signaling{RegionID: 0, Dial: func(c context.Context, _ string) (net.Conn, error) {
			select {
			case <-ready:
			case <-c.Done():
				return nil, c.Err()
			}
			return l.region.DialLocal(ctx)
		}},
	})
	if err != nil {
		cancel()
		t.Fatal(err)
	}
	l.host = e
	done := make(chan struct{})
	go func() {
		defer close(done)
		l.hostLoop(ctx, e, ready)
	}()
	tc, pin := hostTLS(t)
	l.hostPin = pin
	h3 := peerhttp3.NewServer(e, tc, peerhttp3.DefaultServerPolicy(), http.HandlerFunc(l.media))
	served := make(chan error, 1)
	go func() { served <- h3.Serve(e.PacketConn()) }()
	t.Cleanup(func() {
		_ = h3.Close()
		cancel()
		<-done
		_ = e.Close()
		<-served
	})
}

func (l *lab) hostLoop(ctx context.Context, e *engine.Engine, ready chan struct{}) {
	confirmed := map[protocol.NodeKey]bool{}
	publish := func() {
		reg, err := e.Registration()
		if err != nil {
			return
		}
		_ = l.srv.PutHost(ctx, server.HostEntry{Label: "api", NodeKey: e.PublicKey(), DiscoKey: e.DiscoKey(), Endpoints: reg.Endpoints})
		live := map[protocol.NodeKey]bool{}
		for _, c := range reg.Confirmations {
			_ = l.srv.SetConfirmation(ctx, "api", c)
			live[c.Peer] = true
		}
		for k := range confirmed {
			if !live[k] {
				_ = l.srv.ClearConfirmation(ctx, "api", k)
			}
		}
		confirmed = live
	}
	feed := func() {
		var peers []engine.Peer
		for _, p := range l.dir.Devices() {
			peers = append(peers, engine.Peer{NodeKey: p.NodeKey, DiscoKey: p.DiscoKey, Endpoints: p.Endpoints, HomeRegion: 0, Expires: p.Expires})
		}
		_ = e.SetPeers(peers)
	}
	publish()
	close(ready)
	tick := time.NewTicker(time.Second)
	defer tick.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-e.RegistrationChanged():
			publish()
		case <-l.dir.Changed():
			feed()
		case <-tick.C:
			publish()
			feed()
		}
	}
}

// media serves /media/<size> as a synthetic body with Range support.
func (l *lab) media(w http.ResponseWriter, r *http.Request) {
	l.served.Add(1)
	if r.Header.Get(tokenHeader) != "" || r.Header.Get("Cookie") != "" {
		http.Error(w, "gateway leaked a header", http.StatusTeapot)
		return
	}
	if r.URL.Path == "/misdirected" {
		w.WriteHeader(http.StatusMisdirectedRequest)
		return
	}
	size, err := strconv.ParseInt(strings.TrimPrefix(r.URL.Path, "/api/v2/stream/"), 10, 64)
	if err != nil {
		http.NotFound(w, r)
		return
	}
	w.Header().Set("X-Seen-Accept-Encoding", r.Header.Get("Accept-Encoding"))
	w.Header().Set("X-Seen-Authority", r.Host)
	http.ServeContent(w, r, "media.bin", time.Unix(0, 0), &synthetic{size: size})
}

func (l *lab) startHelper(t *testing.T, policy map[string]any) (*harness, startMsg) {
	t.Helper()
	h := newHarness(t, options{coordTLS: l.trust})
	s := validStart(t)
	s.CoordinationURL = l.coordinationURL()
	s.Authority = "media.silo.test:8443"
	s.Host = map[string]any{"node_key": l.host.PublicKey().String(), "tls_pin": l.hostPin}
	s.STUNServers = []string{l.stun}
	s.Policy = policy
	h.send(s)
	return h, s
}

// gatewayClient is the app's side of the gateway: HTTP/1.1 over the pipe.
type gatewayClient struct {
	token string
	c     *http.Client
}

func newGatewayClient(s startMsg) *gatewayClient {
	path := pipePath(s.GatewayPipe)
	tr := &http.Transport{
		DisableCompression: true,
		Proxy:              nil,
		DialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
			return namedpipe.DialContext(ctx, path)
		},
	}
	return &gatewayClient{token: s.GatewayToken, c: &http.Client{Transport: tr, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}}
}

func (g *gatewayClient) get(t *testing.T, path string, header http.Header) *http.Response {
	t.Helper()
	req, err := http.NewRequest(http.MethodGet, "http://gateway"+path, nil)
	if err != nil {
		t.Fatal(err)
	}
	for k, v := range header {
		req.Header[k] = v
	}
	req.Header.Set(tokenHeader, g.token)
	res, err := g.c.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	return res
}

// getUntil asks until the gateway answers as want says. An update has no acknowledgement, so a request sent
// right after one can still be answered by the transport the update replaces.
func (g *gatewayClient) getUntil(t *testing.T, path, what string, bound time.Duration, want func(*http.Response) bool) *http.Response {
	t.Helper()
	deadline := time.Now().Add(bound)
	for {
		res := g.get(t, path, nil)
		if want(res) {
			return res
		}
		status, code := res.StatusCode, res.Header.Get(errorHeader)
		res.Body.Close()
		if time.Now().After(deadline) {
			t.Fatalf("%s: still %d %q after %v", what, status, code, bound)
		}
		time.Sleep(10 * time.Millisecond)
	}
}

func expectGatewayError(t *testing.T, res *http.Response, code, what string) {
	t.Helper()
	defer res.Body.Close()
	if res.StatusCode != http.StatusBadGateway || res.Header.Get(errorHeader) != code {
		t.Fatalf("%s: %d %q, want 502 %s", what, res.StatusCode, res.Header.Get(errorHeader), code)
	}
}

func isPath(state string) func(map[string]any) bool {
	return func(m map[string]any) bool { return m["ev"] == "path" && m["state"] == state }
}

func noEventSince(t *testing.T, h *harness, from int, match func(map[string]any) bool) bool {
	t.Helper()
	h.mu.Lock()
	defer h.mu.Unlock()
	for i := from; i < len(h.events); i++ {
		if match(h.events[i]) {
			return false
		}
	}
	return true
}

func TestEndToEnd(t *testing.T) {
	l := newLab(t)
	h, s := l.startHelper(t, map[string]any{"receive_window_mib": 4, "ack_decimation": true})
	started, _ := h.wait(0, 15*time.Second, "started", isEv("started"))
	var nk protocol.NodeKey
	if err := nk.UnmarshalText([]byte(started["node_key"].(string))); err != nil {
		t.Fatal(err)
	}
	if _, ok := started["gateway_port"]; ok {
		t.Fatal("started carries gateway_port")
	}
	udpPort := int(started["udp_port"].(float64))
	gw := newGatewayClient(s)
	h.send(map[string]any{"op": "ping", "id": "e2e"})
	h.wait(0, 5*time.Second, "pong", func(m map[string]any) bool { return m["ev"] == "pong" && m["id"] == "e2e" })
	h.wait(0, 5*time.Second, "path none", isPath(pathNone))

	// Before any ticket there is no coordination and no path: the gateway
	// answers path_not_ready after its three-second wait, not a handshake
	// timeout.
	start := time.Now()
	expectGatewayError(t, gw.get(t, "/api/v2/stream/100", nil), gwPathNotReady, "before a ticket")
	if d := time.Since(start); d > readyWait+2*time.Second {
		t.Fatalf("path_not_ready took %v", d)
	}
	if n := len(l.requests()); n != 0 {
		t.Fatalf("%d coordination requests before the first ticket", n)
	}

	// The app enrolls with the reported key. A wrong ticket is rejected.
	l.enroll(nk)
	from := h.count()
	h.send(map[string]any{"op": "ticket", "ticket": "tkt.wrong"})
	ev, _ := h.wait(from, 15*time.Second, "coordination rejected", isCoord(coordRejected))
	if ev["status"] != float64(401) || ev["retry_after_ms"] != nil {
		t.Fatalf("rejection event %v", ev)
	}
	// A later ticket recovers at once.
	good := l.issue(nk)
	from = h.count()
	h.send(map[string]any{"op": "ticket", "ticket": good})
	h.wait(from, 5*time.Second, "coordination ok", isCoord(coordOK))
	h.wait(from, 30*time.Second, "path direct", isPath(pathDirect))

	// A Range request through the gateway returns the right bytes, sent with
	// the saved base URL's authority.
	res := gw.get(t, "/api/v2/stream/1048576?x=1", http.Header{"Range": {"bytes=1000-200999"}, "X-Silo-Secret": {"secretheader"}})
	if res.StatusCode != http.StatusPartialContent || res.ContentLength != 200000 || res.Header.Get("Content-Range") != "bytes 1000-200999/1048576" {
		t.Fatalf("range: %d len %d %q", res.StatusCode, res.ContentLength, res.Header.Get("Content-Range"))
	}
	if err := checkSynthetic(res.Body, 1000, 200000); err != nil {
		t.Fatal(err)
	}
	res.Body.Close()
	if got := res.Header.Get("X-Seen-Authority"); got != s.Authority {
		t.Fatalf("upstream authority %q, want %q", got, s.Authority)
	}
	res = gw.get(t, "/api/v2/stream/100?token=secretquery", http.Header{"Accept-Encoding": {"gzip"}})
	if res.StatusCode != 200 || res.Header.Get("X-Seen-Accept-Encoding") != "identity" {
		t.Fatalf("AE: %d %q", res.StatusCode, res.Header.Get("X-Seen-Accept-Encoding"))
	}
	res.Body.Close()

	// A body six times the 4 MiB receive window streams completely.
	const big = 24 << 20
	res = gw.get(t, "/api/v2/stream/"+strconv.Itoa(big), nil)
	if res.StatusCode != 200 || res.ContentLength != big {
		t.Fatalf("large body: %d len %d", res.StatusCode, res.ContentLength)
	}
	if err := checkSynthetic(res.Body, 0, big); err != nil {
		t.Fatal(err)
	}
	res.Body.Close()

	// 421 passes through.
	res = gw.get(t, "/misdirected", nil)
	if res.StatusCode != http.StatusMisdirectedRequest {
		t.Fatalf("421 answered %d", res.StatusCode)
	}
	res.Body.Close()

	// A changed policy replaces the transport and closes its connections at
	// once: a response in progress ends truncated.
	res = gw.get(t, "/api/v2/stream/"+strconv.Itoa(256<<20), nil)
	if _, err := io.CopyN(io.Discard, res.Body, 1<<20); err != nil {
		t.Fatal(err)
	}
	h.send(map[string]any{"op": "update", "policy": map[string]any{"receive_window_mib": 8}})
	cut := make(chan error, 1)
	go func() { _, err := io.Copy(io.Discard, res.Body); cut <- err }()
	select {
	case err := <-cut:
		if err == nil {
			t.Fatal("a response on the replaced transport completed")
		}
	case <-time.After(10 * time.Second):
		t.Fatal("the replaced transport's connection stayed open")
	}
	res.Body.Close()

	// A wrong pin fails the handshake: pin_mismatch, at once.
	from = h.count()
	h.send(map[string]any{"op": "update", "host": map[string]any{"node_key": l.host.PublicKey().String(), "tls_pin": testPin}})
	start = time.Now()
	expectGatewayError(t, gw.getUntil(t, "/api/v2/stream/100", "wrong pin", 2*time.Second, func(r *http.Response) bool {
		return r.StatusCode == http.StatusBadGateway && r.Header.Get(errorHeader) == gwPinMismatch
	}), gwPinMismatch, "wrong pin")
	if d := time.Since(start); d > 2*time.Second {
		t.Fatalf("pin_mismatch took %v", d)
	}
	t.Logf("wrong pin answered pin_mismatch after %v", time.Since(start).Round(time.Millisecond))
	h.send(map[string]any{"op": "update", "host": map[string]any{"node_key": l.host.PublicKey().String(), "tls_pin": l.hostPin}})
	start = time.Now()
	res = gw.getUntil(t, "/api/v2/stream/4096", "after restoring the pin", 5*time.Second, func(r *http.Response) bool { return r.StatusCode == 200 })
	t.Logf("restored pin answered 200 after %v", time.Since(start).Round(time.Millisecond))
	res.Body.Close()

	// A host key that is not the netmap's host: host_mismatch, no peer.
	other := otherNodeKey(t)
	h.send(map[string]any{"op": "update", "host": map[string]any{"node_key": other, "tls_pin": l.hostPin}})
	h.wait(from, 15*time.Second, "host_mismatch", isCoord(coordHostMismatch))
	expectGatewayError(t, gw.get(t, "/api/v2/stream/100", nil), gwPathNotReady, "mismatched host")
	mark := h.count()
	h.send(map[string]any{"op": "update", "host": map[string]any{"node_key": l.host.PublicKey().String(), "tls_pin": l.hostPin}})
	h.wait(mark, 5*time.Second, "coordination ok after the host update", isCoord(coordOK))
	h.wait(from, 30*time.Second, "path direct", isPath(pathDirect))
	res = gw.get(t, "/api/v2/stream/4096", nil)
	if res.StatusCode != 200 {
		t.Fatalf("after restoring the host: %d %q", res.StatusCode, res.Header.Get(errorHeader))
	}
	res.Body.Close()
	for i := from; i < h.count(); i++ {
		h.mu.Lock()
		e := h.events[i]
		h.mu.Unlock()
		if e["ev"] == "error" {
			t.Fatalf("update answered %v", e)
		}
	}

	// The server stops accepting the ticket: the next netmap is refused and
	// the helper reports rejected, but leaves the peer to its lease.
	l.revokeAll()
	from = h.count()
	ev, i := h.wait(from, 20*time.Second, "coordination rejected", isCoord(coordRejected))
	if ev["status"] != float64(401) {
		t.Fatalf("background rejection %v", ev)
	}
	res = gw.get(t, "/api/v2/stream/100", nil)
	if res.StatusCode != 200 {
		t.Fatalf("right after rejection, within the lease: %d %q", res.StatusCode, res.Header.Get(errorHeader))
	}
	res.Body.Close()
	if !noEventSince(t, h, i, isPath(pathNone)) {
		t.Fatal("the rejection tore down the path")
	}
	asked := len(l.requests())
	h.wait(i, labLease+10*time.Second, "path none at the end of the lease", isPath(pathNone))
	for _, r := range l.requests()[asked:] {
		if r.path != coordPath+"/signal" {
			t.Fatalf("coordination asked again without a new ticket: %s %s", r.method, r.path)
		}
	}
	expectGatewayError(t, gw.get(t, "/api/v2/stream/100", nil), gwPathNotReady, "after the lease ended")
	// The app enrolls again and sends a new ticket.
	good = l.issue(nk)
	from = h.count()
	h.send(map[string]any{"op": "ticket", "ticket": good})
	h.wait(from, 5*time.Second, "coordination ok", isCoord(coordOK))
	h.wait(from, 30*time.Second, "path direct", isPath(pathDirect))
	res = gw.get(t, "/api/v2/stream/65536", http.Header{"Range": {"bytes=100-"}})
	if res.StatusCode != http.StatusPartialContent {
		t.Fatalf("after recovery: %d", res.StatusCode)
	}
	if err := checkSynthetic(res.Body, 100, 65436); err != nil {
		t.Fatal(err)
	}
	res.Body.Close()

	// Every coordination request carried the ticket and no header of the
	// helper's own beyond what the HTTP and WebSocket transports set.
	for _, r := range l.requests() {
		for k := range r.header {
			switch {
			case k == ticketHeader:
			case k == "Content-Type" && r.path == coordPath+"/registration":
			// The engine's WebSocket dialer uses a default transport, which
			// offers gzip; the handshake answer has no body.
			case k == "Accept-Encoding" && r.path == coordPath+"/signal":
			case slices.Contains([]string{"Content-Length", "Upgrade", "Connection"}, k):
			case strings.HasPrefix(k, "Sec-Websocket-"):
			default:
				t.Fatalf("%s %s carried header %s", r.method, r.path, k)
			}
		}
		if !strings.HasPrefix(r.path, coordPath+"/") {
			t.Fatalf("request to %s outside the coordination URL", r.path)
		}
	}

	// No secret, path, query or request header reached the output.
	out := h.all()
	for _, secret := range []string{s.NodePrivateKey, s.GatewayToken, good, "tkt.wrong", "secretquery", "secretheader", "/api/v2/stream/"} {
		if strings.Contains(out, secret) {
			t.Fatalf("%q appeared in the helper's output", secret)
		}
	}

	// Closing the input stops the helper and releases its port and pipe.
	gw.c.CloseIdleConnections()
	_ = h.in.Close()
	h.wait(0, 20*time.Second, "stopped", func(m map[string]any) bool { return m["ev"] == "stopped" && m["reason"] == "input_closed" })
	select {
	case code := <-h.exit:
		h.exit <- code
		if code != 0 {
			t.Fatalf("exit code %d", code)
		}
	case <-time.After(20 * time.Second):
		t.Fatal("helper did not exit")
	}
	for _, network := range []string{"udp4", "udp6"} {
		c, err := net.ListenPacket(network, ":"+strconv.Itoa(udpPort))
		if err != nil {
			t.Fatalf("UDP port %d still held (%s): %v", udpPort, network, err)
		}
		_ = c.Close()
	}
	pl, err := listenPipe(s.GatewayPipe)
	if err != nil {
		t.Fatalf("gateway pipe still held: %v", err)
	}
	_ = pl.Close()
}

func TestThroughput(t *testing.T) {
	if !*throughput {
		t.Skip("run with -throughput to measure")
	}
	l := newLab(t)
	h, s := l.startHelper(t, nil)
	started, _ := h.wait(0, 15*time.Second, "started", isEv("started"))
	var nk protocol.NodeKey
	if err := nk.UnmarshalText([]byte(started["node_key"].(string))); err != nil {
		t.Fatal(err)
	}
	l.enroll(nk)
	h.send(map[string]any{"op": "ticket", "ticket": l.issue(nk)})
	h.wait(0, 30*time.Second, "path direct", isPath(pathDirect))
	gw := newGatewayClient(s)
	const size = 512 << 20
	for run := range 2 {
		start := time.Now()
		res := gw.get(t, "/api/v2/stream/"+strconv.Itoa(size), nil)
		n, err := io.Copy(io.Discard, res.Body)
		res.Body.Close()
		elapsed := time.Since(start)
		if err != nil || n != size {
			t.Fatalf("read %d bytes: %v", n, err)
		}
		t.Logf("run %d: %d bytes in %v: %.1f MB/s (%.1f MiB/s)", run+1, n, elapsed.Round(time.Millisecond), float64(n)/elapsed.Seconds()/1e6, float64(n)/elapsed.Seconds()/(1<<20))
	}
}
