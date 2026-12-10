//go:build windows

package main

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/quic-go/quic-go"
	"github.com/quic-go/quic-go/http3"
	"github.com/tailscale/wireguard-go/ipc/namedpipe"
	"golang.org/x/sys/windows"

	"github.com/darthShadow/shunpike/coordination/protocol"
	"github.com/darthShadow/shunpike/engine"
	"github.com/darthShadow/shunpike/engine/peerhttp3"
)

// fakeUpstream stands in for the engine side of the gateway.
type fakeUpstream struct {
	readyErr   error
	checkReady func(context.Context) error
	direct     bool
	rt         func(r *http.Request) (*http.Response, error)

	mu   sync.Mutex
	reqs []*http.Request
}

func (f *fakeUpstream) ready(ctx context.Context) error {
	if f.checkReady != nil {
		return f.checkReady(ctx)
	}
	return f.readyErr
}

func (f *fakeUpstream) directNow() bool { return f.direct }
func (f *fakeUpstream) roundTrip(r *http.Request) (*http.Response, error) {
	f.mu.Lock()
	f.reqs = append(f.reqs, r)
	f.mu.Unlock()
	return f.rt(r)
}

func (f *fakeUpstream) count() int {
	f.mu.Lock()
	defer f.mu.Unlock()
	return len(f.reqs)
}

func (f *fakeUpstream) last() *http.Request {
	f.mu.Lock()
	defer f.mu.Unlock()
	if len(f.reqs) == 0 {
		return nil
	}
	return f.reqs[len(f.reqs)-1]
}

func okResponse(body string, header http.Header) func(*http.Request) (*http.Response, error) {
	return func(r *http.Request) (*http.Response, error) {
		h := http.Header{"Content-Type": {"text/plain"}}
		for k, v := range header {
			h[k] = v
		}
		return &http.Response{StatusCode: 200, Header: h, ContentLength: int64(len(body)), Body: io.NopCloser(strings.NewReader(body))}, nil
	}
}

const (
	gwToken     = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
	gwAuthority = "media.example.com:8443"
)

type testGateway struct {
	*gateway
	path string
}

func testPipeName(t *testing.T) string { return "silo-direct-test-" + randomHex(t, 12) }

func startGateway(t *testing.T, up upstream) testGateway {
	t.Helper()
	name := testPipeName(t)
	ln, err := listenPipe(name)
	if err != nil {
		t.Fatal(err)
	}
	g := newGateway(ln, gwToken, gwAuthority, up)
	go g.serve()
	t.Cleanup(g.close)
	return testGateway{g, pipePath(name)}
}

func dialPipe(t *testing.T, path string) net.Conn {
	t.Helper()
	c, err := namedpipe.DialTimeout(path, 5*time.Second)
	if err != nil {
		t.Fatal(err)
	}
	return c
}

// rawRequest sends text on a new pipe connection and returns the parsed
// response and whether the server closed the connection after it.
func rawRequest(t *testing.T, g testGateway, text string) (*http.Response, string, bool) {
	t.Helper()
	c := dialPipe(t, g.path)
	defer c.Close()
	_ = c.SetDeadline(time.Now().Add(10 * time.Second))
	go func() { _, _ = io.WriteString(c, text) }()
	br := bufio.NewReader(c)
	res, err := http.ReadResponse(br, nil)
	if err != nil {
		t.Fatalf("reading the response to %q: %v", strings.SplitN(text, "\r\n", 2)[0], err)
	}
	body, _ := io.ReadAll(res.Body)
	_ = res.Body.Close()
	_ = c.SetReadDeadline(time.Now().Add(300 * time.Millisecond))
	_, err = br.ReadByte()
	closed := errors.Is(err, io.EOF) || errors.Is(err, windows.ERROR_BROKEN_PIPE) || errors.Is(err, windows.ERROR_PIPE_NOT_CONNECTED)
	return res, string(body), closed
}

func get(target string, extra string) string {
	return "GET " + target + " HTTP/1.1\r\nHost: gateway\r\n" + tokenHeader + ": " + gwToken + "\r\n" + extra + "\r\n"
}

func TestGatewayPipe(t *testing.T) {
	up := &fakeUpstream{direct: true, rt: okResponse("ok", nil)}
	g := startGateway(t, up)
	name := strings.TrimPrefix(g.path, `\\.\pipe\`)

	// The name is taken: a second listener, of this or any process, fails.
	if ln, err := listenPipe(name); err == nil {
		_ = ln.Close()
		t.Fatal("a second pipe with the gateway's name was created")
	}

	// The access list grants the current user, and nobody else.
	c := dialPipe(t, g.path)
	defer c.Close()
	h := c.(interface{ Handle() windows.Handle }).Handle()
	sd, err := windows.GetSecurityInfo(h, windows.SE_FILE_OBJECT, windows.DACL_SECURITY_INFORMATION|windows.OWNER_SECURITY_INFORMATION)
	if err != nil {
		t.Fatal(err)
	}
	user, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		t.Fatal(err)
	}
	control, _, _ := sd.Control()
	if control&windows.SE_DACL_PROTECTED == 0 {
		t.Errorf("the access list is not protected: %s", sd)
	}
	dacl, _, err := sd.DACL()
	if err != nil || dacl == nil {
		t.Fatalf("no access list: %v", err)
	}
	if dacl.AceCount != 1 {
		t.Fatalf("%d access entries, want 1: %s", dacl.AceCount, sd)
	}
	var ace *windows.ACCESS_ALLOWED_ACE
	if err := windows.GetAce(dacl, 0, &ace); err != nil {
		t.Fatal(err)
	}
	sid := (*windows.SID)(unsafePointer(&ace.SidStart))
	if ace.Header.AceType != windows.ACCESS_ALLOWED_ACE_TYPE || !sid.Equals(user.User.Sid) {
		t.Fatalf("the access entry is not an allow for the current user: %s", sd)
	}
	t.Logf("pipe security: %s", sd)

	// A remote client is refused. Through the loopback share the pipe is
	// opened as a remote client; when the Server service is off the open
	// fails earlier, which the log line shows.
	if rc, err := namedpipe.DialTimeout(`\\127.0.0.1\pipe\`+name, 3*time.Second); err == nil {
		_ = rc.Close()
		t.Fatal("the pipe accepted a client through the network redirector")
	} else {
		t.Logf("remote open refused: %v", err)
	}

	// The pipe speaks HTTP/1.1 with keep-alive: two requests on one connection.
	br := bufio.NewReader(c)
	for i := range 2 {
		if _, err := io.WriteString(c, get("/k", "")); err != nil {
			t.Fatal(err)
		}
		res, err := http.ReadResponse(br, nil)
		if err != nil || res.StatusCode != 200 {
			t.Fatalf("request %d on one connection: %v", i, err)
		}
		_, _ = io.Copy(io.Discard, res.Body)
		_ = res.Body.Close()
	}
}

func TestHelperPipeTaken(t *testing.T) {
	name := testPipeName(t)
	ln, err := listenPipe(name)
	if err != nil {
		t.Fatal(err)
	}
	defer ln.Close()
	h := newHarness(t, options{staticNetwork: true})
	s := validStart(t)
	s.GatewayPipe = name
	h.send(s)
	h.wait(0, 15*time.Second, "bind_failed", isError(codeBindFailed))
	// Nothing started: a start with a free name works.
	h.send(validStart(t))
	h.wait(0, 15*time.Second, "started", isEv("started"))
}

func TestGatewayToken(t *testing.T) {
	up := &fakeUpstream{direct: true, rt: okResponse("hello", nil)}
	g := startGateway(t, up)
	for name, text := range map[string]string{
		"missing":  "GET /a HTTP/1.1\r\nHost: gateway\r\n\r\n",
		"wrong":    "GET /a HTTP/1.1\r\nHost: gateway\r\n" + tokenHeader + ": " + strings.Repeat("0", 64) + "\r\n\r\n",
		"short":    "GET /a HTTP/1.1\r\nHost: gateway\r\n" + tokenHeader + ": " + gwToken[:63] + "\r\n\r\n",
		"longer":   "GET /a HTTP/1.1\r\nHost: gateway\r\n" + tokenHeader + ": " + gwToken + "0\r\n\r\n",
		"upper":    "GET /a HTTP/1.1\r\nHost: gateway\r\n" + tokenHeader + ": " + strings.ToUpper(gwToken) + "\r\n\r\n",
		"repeated": get("/a", tokenHeader+": "+gwToken+"\r\n"),
		"empty":    "GET /a HTTP/1.1\r\nHost: gateway\r\n" + tokenHeader + ":\r\n\r\n",
	} {
		res, _, closed := rawRequest(t, g, text)
		if res.StatusCode != http.StatusForbidden || !closed {
			t.Errorf("%s token: status %d, closed %v; want 403 and a closed connection", name, res.StatusCode, closed)
		}
	}
	if up.count() != 0 {
		t.Fatalf("%d refused requests reached the upstream", up.count())
	}
	res, body, _ := rawRequest(t, g, get("/a", ""))
	if res.StatusCode != 200 || body != "hello" {
		t.Fatalf("valid token: %d %q", res.StatusCode, body)
	}
}

// The pipe takes the place of the Host and browser-header checks: no Host
// value or browser header changes the answer, and none is forwarded.
func TestGatewayIgnoresHostAndBrowserHeaders(t *testing.T) {
	up := &fakeUpstream{direct: true, rt: okResponse("ok", nil)}
	g := startGateway(t, up)
	for name, text := range map[string]string{
		"other host": strings.Replace(get("/a", ""), "Host: gateway", "Host: evil.example:80", 1),
		"no host":    "GET /a HTTP/1.1\r\nHost:\r\n" + tokenHeader + ": " + gwToken + "\r\n\r\n",
		"origin":     get("/a", "Origin: http://evil.example\r\nReferer: http://evil.example/p\r\nSec-Fetch-Mode: no-cors\r\n"),
	} {
		res, _, _ := rawRequest(t, g, text)
		if res.StatusCode != 200 {
			t.Errorf("%s: status %d, want 200", name, res.StatusCode)
			continue
		}
		r := up.last()
		if r.Host != gwAuthority || r.URL.Host != gwAuthority {
			t.Errorf("%s: forwarded to %q (URL host %q), want %q", name, r.Host, r.URL.Host, gwAuthority)
		}
		for _, k := range []string{"Origin", "Referer", "Sec-Fetch-Mode", "Host"} {
			if _, ok := r.Header[k]; ok {
				t.Errorf("%s: %s forwarded", name, k)
			}
		}
	}
}

func TestGatewayMethodsAndTargets(t *testing.T) {
	up := &fakeUpstream{direct: true, rt: okResponse("ok", nil)}
	g := startGateway(t, up)
	for _, m := range []string{"POST", "PUT", "DELETE", "OPTIONS", "PATCH", "CONNECT", "TRACE", "PROPFIND"} {
		target := "/a"
		if m == "CONNECT" {
			target = "media.example.com:443"
		}
		text := m + " " + target + " HTTP/1.1\r\nHost: gateway\r\n" + tokenHeader + ": " + gwToken + "\r\nContent-Length: 0\r\n\r\n"
		res, _, _ := rawRequest(t, g, text)
		if res.StatusCode != http.StatusMethodNotAllowed || (m != "CONNECT" && res.Header.Get("Allow") != "GET, HEAD") {
			t.Errorf("%s: status %d, Allow %q", m, res.StatusCode, res.Header.Get("Allow"))
		}
	}
	bad := []string{
		"http://127.0.0.1/a", "https://media.example.com/a", // absolute form
		"*",
		"/a/../b", "/..", "/a/..", "/a/./b", "/.", "/a/%2e%2e/b", "/a/%2E%2e", "/a/.%2e/b", "/a/%2e/b",
		"//evil.example/a", "/a//b", "/a%2fb", "/a%2Fb", "/a%5cb", "/a%00b", "/a%zz",
	}
	for _, target := range bad {
		res, _, _ := rawRequest(t, g, get(target, ""))
		if res.StatusCode != http.StatusBadRequest {
			t.Errorf("target %q: status %d, want 400", target, res.StatusCode)
		}
	}
	if up.count() != 0 {
		t.Fatalf("%d refused requests reached the upstream", up.count())
	}
	res, _, _ := rawRequest(t, g, get("/a", "Content-Length: 3\r\n")+"abc")
	if res.StatusCode != http.StatusBadRequest {
		t.Errorf("GET with a body: status %d, want 400", res.StatusCode)
	}
	res, _, _ = rawRequest(t, g, get("/a", "Transfer-Encoding: chunked\r\n")+"3\r\nabc\r\n0\r\n\r\n")
	if res.StatusCode != http.StatusBadRequest {
		t.Errorf("GET with a chunked body: status %d, want 400", res.StatusCode)
	}
	for _, target := range []string{"/", "/api/v2/stream/abc", "/a/b/", "/a.b/..c/c..", "/a%20b/%41?x=1&y=%2F&z=/../", "/x?"} {
		res, _, _ := rawRequest(t, g, get(target, ""))
		if res.StatusCode != 200 {
			t.Errorf("target %q: status %d, want 200", target, res.StatusCode)
			continue
		}
		u := up.last().URL
		if u.Scheme != "https" || u.Host != gwAuthority || u.RequestURI() != target && !(target == "/x?" && u.RequestURI() == "/x") {
			t.Errorf("target %q forwarded as %q", target, u.String())
		}
	}
	res, body, _ := rawRequest(t, g, "HEAD /h HTTP/1.1\r\nHost: gateway\r\n"+tokenHeader+": "+gwToken+"\r\n\r\n")
	if res.StatusCode != 200 || body != "" || up.last().Method != http.MethodHead {
		t.Errorf("HEAD: %d %q %s", res.StatusCode, body, up.last().Method)
	}
}

func TestGatewayHeaders(t *testing.T) {
	up := &fakeUpstream{direct: true}
	up.rt = func(r *http.Request) (*http.Response, error) {
		return &http.Response{StatusCode: http.StatusPartialContent, ContentLength: 3, Body: io.NopCloser(strings.NewReader("abc")), Header: http.Header{
			"Content-Range":           {"bytes 0-2/10"},
			"Content-Length":          {"999"},
			"Connection":              {"X-Up-Hop"},
			"X-Up-Hop":                {"1"},
			"Keep-Alive":              {"timeout=5"},
			"Proxy-Authenticate":      {"Basic"},
			"Proxy-Something":         {"1"},
			"Transfer-Encoding":       {"chunked"},
			"Upgrade":                 {"h2c"},
			"Set-Cookie":              {"a=b"},
			"Cache-Control":           {"max-age=60"},
			"X-End-To-End":            {"kept"},
			"Silo-Connection-Receipt": {"receipt"},
		}}, nil
	}
	g := startGateway(t, up)
	res, body, _ := rawRequest(t, g, get("/media?x=1", strings.Join([]string{
		"Range: bytes=0-2",
		"If-Range: \"etag\"",
		"If-Match: \"m\"",
		"If-None-Match: \"n\"",
		"If-Modified-Since: Mon, 07 Dec 2026 10:00:00 GMT",
		"If-Unmodified-Since: Tue, 08 Dec 2026 10:00:00 GMT",
		"Accept: */*",
		"Accept-Language: en-US",
		"Authorization: Bearer app-token",
		"User-Agent: SiloPlayer/1.0",
		"X-Silo-Device-Id: dev",
		"X-Silo-Device-Id: dev2",
		"Silo-Playback-Session: s1",
		"X-Profile-Id: p1",
		"X-Profile-Token: profile-token",
		"Accept-Encoding: gzip, br",
		"X-Custom: one",
		"Cookie: session=1",
		"Proxy-Authorization: Basic x",
		"Proxy-Custom: 1",
		"Connection: keep-alive, X-Hop",
		"X-Hop: drop me",
		"Keep-Alive: timeout=5",
		"TE: trailers",
		"Upgrade: websocket",
		"Via: 1.1 proxy",
		"Forwarded: for=192.0.2.1",
		"X-Forwarded-For: 192.0.2.1",
		"X-Real-IP: 192.0.2.1",
		"Cache-Control: no-cache",
		"Pragma: no-cache",
		"",
	}, "\r\n")))
	if res.StatusCode != http.StatusPartialContent || body != "abc" {
		t.Fatalf("status %d body %q", res.StatusCode, body)
	}
	r := up.last()
	want := map[string][]string{
		"Range":                 {"bytes=0-2"},
		"If-Range":              {`"etag"`},
		"If-Match":              {`"m"`},
		"If-None-Match":         {`"n"`},
		"If-Modified-Since":     {"Mon, 07 Dec 2026 10:00:00 GMT"},
		"If-Unmodified-Since":   {"Tue, 08 Dec 2026 10:00:00 GMT"},
		"Accept":                {"*/*"},
		"Accept-Language":       {"en-US"},
		"Authorization":         {"Bearer app-token"},
		"User-Agent":            {"SiloPlayer/1.0"},
		"X-Silo-Device-Id":      {"dev", "dev2"},
		"Silo-Playback-Session": {"s1"},
		"X-Profile-Id":          {"p1"},
		"X-Profile-Token":       {"profile-token"},
		"Accept-Encoding":       {"identity"},
	}
	if len(r.Header) != len(want) {
		t.Errorf("forwarded headers %v, want exactly %v", r.Header, want)
	}
	for k, v := range want {
		if strings.Join(r.Header[k], "|") != strings.Join(v, "|") {
			t.Errorf("forwarded %s = %q, want %q", k, r.Header[k], v)
		}
	}
	if r.Host != gwAuthority || r.URL.RequestURI() != "/media?x=1" || r.Method != "GET" {
		t.Errorf("forwarded %s %s host %s", r.Method, r.URL, r.Host)
	}
	for _, k := range []string{"X-Up-Hop", "Keep-Alive", "Proxy-Authenticate", "Proxy-Something", "Upgrade"} {
		if _, ok := res.Header[k]; ok {
			t.Errorf("response header %s passed through", k)
		}
	}
	if c := res.Header.Get("Connection"); c != "" && !strings.EqualFold(c, "keep-alive") {
		t.Errorf("Connection %q", c)
	}
	if res.ContentLength != 3 || res.Header.Get("Content-Range") != "bytes 0-2/10" || res.Header.Get("X-End-To-End") != "kept" ||
		res.Header.Get("Cache-Control") != "max-age=60" || res.Header.Get("Set-Cookie") != "a=b" || res.Header.Get("Silo-Connection-Receipt") != "receipt" {
		t.Errorf("end-to-end response headers lost: %v", res.Header)
	}

	// The gateway always asks for identity, and an absent User-Agent stays
	// absent (the empty value tells the HTTP/3 client to send none).
	up.rt = okResponse("x", nil)
	rawRequest(t, g, get("/plain", ""))
	r = up.last()
	if r.Header.Get("Accept-Encoding") != "identity" || len(r.Header["User-Agent"]) != 1 || r.Header["User-Agent"][0] != "" || len(r.Header) != 2 {
		t.Errorf("plain request headers %v", r.Header)
	}
}

func TestGatewayPassesStatuses(t *testing.T) {
	var status atomic.Int32
	up := &fakeUpstream{direct: true, rt: func(*http.Request) (*http.Response, error) {
		// The server's answer carries the gateway's own error header; the app
		// must not see it, or a server 502 would read as a gateway failure.
		return &http.Response{StatusCode: int(status.Load()), ContentLength: -1, Header: http.Header{"Location": {"https://elsewhere.example/"}, errorHeader: {gwPathNotReady}}, Body: io.NopCloser(strings.NewReader("body"))}, nil
	}}
	g := startGateway(t, up)
	for _, s := range []int{200, 206, 301, 302, 304, 307, 403, 404, 416, 421, 500, 502, 503} {
		status.Store(int32(s))
		n := up.count()
		res, _, _ := rawRequest(t, g, get("/s", ""))
		if res.StatusCode != s || res.Header.Get(errorHeader) != "" {
			t.Errorf("upstream %d answered %d (%s)", s, res.StatusCode, res.Header.Get(errorHeader))
		}
		if up.count() != n+1 {
			t.Errorf("upstream %d: %d upstream requests, want 1 (no redirect followed)", s, up.count()-n)
		}
	}
}

func TestGatewayErrors(t *testing.T) {
	up := &fakeUpstream{direct: true}
	g := startGateway(t, up)
	g.headerTimeout = 300 * time.Millisecond
	check := func(name, want string) {
		t.Helper()
		res, body, _ := rawRequest(t, g, get("/e", ""))
		if res.StatusCode != http.StatusBadGateway || res.Header.Get(errorHeader) != want || strings.TrimSpace(body) != want {
			t.Errorf("%s: %d %q, want 502 %s", name, res.StatusCode, res.Header.Get(errorHeader), want)
		}
	}
	up.rt = okResponse("x", nil)
	up.readyErr = errPathNotReady
	check("no direct path", gwPathNotReady)
	up.readyErr = errStopping
	check("stopping while waiting", gwStopping)
	up.readyErr = nil
	for name, c := range map[string]struct {
		err  error
		want string
	}{
		"pin mismatch":      {&dialError{errPinMismatch}, gwPinMismatch},
		"dial failed":       {&dialError{context.DeadlineExceeded}, gwPathNotReady},
		"transport closed":  {net.ErrClosed, gwPathNotReady},
		"idle timeout":      {&quic.IdleTimeoutError{}, gwPathNotReady},
		"handshake timeout": {&quic.HandshakeTimeoutError{}, gwPathNotReady},
		"stateless reset":   {&quic.StatelessResetError{}, gwPathNotReady},
		"crypto error":      {&quic.TransportError{ErrorCode: 0x12a, Remote: true}, gwPathNotReady},
		"h3 error":          {&http3.Error{Remote: true, ErrorCode: http3.ErrCodeNoError}, gwUpstreamFailed},
		"no peer lease":     {errors.New("no peer lease"), gwPathNotReady},
		"stream reset":      {fmt.Errorf("wrapped: %w", &quic.StreamError{ErrorCode: 0x10c, Remote: true}), gwUpstreamFailed},
		"unknown":           {errors.New("boom"), gwUpstreamFailed},
		"stopping":          {errStopping, gwStopping},
	} {
		up.rt = func(*http.Request) (*http.Response, error) { return nil, c.err }
		check(name, c.want)
	}
	// A connection the server closed reaches the gateway as an http3.Error
	// that wraps a quic.ApplicationError: the path is gone.
	up.rt = func(*http.Request) (*http.Response, error) {
		return nil, fmt.Errorf("round trip: %w", &quic.ApplicationError{Remote: true, ErrorCode: 0x100, ErrorMessage: "closed"})
	}
	check("application close", gwPathNotReady)

	up.rt = func(r *http.Request) (*http.Response, error) { <-r.Context().Done(); return nil, r.Context().Err() }
	check("timeout on a direct path", gwUpstreamTimeout)
	up.direct = false
	check("timeout after the path went away", gwPathNotReady)
	up.direct = true
	g.stopping.Store(true)
	check("stopping", gwStopping)
	g.stopping.Store(false)
}

func TestGatewayCloseInFlight(t *testing.T) {
	for _, stage := range []string{"ready", "roundTrip"} {
		t.Run(stage, func(t *testing.T) {
			entered := make(chan struct{})
			wait := func(ctx context.Context) error {
				close(entered)
				<-ctx.Done()
				return ctx.Err()
			}
			up := &fakeUpstream{direct: true, rt: okResponse("ok", nil)}
			if stage == "ready" {
				up.checkReady = wait
			} else {
				up.rt = func(r *http.Request) (*http.Response, error) { return nil, wait(r.Context()) }
			}
			g := newGateway(nil, gwToken, gwAuthority, up)
			ctx, cancel := context.WithCancel(g.srv.BaseContext(g.ln))
			defer cancel()
			r := httptest.NewRequestWithContext(ctx, http.MethodGet, "/media", nil)
			r.Header.Set(tokenHeader, gwToken)
			// Keep the writer available so a pipe close can't hide an implicit 200.
			w := httptest.NewRecorder()
			done := make(chan struct{})
			go func() {
				defer close(done)
				g.ServeHTTP(w, r)
			}()
			select {
			case <-entered:
			case <-time.After(5 * time.Second):
				t.Fatal("request did not reach the upstream")
			}
			g.close()
			select {
			case <-done:
			case <-time.After(5 * time.Second):
				t.Fatal("gateway close did not end the request")
			}
			res := w.Result()
			defer res.Body.Close()
			if res.StatusCode != http.StatusBadGateway || res.Header.Get(errorHeader) != gwStopping {
				t.Fatalf("got status %d with %s=%q, want 502 stopping", res.StatusCode, errorHeader, res.Header.Get(errorHeader))
			}
		})
	}
}

func TestGatewayLimits(t *testing.T) {
	release := make(chan struct{})
	var started atomic.Int32
	up := &fakeUpstream{direct: true}
	up.rt = func(r *http.Request) (*http.Response, error) {
		if r.URL.Path == "/block" {
			started.Add(1)
			select {
			case <-release:
			case <-r.Context().Done():
				return nil, r.Context().Err()
			}
		}
		return okResponse("ok", nil)(r)
	}
	g := startGateway(t, up)

	// Header size: 32 KiB including the request line is the most accepted.
	base := len(get("/a", "X-Pad: \r\n"))
	res, _, _ := rawRequest(t, g, get("/a", "X-Pad: "+strings.Repeat("p", gatewayHeaderLimit-base-512)+"\r\n"))
	if res.StatusCode != 200 {
		t.Errorf("headers under 32 KiB: status %d", res.StatusCode)
	}
	res, _, _ = rawRequest(t, g, get("/a", "X-Pad: "+strings.Repeat("p", gatewayHeaderLimit)+"\r\n"))
	if res.StatusCode != http.StatusRequestHeaderFieldsTooLarge {
		t.Errorf("headers over 32 KiB: status %d, want 431", res.StatusCode)
	}

	// Requests in flight: 64 run, the next is refused, and one more runs once
	// a slot frees.
	var wg sync.WaitGroup
	codes := make(chan int, maxRequestsInFlight)
	for range maxRequestsInFlight {
		wg.Go(func() {
			res, _, _ := rawRequest(t, g, get("/block", ""))
			codes <- res.StatusCode
		})
	}
	deadline := time.Now().Add(10 * time.Second)
	for started.Load() < maxRequestsInFlight {
		if time.Now().After(deadline) {
			t.Fatalf("only %d requests reached the upstream", started.Load())
		}
		time.Sleep(10 * time.Millisecond)
	}
	res, _, _ = rawRequest(t, g, get("/a", ""))
	if res.StatusCode != http.StatusServiceUnavailable || res.Header.Get(errorHeader) != "busy" || res.Header.Get("Retry-After") != "1" {
		t.Errorf("request 65: status %d %q, want 503 busy", res.StatusCode, res.Header.Get(errorHeader))
	}
	close(release)
	wg.Wait()
	close(codes)
	for c := range codes {
		if c != 200 {
			t.Errorf("a request in flight got %d", c)
		}
	}
	res, _, _ = rawRequest(t, g, get("/a", ""))
	if res.StatusCode != 200 {
		t.Errorf("after the slots freed: status %d", res.StatusCode)
	}
	if g.srv.ReadHeaderTimeout != 10*time.Second {
		t.Fatalf("header timeout %v, want 10s", g.srv.ReadHeaderTimeout)
	}
}

func TestGatewayHeaderTimeout(t *testing.T) {
	name := testPipeName(t)
	ln, err := listenPipe(name)
	if err != nil {
		t.Fatal(err)
	}
	g := newGateway(ln, gwToken, gwAuthority, &fakeUpstream{direct: true, rt: okResponse("ok", nil)})
	g.srv.ReadHeaderTimeout = 300 * time.Millisecond // the limit itself is checked in TestGatewayLimits
	go g.serve()
	defer g.close()
	c := dialPipe(t, pipePath(name))
	defer c.Close()
	_, _ = io.WriteString(c, "GET /a HTTP/1.1\r\nHost: gateway\r\n")
	_ = c.SetReadDeadline(time.Now().Add(5 * time.Second))
	start := time.Now()
	_, err = io.ReadAll(c)
	if errors.Is(err, windows.ERROR_BROKEN_PIPE) || errors.Is(err, windows.ERROR_PIPE_NOT_CONNECTED) {
		err = nil
	}
	if err != nil || time.Since(start) > 4*time.Second {
		t.Fatalf("slow headers: connection not closed by the server (%v after %v)", err, time.Since(start))
	}
}

// countingBody is an endless upstream body that counts what was read and
// notes its Close.
type countingBody struct {
	read   atomic.Int64
	closed chan struct{}
	once   sync.Once
	ctx    context.Context
}

func (b *countingBody) Read(p []byte) (int, error) {
	if err := b.ctx.Err(); err != nil {
		return 0, err
	}
	for i := range p {
		p[i] = byte(i)
	}
	b.read.Add(int64(len(p)))
	return len(p), nil
}

func (b *countingBody) Close() error { b.once.Do(func() { close(b.closed) }); return nil }

func TestGatewayBackpressureAndCancel(t *testing.T) {
	bodies := make(chan *countingBody, 1)
	up := &fakeUpstream{direct: true, rt: func(r *http.Request) (*http.Response, error) {
		b := &countingBody{closed: make(chan struct{}), ctx: r.Context()}
		bodies <- b
		return &http.Response{StatusCode: 200, ContentLength: 1 << 40, Header: http.Header{}, Body: b}, nil
	}}
	g := startGateway(t, up)
	c := dialPipe(t, g.path)
	_, _ = io.WriteString(c, get("/big", ""))
	br := bufio.NewReader(c)
	res, err := http.ReadResponse(br, nil)
	if err != nil {
		t.Fatal(err)
	}
	if res.ContentLength != 1<<40 {
		t.Fatalf("Content-Length %d", res.ContentLength)
	}
	b := <-bodies
	// The reader stops reading; the gateway must stop reading upstream once
	// the pipe buffer is full.
	time.Sleep(500 * time.Millisecond)
	first := b.read.Load()
	time.Sleep(500 * time.Millisecond)
	second := b.read.Load()
	if second != first || second > 16<<20 {
		t.Fatalf("upstream read went on without a reader: %d then %d bytes", first, second)
	}
	t.Logf("upstream read %d bytes ahead of a stalled reader", second)
	// Reading resumes the flow.
	if _, err := io.CopyN(io.Discard, res.Body, 8<<20); err != nil {
		t.Fatal(err)
	}
	// The reader goes away: the upstream request is canceled and its body closed.
	_ = c.Close()
	select {
	case <-b.closed:
	case <-time.After(5 * time.Second):
		t.Fatal("upstream body not closed after the reader went away")
	}
	if b.ctx.Err() == nil {
		t.Fatal("upstream request context not canceled after the reader went away")
	}
}

func TestGatewayStreamsAndTruncates(t *testing.T) {
	pr, pw := io.Pipe()
	up := &fakeUpstream{direct: true, rt: func(r *http.Request) (*http.Response, error) {
		return &http.Response{StatusCode: 200, ContentLength: 10, Header: http.Header{}, Body: pr}, nil
	}}
	g := startGateway(t, up)
	c := dialPipe(t, g.path)
	defer c.Close()
	_, _ = io.WriteString(c, get("/s", ""))
	br := bufio.NewReader(c)
	go func() { _, _ = pw.Write([]byte("abcd")) }()
	res, err := http.ReadResponse(br, nil)
	if err != nil {
		t.Fatal(err)
	}
	buf := make([]byte, 4)
	_ = c.SetReadDeadline(time.Now().Add(5 * time.Second))
	if _, err := io.ReadFull(res.Body, buf); err != nil || string(buf) != "abcd" {
		t.Fatalf("first chunk not streamed before the body ended: %q %v", buf, err)
	}
	pw.CloseWithError(errors.New("upstream stream reset"))
	rest, err := io.ReadAll(res.Body)
	if err == nil {
		t.Fatalf("truncated body read to a clean end: %q", rest)
	}
}

func TestGatewayDiscardsServerLog(t *testing.T) {
	g := startGateway(t, &fakeUpstream{direct: true, rt: okResponse("ok", nil)})
	if g.srv.ErrorLog == nil || g.srv.ErrorLog.Writer() != io.Discard {
		t.Fatal("the HTTP server's own log is not discarded")
	}
}

// The helper's readiness check waits at most readyWait for a direct path
// and gives up at once when its context ends.
func TestReadyWaitsAtMostThreeSeconds(t *testing.T) {
	e, err := engine.New(context.Background(), engine.Config{PrivateKey: engine.NodePrivateFromBytes(randomKey[[32]byte](t)), StaticNetwork: true})
	if err != nil {
		t.Fatal(err)
	}
	defer e.Close()
	host := hostSpec{nodeKey: randomKey[protocol.NodeKey](t), pin: testPin}
	h := &helper{}
	h.cur.Store(&node{engine: e, host: host, tr: newDirectTransport(e, host, clientPolicy(policySpec{}))})
	start := time.Now()
	if err := h.ready(context.Background()); !errors.Is(err, errPathNotReady) {
		t.Fatalf("ready: %v", err)
	}
	if d := time.Since(start); d < readyWait-100*time.Millisecond || d > readyWait+time.Second {
		t.Fatalf("ready gave up after %v, want %v", d, readyWait)
	}
	ctx, cancel := context.WithTimeout(context.Background(), 200*time.Millisecond)
	defer cancel()
	start = time.Now()
	if err := h.ready(ctx); !errors.Is(err, context.DeadlineExceeded) || time.Since(start) > time.Second {
		t.Fatalf("ready with an ended context: %v after %v", err, time.Since(start))
	}
	h.stopping.Store(true)
	if err := h.ready(context.Background()); !errors.Is(err, errStopping) {
		t.Fatalf("ready while stopping: %v", err)
	}
}

// A dial to a host that is not a peer fails at once instead of waiting out a
// handshake timeout, and a closed transport refuses requests.
func TestDirectTransportFailsFast(t *testing.T) {
	e, err := engine.New(context.Background(), engine.Config{PrivateKey: engine.NodePrivateFromBytes(randomKey[[32]byte](t)), StaticNetwork: true})
	if err != nil {
		t.Fatal(err)
	}
	defer e.Close()
	host := hostSpec{nodeKey: randomKey[protocol.NodeKey](t), pin: testPin}
	tr := newDirectTransport(e, host, peerhttp3.DefaultClientPolicy())
	req, _ := http.NewRequest(http.MethodGet, "https://"+gwAuthority+"/x", nil)
	start := time.Now()
	_, err = tr.RoundTrip(req)
	if err == nil || classify(err) != gwPathNotReady {
		t.Fatalf("round trip to a non-peer: %v (%s)", err, classify(err))
	}
	if d := time.Since(start); d > dialTimeout+time.Second {
		t.Fatalf("a dial to a non-peer took %v", d)
	}
	t.Logf("non-peer dial failed after %v: %v", time.Since(start), err)
	tr.close()
	if _, err := tr.RoundTrip(req); classify(err) != gwPathNotReady {
		t.Fatalf("round trip on a closed transport: %v", err)
	}
}
