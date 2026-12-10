package main

import (
	"bufio"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"io"
	"log"
	"os"
	"runtime/debug"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/darthShadow/shunpike/coordination/protocol"
	"github.com/darthShadow/shunpike/engine"
)

func randomHex(t *testing.T, n int) string {
	t.Helper()
	b := make([]byte, n)
	if _, err := rand.Read(b); err != nil {
		t.Fatal(err)
	}
	return hex.EncodeToString(b)
}

// testPin is a canonical pin of 32 zero bytes.
const testPin = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="

func otherNodeKey(t *testing.T) string {
	t.Helper()
	var b [32]byte
	if _, err := rand.Read(b[:]); err != nil {
		t.Fatal(err)
	}
	return engine.NodePrivateFromBytes(b).Public().String()
}

// harness runs the helper in process on pipes and collects its events.
type harness struct {
	t      *testing.T
	in     *io.PipeWriter
	mu     sync.Mutex
	raw    []string
	events []map[string]any
	notify chan struct{}
	exit   chan int
}

func newHarness(t *testing.T, opts options) *harness {
	t.Helper()
	inR, inW := io.Pipe()
	outR, outW := io.Pipe()
	h := &harness{t: t, in: inW, notify: make(chan struct{}, 1), exit: make(chan int, 1)}
	go func() {
		code := run(inR, outW, opts)
		_ = outW.Close()
		h.exit <- code
	}()
	go func() {
		s := bufio.NewScanner(outR)
		s.Buffer(make([]byte, 1<<20), 1<<20)
		for s.Scan() {
			var m map[string]any
			line := s.Text()
			if err := json.Unmarshal([]byte(line), &m); err != nil {
				t.Errorf("helper wrote a line that is not JSON: %q", line)
				continue
			}
			h.mu.Lock()
			h.raw = append(h.raw, line)
			h.events = append(h.events, m)
			h.mu.Unlock()
			select {
			case h.notify <- struct{}{}:
			default:
			}
		}
	}()
	t.Cleanup(func() {
		_ = inW.Close()
		select {
		case <-h.exit:
		case <-time.After(30 * time.Second):
			t.Error("helper did not exit after its input closed")
		}
	})
	return h
}

func (h *harness) send(v any) {
	h.t.Helper()
	var b []byte
	switch x := v.(type) {
	case string:
		b = []byte(x)
	default:
		var err error
		if b, err = json.Marshal(v); err != nil {
			h.t.Fatal(err)
		}
	}
	if _, err := h.in.Write(append(b, '\n')); err != nil {
		h.t.Fatal(err)
	}
}

// wait returns the first event at or after index from that matches, and its index.
func (h *harness) wait(from int, within time.Duration, what string, match func(map[string]any) bool) (map[string]any, int) {
	h.t.Helper()
	deadline := time.Now().Add(within)
	for {
		h.mu.Lock()
		for i := from; i < len(h.events); i++ {
			if match(h.events[i]) {
				ev := h.events[i]
				h.mu.Unlock()
				return ev, i
			}
		}
		h.mu.Unlock()
		left := time.Until(deadline)
		if left <= 0 {
			h.dump()
			h.t.Fatalf("no %s within %v", what, within)
		}
		select {
		case <-h.notify:
		case <-time.After(min(left, 50*time.Millisecond)):
		}
	}
}

func (h *harness) count() int {
	h.mu.Lock()
	defer h.mu.Unlock()
	return len(h.events)
}

func (h *harness) all() string {
	h.mu.Lock()
	defer h.mu.Unlock()
	return strings.Join(h.raw, "\n")
}

func (h *harness) dump() {
	h.mu.Lock()
	defer h.mu.Unlock()
	for _, l := range h.raw {
		if !strings.Contains(l, `"level":"debug"`) {
			h.t.Log(l)
		}
	}
}

func isEv(name string) func(map[string]any) bool {
	return func(m map[string]any) bool { return m["ev"] == name }
}

func isError(code string) func(map[string]any) bool {
	return func(m map[string]any) bool { return m["ev"] == "error" && m["code"] == code }
}

type startMsg struct {
	Op              string         `json:"op"`
	Protocol        int            `json:"protocol"`
	CoordinationURL string         `json:"coordination_url"`
	Authority       string         `json:"authority"`
	NodePrivateKey  string         `json:"node_private_key"`
	Host            map[string]any `json:"host"`
	STUNServers     []string       `json:"stun_servers"`
	GatewayPipe     string         `json:"gateway_pipe"`
	GatewayToken    string         `json:"gateway_token"`
	Policy          map[string]any `json:"policy,omitempty"`
	PortMapping     bool           `json:"port_mapping"`
	Ticket          string         `json:"ticket,omitempty"`
}

func validStart(t *testing.T) startMsg {
	return startMsg{
		Op:              "start",
		Protocol:        1,
		CoordinationURL: "https://coordination.invalid/api/v2/direct-connections",
		Authority:       "media.invalid:8443",
		NodePrivateKey:  randomHex(t, 32),
		Host:            map[string]any{"node_key": otherNodeKey(t), "tls_pin": testPin},
		STUNServers:     []string{},
		GatewayPipe:     "silo-direct-test-" + randomHex(t, 8),
		GatewayToken:    randomHex(t, 32),
	}
}

func TestLineReader(t *testing.T) {
	exact := strings.Repeat("a", maxLineBytes)
	over := strings.Repeat("b", maxLineBytes+1)
	huge := strings.Repeat("c", 3*maxLineBytes)
	input := exact + "\n" + over + "\n" + "next\r\n" + huge + "\n" + "\n" + "last"
	r := newLineReader(strings.NewReader(input))
	type res struct {
		line    string
		tooLong bool
	}
	want := []res{{exact, false}, {"", true}, {"next", false}, {"", true}, {"", false}, {"last", false}}
	for i, w := range want {
		b, tooLong, err := r.next()
		if err != nil {
			t.Fatalf("line %d: %v", i, err)
		}
		if string(b) != w.line || tooLong != w.tooLong {
			t.Fatalf("line %d: got %d bytes, tooLong=%v; want %d bytes, tooLong=%v", i, len(b), tooLong, len(w.line), w.tooLong)
		}
	}
	if _, _, err := r.next(); err != io.EOF {
		t.Fatalf("after the last line: %v, want EOF", err)
	}
}

func TestParseCoordinationURL(t *testing.T) {
	good := []string{
		"https://example.com/api/v2/direct-connections",
		"https://example.com",
		"https://example.com:8443/silo/api/v2/direct-connections/",
		"https://[2001:db8::1]:8443/x",
		"https://192.0.2.1/x",
	}
	for _, s := range good {
		if _, err := parseCoordinationURL(s); err != nil {
			t.Errorf("%q refused: %v", s, err)
		}
	}
	bad := []string{
		"",
		"http://example.com/x",            // not https
		"HTTPS://example.com/x",           // scheme spelled otherwise
		"wss://example.com/x",             // not https
		"//example.com/x",                 // relative
		"/api/v2/direct-connections",      // relative
		"https:///x",                      // no host
		"https://user@example.com/x",      // user information
		"https://user:pw@example.com/x",   // user information
		"https://example.com/x?a=1",       // query
		"https://example.com/x?",          // empty query
		"https://example.com/x#f",         // fragment
		"https://example.com/x#",          // empty fragment
		"https://example.com/x y",         // space
		"https://example.com/x\n",         // control character
		"https://example.com\\@evil.com/", // backslash
		"https://example.com:0/x",         // port zero
		"https://example.com:65536/x",     // port out of range
		"https:example.com/x",             // opaque
		"https://example.com/" + strings.Repeat("a", maxCoordinationURL),
	}
	for _, s := range bad {
		if _, err := parseCoordinationURL(s); err == nil {
			t.Errorf("%q accepted", s)
		}
	}
}

func TestParseFields(t *testing.T) {
	str := func(s string) *string { return &s }
	key := randomHex(t, 32)
	if _, err := parseNodePrivate(key); err != nil {
		t.Errorf("valid key refused: %v", err)
	}
	if _, err := parseNodePrivate(strings.ToUpper(key)); err != nil {
		t.Errorf("valid upper-case key refused: %v", err)
	}
	for _, k := range []string{"", key[:63], key + "0", "zz" + key[2:], strings.Repeat("0", 64), "nodekey:" + key} {
		if _, err := parseNodePrivate(k); err == nil {
			t.Errorf("key %q accepted", k)
		}
	}

	nk := otherNodeKey(t)
	if _, err := parseHost(rawHost{NodeKey: &nk, TLSPin: str(testPin)}); err != nil {
		t.Errorf("valid host refused: %v", err)
	}
	for _, k := range []string{"", nk[8:], "nodekey:" + strings.Repeat("0", 64), strings.ToUpper(nk), "discokey:" + nk[8:], nk + "0"} {
		if _, err := parseHost(rawHost{NodeKey: &k, TLSPin: str(testPin)}); err == nil {
			t.Errorf("node key %q accepted", k)
		}
	}
	if _, err := parseHost(rawHost{TLSPin: str(testPin)}); err == nil {
		t.Error("host without node_key accepted")
	}
	for _, p := range []string{"", "AAAA", testPin[:43], testPin + "=", strings.TrimRight(testPin, "="), "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB=", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA-="} {
		if _, err := parseHost(rawHost{NodeKey: &nk, TLSPin: &p}); err == nil {
			t.Errorf("pin %q accepted", p)
		}
	}
	if _, err := parseHost(rawHost{NodeKey: &nk}); err == nil {
		t.Error("host without tls_pin accepted")
	}

	for _, n := range []int{3, 129, 0, -1} {
		if _, err := parsePolicy(rawPolicy{ReceiveWindowMiB: &n}); err == nil {
			t.Errorf("receive window %d accepted", n)
		}
	}
	for _, n := range []int{4, 64, 128} {
		if _, err := parsePolicy(rawPolicy{ReceiveWindowMiB: &n}); err != nil {
			t.Errorf("receive window %d refused", n)
		}
	}

	if _, err := parseSTUNServers([]string{"stun.example.com:3478", "192.0.2.1:3478", "[2001:db8::1]:3478"}); err != nil {
		t.Errorf("valid STUN servers refused: %v", err)
	}
	for _, s := range []string{"stun.example.com", ":3478", "stun.example.com:0", "stun.example.com:70000", "a b:3478", "x/y:3478", "stun.example.com:abc"} {
		if _, err := parseSTUNServers([]string{s}); err == nil {
			t.Errorf("STUN server %q accepted", s)
		}
	}
	if _, err := parseSTUNServers(make([]string, maxSTUNServers+1)); err == nil {
		t.Error("too many STUN servers accepted")
	}

	for _, tk := range []string{"", "a b", "a\tb", "tickét", strings.Repeat("a", maxTicket+1)} {
		if _, err := parseTicket(tk); err == nil {
			t.Errorf("ticket %q accepted", tk)
		}
	}
	if _, err := parseTicket("eyJhbGciOiJIUzI1NiJ9.e30.sig-_"); err != nil {
		t.Errorf("valid ticket refused: %v", err)
	}
}

func TestControlProtocolRefusals(t *testing.T) {
	h := newHarness(t, options{staticNetwork: true})
	secrets := []string{}
	expect := func(code string, send any) {
		t.Helper()
		from := h.count()
		h.send(send)
		h.wait(from, 5*time.Second, "error "+code, isError(code))
	}
	expect(codeBadRequest, `not json`)
	expect(codeBadRequest, `[1,2]`)
	expect(codeBadRequest, `{"protocol":1}`)
	expect(codeBadRequest, `{"op":"launch"}`)
	expect(codeBadRequest, `{"op":"ticket","ticket":"abc"}`)
	expect(codeBadRequest, `{"op":"update"}`)
	expect(codeBadRequest, `{"op":`+strings.Repeat(" ", maxLineBytes)+`"start"}`)
	expect(codeBadRequest, `{"op":"start","protocol":"1"}`)
	expect(codeBadRequest, `{"op":"ping","id":1,"extra":true}`)
	expect(codeBadRequest, `{"op":"stop","ticket":"secret-ticket-value"}`)
	expect(codeBadRequest, `{"op":"ping","op":"stop"}`)
	expect(codeBadRequest, `{"OP":"stop"}`)
	expect(codeBadRequest, `{"Op":"stop"}`)
	expect(codeBadRequest, `{"op":"STOP"}`)
	expect(codeBadRequest, `{"op":"ping","ID":1}`)
	expect(codeBadRequest, `{"op":"ping","id":{"a":1}}`)
	expect(codeBadRequest, `{"op":"ping","id":1.5}`)
	expect(codeBadRequest, `{"op":"ping","id":"`+strings.Repeat("x", maxPingID+1)+`"}`)
	expect(codeBadRequest, `{"op":"ping"}`)
	expect(codeBadRequest, `{"op":"stop"} {"op":"stop"}`)

	refused := func(mutate func(*startMsg)) startMsg {
		s := validStart(t)
		secrets = append(secrets, s.NodePrivateKey, s.GatewayToken)
		mutate(&s)
		return s
	}
	expect(codeBadRequest, refused(func(s *startMsg) { s.Protocol = 2 }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.NodePrivateKey = s.NodePrivateKey[:62] }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.NodePrivateKey = strings.Repeat("0", 64) }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.NodePrivateKey = "g" + s.NodePrivateKey[1:] }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.GatewayToken = s.GatewayToken[:10] }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Host["tls_pin"] = "not a pin" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Host["node_key"] = "nodekey:1234" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.CoordinationURL = "http://coordination.invalid/x" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.CoordinationURL = "https://u:p@coordination.invalid/x" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.CoordinationURL = "https://coordination.invalid/x?a=b" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.CoordinationURL = "https://coordination.invalid/x#frag" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.CoordinationURL = "/api/v2/direct-connections" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Policy = map[string]any{"receive_window_mib": 200} }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.STUNServers = []string{"no-port"} }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Ticket = "bad ticket" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Authority = "" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Authority = "media.invalid/silo" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Authority = "user@media.invalid" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Authority = "media.invalid:99999" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.GatewayPipe = "" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.GatewayPipe = `..\\x` }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.GatewayPipe = "a/b" }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.GatewayPipe = strings.Repeat("p", maxPipeName+1) }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Host["port"] = 1 }))
	expect(codeBadRequest, refused(func(s *startMsg) { s.Policy = map[string]any{"window": 16} }))

	// Nothing was started by the refused messages: a valid start works once.
	s := validStart(t)
	secrets = append(secrets, s.NodePrivateKey, s.GatewayToken)
	s.Policy = map[string]any{"ack_decimation": false, "receive_window_mib": 16}
	from := h.count()
	h.send(s)
	ev, _ := h.wait(from, 15*time.Second, "started", isEv("started"))
	var priv [32]byte
	b, _ := hex.DecodeString(s.NodePrivateKey)
	copy(priv[:], b)
	if want := engine.NodePrivateFromBytes(priv).Public().String(); ev["node_key"] != want {
		t.Fatalf("started node_key %v, want %v", ev["node_key"], want)
	}
	if ev["protocol"] != float64(1) || ev["udp_port"].(float64) <= 0 || ev["engine_version"] != "v0.2.0" {
		t.Fatalf("started event %v", ev)
	}
	if revs, _ := ev["protocol_revisions"].([]any); len(revs) != 1 || revs[0] != protocol.Revision {
		t.Fatalf("protocol_revisions %v", ev["protocol_revisions"])
	}
	h.wait(from, 5*time.Second, "path none", func(m map[string]any) bool { return m["ev"] == "path" && m["state"] == "none" })

	expect(codeAlreadyStarted, validStart(t))
	expect(codeBadRequest, `{"op":"ticket"}`)
	expect(codeBadRequest, `{"op":"ticket","ticket":""}`)
	expect(codeBadRequest, `{"op":"update","host":{"node_key":"nodekey:00","tls_pin":"x"}}`)
	expect(codeBadRequest, `{"op":"update","policy":{"receive_window_mib":2}}`)
	expect(codeBadRequest, `{"op":"update","stun_servers":["x"]}`)
	expect(codeBadRequest, `{"op":"nope","ticket":"secret-ticket-value"}`)
	expect(codeBadRequest, `{"op":"update","policy":{"ack_decimation":true},"future_member":1}`)
	expect(codeBadRequest, `{"op":"ticket","ticket":"secret-ticket-value","Ticket":"x"}`)
	if _, ok := ev["gateway_port"]; ok {
		t.Fatal("started still carries gateway_port")
	}
	if got := debug.SetMemoryLimit(-1); got != memoryLimit {
		t.Fatalf("memory limit %d, want %d", got, memoryLimit)
	}
	// A valid update changes the policy and is not answered.
	from = h.count()
	h.send(`{"op":"update","policy":{"ack_decimation":true}}`)
	h.send(`{"op":"stop"}`)
	h.wait(from, 15*time.Second, "stopped", func(m map[string]any) bool { return m["ev"] == "stopped" && m["reason"] == "stop" })
	for i := from; i < h.count(); i++ {
		h.mu.Lock()
		ev := h.events[i]
		h.mu.Unlock()
		if ev["ev"] == "error" {
			t.Fatalf("valid update answered %v", ev)
		}
	}
	if code := <-h.exit; code != 0 {
		t.Fatalf("exit code %d after stop, want 0", code)
	}
	h.exit <- 0 // for the cleanup
	out := h.all()
	for _, s := range append(secrets, "secret-ticket-value") {
		if strings.Contains(out, s) || strings.Contains(out, strings.ToUpper(s)) {
			t.Fatalf("a secret appeared in the helper's output")
		}
	}
	if !strings.HasSuffix(out, `{"ev":"stopped","reason":"stop"}`) {
		t.Fatalf("stopped is not the last line: %s", out[max(0, len(out)-200):])
	}
}

func TestInputClosedStops(t *testing.T) {
	h := newHarness(t, options{staticNetwork: true})
	h.send(validStart(t))
	h.wait(0, 15*time.Second, "started", isEv("started"))
	_ = h.in.Close()
	h.wait(0, 15*time.Second, "stopped", func(m map[string]any) bool { return m["ev"] == "stopped" && m["reason"] == "input_closed" })
	select {
	case code := <-h.exit:
		if code != 0 {
			t.Fatalf("exit code %d", code)
		}
		h.exit <- code
	case <-time.After(15 * time.Second):
		t.Fatal("helper did not exit")
	}
}

func TestStopBeforeStart(t *testing.T) {
	h := newHarness(t, options{})
	h.send(`{"op":"stop"}`)
	h.wait(0, 5*time.Second, "stopped", func(m map[string]any) bool { return m["ev"] == "stopped" && m["reason"] == "stop" })
	if code := <-h.exit; code != 0 {
		t.Fatalf("exit code %d", code)
	}
	h.exit <- 0
}

func TestRedact(t *testing.T) {
	out := newEmitter(io.Discard)
	s := newLogSink(out)
	s.addSecret("tokentokentoken")
	s.setTicket("TICKET.VALUE")
	got := s.redact(`dial https://h.example/api/x?version=abc&t=1 failed with tokentokentoken and TICKET.VALUE; Get "https://h/netmap?version=v1": EOF`)
	for _, leak := range []string{"tokentokentoken", "TICKET.VALUE", "version=abc", "version=v1"} {
		if strings.Contains(got, leak) {
			t.Fatalf("redact left %q in %q", leak, got)
		}
	}
	if !strings.Contains(got, "https://h.example/api/x?[redacted]") {
		t.Fatalf("redact changed the URL path: %q", got)
	}
	if got := s.redact(strings.Repeat("x", 5000)); len(got) != maxLogMsg {
		t.Fatalf("redact kept %d bytes", len(got))
	}
}

func TestRetryWait(t *testing.T) {
	for _, c := range []struct {
		failures   int
		retryAfter time.Duration
		want       time.Duration
	}{
		{1, 0, time.Second}, {2, 0, 2 * time.Second}, {5, 0, 16 * time.Second}, {6, 0, 30 * time.Second}, {40, 0, 30 * time.Second},
		{1, 5 * time.Second, 5 * time.Second}, {1, time.Hour, time.Minute},
	} {
		if got := retryWait(c.failures, c.retryAfter); got != c.want {
			t.Errorf("retryWait(%d, %v) = %v, want %v", c.failures, c.retryAfter, got, c.want)
		}
	}
}

func TestPing(t *testing.T) {
	h := newHarness(t, options{staticNetwork: true})
	from := h.count()
	h.send(`{"op":"ping","id":"before-start"}`)
	h.send(`{"op":"ping","id":7}`)
	ev, i := h.wait(from, 5*time.Second, "pong", isEv("pong"))
	if ev["id"] != "before-start" {
		t.Fatalf("pong %v", ev)
	}
	ev, _ = h.wait(i+1, 5*time.Second, "second pong", isEv("pong"))
	if ev["id"] != float64(7) {
		t.Fatalf("pong %v", ev)
	}
	h.send(validStart(t))
	_, i = h.wait(0, 15*time.Second, "started", isEv("started"))
	h.send(`{"op":"ping","id":"after \"start\""}`)
	ev, _ = h.wait(i+1, 5*time.Second, "pong after start", isEv("pong"))
	if ev["id"] != `after "start"` {
		t.Fatalf("pong %v", ev)
	}
}

func TestParseAuthorityPipeAndPing(t *testing.T) {
	for _, a := range []string{"example.com", "example.com:8443", "192.0.2.1:443", "[2001:db8::1]:8443", "[2001:db8::1]"} {
		if _, err := parseAuthority(a); err != nil {
			t.Errorf("authority %q refused", a)
		}
	}
	for _, a := range []string{"", "example.com/", "example.com/silo", "u@example.com", "example.com:", "example.com:0", "example.com:65536",
		"example.com?x", "example.com#x", "exa mple.com", "example.com\\x", "%65xample.com", "https://example.com", ":8443"} {
		if _, err := parseAuthority(a); err == nil {
			t.Errorf("authority %q accepted", a)
		}
	}
	for _, p := range []string{"a", "silo-direct.0123_abc", strings.Repeat("p", maxPipeName)} {
		if _, err := parsePipeName(p); err != nil {
			t.Errorf("pipe %q refused", p)
		}
	}
	for _, p := range []string{"", "a/b", `a\b`, "a b", "a:b", `\\.\pipe\x`, "é", strings.Repeat("p", maxPipeName+1)} {
		if _, err := parsePipeName(p); err == nil {
			t.Errorf("pipe %q accepted", p)
		}
	}
	for in, want := range map[string]string{`"x"`: `"x"`, `12`: `12`, ` -3 `: `-3`, `"<A>"`: `"<A>"`} {
		got, err := parsePingID(json.RawMessage(in))
		var g, w any
		_ = json.Unmarshal(got, &g)
		_ = json.Unmarshal([]byte(want), &w)
		if err != nil || g != w {
			t.Errorf("ping id %s: %s, %v; want %s", in, got, err, want)
		}
	}
	for _, in := range []string{``, `null`, `true`, `1.5`, `1e3`, `[1]`, `{}`, `99999999999999999999`, `"` + strings.Repeat("x", maxPingID+1) + `"`} {
		if _, err := parsePingID(json.RawMessage(in)); err == nil {
			t.Errorf("ping id %s accepted", in)
		}
	}
}

// blockingWriter blocks every write until it is opened.
type blockingWriter struct {
	open chan struct{}
	mu   sync.Mutex
	buf  strings.Builder
}

func (w *blockingWriter) Write(p []byte) (int, error) {
	<-w.open
	w.mu.Lock()
	defer w.mu.Unlock()
	return w.buf.Write(p)
}

func TestEmitterQueue(t *testing.T) {
	w := &blockingWriter{open: make(chan struct{})}
	e := newEmitter(w)
	start := time.Now()
	const logs = 3 * maxQueuedEvents
	for i := range logs {
		e.emit(logEvent{Ev: "log", Level: "debug", Msg: "line"})
		if i%100 == 0 {
			e.emit(pathEvent{Ev: "path", State: "direct", PortMapped: i%200 == 0})
		}
	}
	e.emit(coordinationEvent{Ev: "coordination", State: coordOK})
	if d := time.Since(start); d > time.Second {
		t.Fatalf("emit blocked on a stuck reader for %v", d)
	}
	close(w.open)
	e.last(stoppedEvent{Ev: "stopped", Reason: reasonStop}, 5*time.Second)
	lines := strings.Split(strings.TrimSuffix(w.buf.String(), "\n"), "\n")
	var paths, logLines, notes int
	for i, l := range lines {
		var m map[string]any
		if err := json.Unmarshal([]byte(l), &m); err != nil {
			t.Fatalf("line %d is not JSON: %q", i, l)
		}
		switch m["ev"] {
		case "path":
			if want := paths*100%200 == 0; m["port_mapped"] != want {
				t.Fatalf("path event %d out of order: %v", paths, m)
			}
			paths++
		case "log":
			if strings.HasSuffix(m["msg"].(string), "log events dropped") {
				notes++
			} else {
				logLines++
			}
		}
	}
	if want := (logs + 99) / 100; paths != want {
		t.Fatalf("%d path events written, want %d: a non-log event was dropped", paths, want)
	}
	if logLines >= logs || notes == 0 {
		t.Fatalf("%d of %d log events written with %d drop notes; want drops reported", logLines, logs, notes)
	}
	// The count of dropped log events comes just before the final event.
	if lines[len(lines)-3] != `{"ev":"coordination","state":"ok"}` || !strings.Contains(lines[len(lines)-2], "log events dropped") ||
		lines[len(lines)-1] != `{"ev":"stopped","reason":"stop"}` {
		t.Fatalf("last lines %q", lines[len(lines)-3:])
	}
}

func TestEmitterStuckReaderDoesNotHoldExit(t *testing.T) {
	w := &blockingWriter{open: make(chan struct{})}
	defer close(w.open)
	e := newEmitter(w)
	start := time.Now()
	e.last(stoppedEvent{Ev: "stopped", Reason: reasonStop}, 200*time.Millisecond)
	if d := time.Since(start); d > 2*time.Second {
		t.Fatalf("last waited %v on a stuck reader", d)
	}
}

func TestStandardLogIsRedacted(t *testing.T) {
	h := newHarness(t, options{staticNetwork: true})
	s := validStart(t)
	h.send(s)
	_, i := h.wait(0, 15*time.Second, "started", isEv("started"))
	log.Printf("dial https://media.example/api/v2/stream/x?api_key=leak failed for %s", s.GatewayToken)
	ev, _ := h.wait(i, 5*time.Second, "standard log line", func(m map[string]any) bool {
		msg, _ := m["msg"].(string)
		return m["ev"] == "log" && strings.HasPrefix(msg, "dial https://media.example")
	})
	if msg := ev["msg"].(string); strings.Contains(msg, "leak") || strings.Contains(msg, s.GatewayToken) {
		t.Fatalf("standard log line not redacted: %q", msg)
	}
}

func TestSanitizeEnvironment(t *testing.T) {
	saved := os.Environ()
	t.Cleanup(func() {
		os.Clearenv()
		for _, kv := range saved {
			if k, v, ok := strings.Cut(kv, "="); ok && k != "" {
				_ = os.Setenv(k, v)
			}
		}
	})
	t.Setenv("SSLKEYLOGFILE", `C:\keys.log`)
	t.Setenv("HTTPS_PROXY", "http://proxy.invalid:8080")
	t.Setenv("TS_DEBUG_FAKE", "1")
	t.Setenv("TEMP", `D:\tmp`)
	sanitizeEnvironment()
	for _, kv := range os.Environ() {
		k, _, _ := strings.Cut(kv, "=")
		if k == "" {
			continue
		}
		kept := false
		for _, want := range keptEnvironment {
			kept = kept || strings.EqualFold(k, want)
		}
		if !kept {
			t.Errorf("%s survived", k)
		}
	}
	if os.Getenv("TEMP") != `D:\tmp` || os.Getenv("SystemRoot") == "" {
		t.Fatalf("a kept variable was lost: TEMP=%q SystemRoot=%q", os.Getenv("TEMP"), os.Getenv("SystemRoot"))
	}
}
