package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"crypto/tls"
	"encoding/json"
	"errors"
	"net"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/darthShadow/shunpike/coordination/protocol"
	"github.com/darthShadow/shunpike/engine"
)

// lineSink collects the events an emitter writes.
type lineSink struct {
	mu      sync.Mutex
	partial []byte
	raw     []string
	events  []map[string]any
	notify  chan struct{}
}

func newLineSink() *lineSink { return &lineSink{notify: make(chan struct{}, 1)} }

func (s *lineSink) Write(p []byte) (int, error) {
	s.mu.Lock()
	s.partial = append(s.partial, p...)
	for {
		i := bytes.IndexByte(s.partial, '\n')
		if i < 0 {
			break
		}
		line := string(s.partial[:i])
		s.partial = s.partial[i+1:]
		var m map[string]any
		_ = json.Unmarshal([]byte(line), &m)
		s.raw = append(s.raw, line)
		s.events = append(s.events, m)
	}
	s.mu.Unlock()
	select {
	case s.notify <- struct{}{}:
	default:
	}
	return len(p), nil
}

func (s *lineSink) count() int {
	s.mu.Lock()
	defer s.mu.Unlock()
	return len(s.events)
}

func (s *lineSink) wait(t *testing.T, from int, within time.Duration, what string, match func(map[string]any) bool) (map[string]any, int) {
	t.Helper()
	deadline := time.Now().Add(within)
	for {
		s.mu.Lock()
		for i := from; i < len(s.events); i++ {
			if match(s.events[i]) {
				ev := s.events[i]
				s.mu.Unlock()
				return ev, i
			}
		}
		s.mu.Unlock()
		left := time.Until(deadline)
		if left <= 0 {
			s.mu.Lock()
			t.Logf("events:\n%s", strings.Join(s.raw, "\n"))
			s.mu.Unlock()
			t.Fatalf("no %s within %v", what, within)
		}
		select {
		case <-s.notify:
		case <-time.After(min(left, 50*time.Millisecond)):
		}
	}
}

func isCoord(state string) func(map[string]any) bool {
	return func(m map[string]any) bool { return m["ev"] == "coordination" && m["state"] == state }
}

func randomKey[K ~[32]byte](t *testing.T) K {
	t.Helper()
	var k K
	if _, err := rand.Read(k[:]); err != nil {
		t.Fatal(err)
	}
	return k
}

type seenRequest struct {
	method string
	path   string
	query  url.Values
	header http.Header
	body   []byte
}

// fakeCoordination is a coordination service whose answers a test sets.
type fakeCoordination struct {
	t   *testing.T
	srv *httptest.Server

	mu       sync.Mutex
	status   int    // answer to every request when not 0
	retry    string // its Retry-After
	netmap   protocol.Netmap
	requests []seenRequest
	release  chan struct{} // closing it ends netmap holds
}

func newFakeCoordination(t *testing.T) *fakeCoordination {
	f := &fakeCoordination{t: t, release: make(chan struct{})}
	f.srv = httptest.NewUnstartedServer(http.HandlerFunc(f.serve))
	f.srv.EnableHTTP2 = true
	f.srv.StartTLS()
	t.Cleanup(func() {
		f.mu.Lock()
		select {
		case <-f.release:
		default:
			close(f.release)
		}
		f.mu.Unlock()
		f.srv.Close()
	})
	return f
}

func (f *fakeCoordination) tlsConfig() *tls.Config {
	return f.srv.Client().Transport.(*http.Transport).TLSClientConfig
}

func (f *fakeCoordination) base() *url.URL {
	u, _ := url.Parse(f.srv.URL + "/api/v2/direct-connections")
	return u
}

func (f *fakeCoordination) set(status int, retry string, nm *protocol.Netmap) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.status, f.retry = status, retry
	if nm != nil {
		f.netmap = *nm
	}
	close(f.release)
	f.release = make(chan struct{})
}

func (f *fakeCoordination) seen() []seenRequest {
	f.mu.Lock()
	defer f.mu.Unlock()
	return append([]seenRequest(nil), f.requests...)
}

func (f *fakeCoordination) serve(w http.ResponseWriter, r *http.Request) {
	var body bytes.Buffer
	_, _ = body.ReadFrom(r.Body)
	f.mu.Lock()
	f.requests = append(f.requests, seenRequest{r.Method, r.URL.Path, r.URL.Query(), r.Header.Clone(), body.Bytes()})
	f.mu.Unlock()
	// A long poll holds while the netmap still has the version it names, as
	// the server's does.
	if r.URL.Path == "/api/v2/direct-connections/netmap" && r.URL.Query().Get("version") != "" {
		for {
			f.mu.Lock()
			release, hold := f.release, f.status == 0 && f.netmap.Version == r.URL.Query().Get("version")
			f.mu.Unlock()
			if !hold {
				break
			}
			select {
			case <-release:
			case <-r.Context().Done():
				return
			}
		}
	}
	f.mu.Lock()
	status, retry, nm := f.status, f.retry, f.netmap
	f.mu.Unlock()
	if status != 0 {
		if retry != "" {
			w.Header().Set("Retry-After", retry)
		}
		w.WriteHeader(status)
		return
	}
	switch r.URL.Path {
	case "/api/v2/direct-connections/registration":
		if _, err := protocol.DecodeRegistration(bytes.NewReader(body.Bytes())); err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		w.WriteHeader(http.StatusNoContent)
	case "/api/v2/direct-connections/netmap":
		_ = json.NewEncoder(w).Encode(nm)
	default:
		w.WriteHeader(http.StatusNotFound)
	}
}

func testNetmap(hosts ...protocol.Host) protocol.Netmap {
	nm := protocol.Netmap{LeaseSeconds: 30, RefreshSeconds: 10, Hosts: hosts}
	if nm.Hosts == nil {
		nm.Hosts = []protocol.Host{}
	}
	nm.Version = protocol.NetmapVersion(nm)
	return nm
}

func testHost(t *testing.T, label string, key protocol.NodeKey) protocol.Host {
	return protocol.Host{Label: label, NodeKey: key, DiscoKey: randomKey[protocol.DiscoKey](t), Endpoints: []netip.AddrPort{netip.MustParseAddrPort("192.0.2.10:41641")}}
}

type coordRig struct {
	f      *fakeCoordination
	sink   *lineSink
	e      *engine.Engine
	c      *coordinator
	host   atomic.Pointer[protocol.NodeKey]
	hostNK protocol.NodeKey
}

func newCoordRig(t *testing.T) *coordRig {
	t.Helper()
	r := &coordRig{f: newFakeCoordination(t), sink: newLineSink()}
	r.hostNK = randomKey[protocol.NodeKey](t)
	r.host.Store(&r.hostNK)
	out := newEmitter(r.sink)
	e, err := engine.New(context.Background(), engine.Config{
		PrivateKey:    engine.NodePrivateFromBytes(randomKey[[32]byte](t)),
		StaticNetwork: true,
		// Without a dialer the engine would reach the region with its own
		// DERP client; these tests have no signaling.
		Signaling: &engine.Signaling{RegionID: 0, Dial: func(context.Context, string) (net.Conn, error) { return nil, errors.New("no signaling in this test") }},
	})
	if err != nil {
		t.Fatal(err)
	}
	r.e = e
	r.c = newCoordinator(r.f.base(), r.f.tlsConfig(), out, newLogSink(out), func() protocol.NodeKey { return *r.host.Load() })
	t.Cleanup(func() {
		r.c.stop()
		_ = e.Close()
	})
	return r
}

func TestCoordinationAppliesOnlyTheHost(t *testing.T) {
	r := newCoordRig(t)
	other := randomKey[protocol.NodeKey](t)
	nm := testNetmap(testHost(t, "api", r.hostNK), testHost(t, "other", other))
	r.f.set(0, "", &nm)
	r.c.setTicket("ticket-one", r.e)
	r.sink.wait(t, 0, 10*time.Second, "coordination ok", isCoord(coordOK))
	if !r.e.IsPeer(r.hostNK) {
		t.Fatal("the API host is not a peer")
	}
	if r.e.IsPeer(other) {
		t.Fatal("a host the app did not name became a peer")
	}
	// The long poll follows with the version.
	deadline := time.Now().Add(5 * time.Second)
	for {
		found := false
		for _, q := range r.f.seen() {
			if q.path == "/api/v2/direct-connections/netmap" && q.query.Get("version") == nm.Version {
				found = true
			}
		}
		if found {
			break
		}
		if time.Now().After(deadline) {
			t.Fatal("no netmap long poll with the version")
		}
		time.Sleep(20 * time.Millisecond)
	}
	for _, q := range r.f.seen() {
		for name := range q.header {
			switch name {
			case ticketHeader, "Content-Type", "Content-Length":
			default:
				t.Errorf("%s %s carried header %s", q.method, q.path, name)
			}
		}
		if q.header.Get(ticketHeader) != "ticket-one" {
			t.Errorf("%s %s without the ticket", q.method, q.path)
		}
		if q.path == "/api/v2/direct-connections/registration" {
			reg, err := protocol.DecodeRegistration(bytes.NewReader(q.body))
			if err != nil || reg.NodeKey != r.e.PublicKey() {
				t.Errorf("registration body: %v", err)
			}
		}
	}
	// A netmap that drops the host clears the peers and is a mismatch.
	from := r.sink.count()
	empty := testNetmap()
	r.f.set(0, "", &empty)
	deadline = time.Now().Add(5 * time.Second)
	for r.e.IsPeer(r.hostNK) {
		if time.Now().After(deadline) {
			t.Fatal("an empty netmap left the peer")
		}
		time.Sleep(20 * time.Millisecond)
	}
	r.sink.mu.Lock()
	later := append([]map[string]any(nil), r.sink.events[from:]...)
	r.sink.mu.Unlock()
	for _, ev := range later {
		if ev["ev"] == "coordination" {
			t.Fatalf("an empty netmap reported %v", ev)
		}
	}
}

func TestCoordinationRetryAfterAndWake(t *testing.T) {
	r := newCoordRig(t)
	nm := testNetmap(testHost(t, "api", r.hostNK))
	r.f.set(http.StatusServiceUnavailable, "5", &nm)
	r.c.setTicket("ticket-one", r.e)
	ev, i := r.sink.wait(t, 0, 10*time.Second, "coordination retrying", isCoord(coordRetrying))
	if ev["status"] != float64(503) || ev["retry_after_ms"] != float64(5000) {
		t.Fatalf("retrying event %v, want status 503 and retry_after_ms 5000", ev)
	}
	// A new ticket makes the waiting loop ask again at once.
	r.f.set(0, "", nil)
	start := time.Now()
	r.c.setTicket("ticket-two", r.e)
	r.sink.wait(t, i+1, 2*time.Second, "coordination ok", isCoord(coordOK))
	if d := time.Since(start); d > 2*time.Second {
		t.Fatalf("a new ticket took %v to wake the loop", d)
	}
	seen := r.f.seen()
	if last := seen[len(seen)-1]; last.header.Get(ticketHeader) != "ticket-two" {
		t.Fatal("the loop did not send the new ticket")
	}
}

func TestCoordinationBackoff(t *testing.T) {
	r := newCoordRig(t)
	r.f.set(http.StatusInternalServerError, "", nil)
	r.c.setTicket("ticket-one", r.e)
	ev, i := r.sink.wait(t, 0, 10*time.Second, "first retry", isCoord(coordRetrying))
	if ev["status"] != float64(500) || ev["retry_after_ms"] != float64(1000) {
		t.Fatalf("first retry %v", ev)
	}
	ev, _ = r.sink.wait(t, i+1, 5*time.Second, "second retry", isCoord(coordRetrying))
	if ev["retry_after_ms"] != float64(2000) {
		t.Fatalf("second retry %v, want 2000 ms", ev)
	}
	// A request that gets no answer reports no status.
	r.f.srv.CloseClientConnections()
	r.f.srv.Close()
	ev, _ = r.sink.wait(t, 0, 15*time.Second, "retry without status", func(m map[string]any) bool {
		return m["ev"] == "coordination" && m["state"] == coordRetrying && m["status"] == nil
	})
	_ = ev
}

// A failure after a run that reached ok is the first of a new series: it waits
// one second again, however many failures came before that run.
func TestCoordinationBackoffStartsOverAfterOK(t *testing.T) {
	r := newCoordRig(t)
	nm := testNetmap(testHost(t, "api", r.hostNK))
	r.f.set(http.StatusInternalServerError, "", &nm)
	r.c.setTicket("ticket-one", r.e)
	_, i := r.sink.wait(t, 0, 10*time.Second, "first retry", isCoord(coordRetrying))
	ev, i := r.sink.wait(t, i+1, 5*time.Second, "second retry", isCoord(coordRetrying))
	if ev["retry_after_ms"] != float64(2000) {
		t.Fatalf("second retry %v, want 2000 ms", ev)
	}
	r.f.set(0, "", nil)
	_, i = r.sink.wait(t, i+1, 10*time.Second, "coordination ok", isCoord(coordOK))
	// Ending the long poll with a 500 fails the healthy run.
	r.f.set(http.StatusInternalServerError, "", nil)
	ev, _ = r.sink.wait(t, i+1, 10*time.Second, "retry after ok", isCoord(coordRetrying))
	if ev["status"] != float64(500) || ev["retry_after_ms"] != float64(1000) {
		t.Fatalf("first retry after ok %v, want status 500 and retry_after_ms 1000", ev)
	}
}

func TestCoordinationRejected(t *testing.T) {
	r := newCoordRig(t)
	nm := testNetmap(testHost(t, "api", r.hostNK))
	r.f.set(0, "", &nm)
	r.c.setTicket("ticket-one", r.e)
	_, i := r.sink.wait(t, 0, 10*time.Second, "coordination ok", isCoord(coordOK))
	// The held long poll is answered 401.
	r.f.set(http.StatusUnauthorized, "", nil)
	ev, _ := r.sink.wait(t, i+1, 10*time.Second, "coordination rejected", isCoord(coordRejected))
	if ev["status"] != float64(401) || ev["retry_after_ms"] != nil {
		t.Fatalf("rejected event %v", ev)
	}
	if !r.e.IsPeer(r.hostNK) {
		t.Fatal("a rejected ticket tore down the peer")
	}
	// No request until a new ticket.
	n := len(r.f.seen())
	time.Sleep(2500 * time.Millisecond)
	if got := len(r.f.seen()); got != n {
		t.Fatalf("%d requests after rejected without a new ticket", got-n)
	}
	r.f.set(0, "", nil)
	r.c.setTicket("ticket-two", r.e)
	r.sink.wait(t, i+1, 3*time.Second, "coordination ok again", isCoord(coordOK))
	if q := r.f.seen()[n]; q.header.Get(ticketHeader) != "ticket-two" {
		t.Fatal("the request after rejected did not carry the new ticket")
	}
	// 403 is rejected too.
	r.f.set(http.StatusForbidden, "", nil)
	ev, _ = r.sink.wait(t, i+3, 10*time.Second, "rejected 403", func(m map[string]any) bool {
		return m["ev"] == "coordination" && m["state"] == coordRejected && m["status"] == float64(403)
	})
}

func TestCoordinationHostMismatch(t *testing.T) {
	r := newCoordRig(t)
	other := randomKey[protocol.NodeKey](t)
	nm := testNetmap(testHost(t, "api", other))
	r.f.set(0, "", &nm)
	r.c.setTicket("ticket-one", r.e)
	ev, i := r.sink.wait(t, 0, 10*time.Second, "host_mismatch", isCoord(coordHostMismatch))
	if ev["retry_after_ms"] != float64(1000) {
		t.Fatalf("host_mismatch event %v", ev)
	}
	if r.e.IsPeer(other) {
		t.Fatal("the wrong host became a peer")
	}
	// The app names the new host: the loop asks again at once.
	r.host.Store(&other)
	r.c.hostChanged()
	_, i = r.sink.wait(t, i+1, 2*time.Second, "coordination ok", isCoord(coordOK))
	if !r.e.IsPeer(other) {
		t.Fatal("the named host is not a peer")
	}

	// A netmap that names regions is refused whole.
	withRegions := testNetmap(testHost(t, "api", other))
	withRegions.Regions = []protocol.Region{{ID: 0, Code: "elsewhere", URL: "https://signal.invalid/signal"}}
	withRegions.Version = protocol.NetmapVersion(withRegions)
	r.f.set(0, "", &withRegions)
	r.sink.wait(t, i+1, 10*time.Second, "host_mismatch for regions", isCoord(coordHostMismatch))
}
