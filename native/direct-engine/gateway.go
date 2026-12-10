package main

import (
	"context"
	"crypto/subtle"
	"errors"
	"io"
	"log"
	"net"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// Gateway limits. maxHeaderBytes is net/http's MaxHeaderBytes, which the
// server enforces with 4096 bytes of slack, so the request line and headers
// together are refused above 32 KiB.
const (
	gatewayHeaderLimit   = 32 << 10
	maxHeaderBytes       = gatewayHeaderLimit - 4096
	headerReadTimeout    = 10 * time.Second
	maxRequestsInFlight  = 64
	maxGatewayConns      = 128
	gatewayIdleTimeout   = 2 * time.Minute
	defaultHeaderTimeout = 60 * time.Second
	copyBufferBytes      = 256 << 10
)

const (
	tokenHeader = "Silo-Gateway-Token"
	errorHeader = "Silo-Gateway-Error"
)

// forwardedHeaders are the request headers the gateway passes on. Names that
// begin with X-Silo- or Silo- are passed on too, except the gateway token.
var forwardedHeaders = map[string]bool{
	"Range":               true,
	"If-Range":            true,
	"If-Match":            true,
	"If-None-Match":       true,
	"If-Modified-Since":   true,
	"If-Unmodified-Since": true,
	"Accept":              true,
	"Accept-Language":     true,
	"Authorization":       true,
	"User-Agent":          true,
	// The app's profile identity. Some media routes (subtitle reads) are
	// authorized by it, on the regular path and on this one alike.
	"X-Profile-Id":    true,
	"X-Profile-Token": true,
}

// hopByHop lists the hop-by-hop response headers of RFC 9110, section 7.6.1,
// with the legacy ones. None is passed back.
var hopByHop = map[string]bool{
	"Connection":          true,
	"Keep-Alive":          true,
	"Proxy-Connection":    true,
	"Proxy-Authenticate":  true,
	"Proxy-Authorization": true,
	"Te":                  true,
	"Trailer":             true,
	"Transfer-Encoding":   true,
	"Upgrade":             true,
}

// gateway is the HTTP/1.1 server on the helper's named pipe that carries the
// app's media requests to the API host over the direct path, and to nothing
// else. It never logs a request line, path, header or query.
type gateway struct {
	token         []byte
	authority     string // :authority of upstream requests: the saved base URL's host and port
	up            upstream
	headerTimeout time.Duration
	sem           chan struct{}
	stopping      atomic.Bool

	ln     net.Listener
	srv    *http.Server
	cancel context.CancelFunc
	done   chan error
	bufs   sync.Pool
}

func newGateway(ln net.Listener, token, authority string, up upstream) *gateway {
	ctx, cancel := context.WithCancel(context.Background())
	g := &gateway{
		token:         []byte(token),
		authority:     authority,
		up:            up,
		headerTimeout: defaultHeaderTimeout,
		sem:           make(chan struct{}, maxRequestsInFlight),
		ln:            newLimitListener(ln, maxGatewayConns),
		cancel:        cancel,
		done:          make(chan error, 1),
		bufs:          sync.Pool{New: func() any { b := make([]byte, copyBufferBytes); return &b }},
	}
	var protocols http.Protocols
	protocols.SetHTTP1(true)
	g.srv = &http.Server{
		Handler:           g,
		ReadHeaderTimeout: headerReadTimeout,
		MaxHeaderBytes:    maxHeaderBytes,
		IdleTimeout:       gatewayIdleTimeout,
		Protocols:         &protocols,
		// The server's own messages can quote a request; they are dropped.
		ErrorLog:    log.New(io.Discard, "", 0),
		BaseContext: func(net.Listener) context.Context { return ctx },
	}
	return g
}

// serve runs the listener until close. Its result arrives on done.
func (g *gateway) serve() {
	err := g.srv.Serve(g.ln)
	if errors.Is(err, http.ErrServerClosed) {
		err = nil
	}
	g.done <- err
}

// close refuses new requests, cancels the ones in flight and closes the pipe.
func (g *gateway) close() {
	g.stopping.Store(true)
	g.cancel()
	_ = g.srv.Close()
}

func (g *gateway) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	// The token comes first, so a caller without it learns nothing else.
	got := r.Header.Values(tokenHeader)
	if len(got) != 1 || subtle.ConstantTimeCompare([]byte(got[0]), g.token) != 1 {
		refuse(w, http.StatusForbidden)
		return
	}
	if r.Method != http.MethodGet && r.Method != http.MethodHead {
		w.Header().Set("Allow", "GET, HEAD")
		refuse(w, http.StatusMethodNotAllowed)
		return
	}
	if r.ContentLength != 0 || len(r.TransferEncoding) > 0 || !validTarget(r.RequestURI) {
		refuse(w, http.StatusBadRequest)
		return
	}
	if g.stopping.Load() {
		gatewayError(w, gwStopping)
		return
	}
	select {
	case g.sem <- struct{}{}:
		defer func() { <-g.sem }()
	default:
		w.Header().Set("Retry-After", "1")
		w.Header().Set(errorHeader, "busy")
		refuse(w, http.StatusServiceUnavailable)
		return
	}
	g.forward(w, r)
}

func (g *gateway) forward(w http.ResponseWriter, r *http.Request) {
	ctx, cancel := context.WithCancel(r.Context())
	defer cancel()
	if err := g.up.ready(ctx); err != nil {
		// Read cancellation before stopping: close sets stopping before
		// canceling requests, so shutdown must not look like a lost reader.
		requestCanceled := r.Context().Err() != nil
		switch {
		case g.stopping.Load():
			gatewayError(w, gwStopping)
		case !requestCanceled:
			gatewayError(w, classify(err))
		}
		return
	}
	out := &http.Request{
		Method:     r.Method,
		URL:        &url.URL{Scheme: "https", Host: g.authority, Path: r.URL.Path, RawPath: r.URL.RawPath, RawQuery: r.URL.RawQuery},
		Proto:      "HTTP/3",
		ProtoMajor: 3,
		Header:     forwardHeaders(r.Header),
		Body:       http.NoBody,
		Host:       g.authority,
	}
	out = out.WithContext(ctx)
	var timedOut atomic.Bool
	timer := time.AfterFunc(g.headerTimeout, func() { timedOut.Store(true); cancel() })
	res, err := g.up.roundTrip(out)
	timer.Stop()
	if err != nil {
		requestCanceled := r.Context().Err() != nil
		switch {
		case g.stopping.Load():
			gatewayError(w, gwStopping)
		case requestCanceled:
			// The reader went away; nobody reads an answer.
		case timedOut.Load() && g.up.directNow():
			gatewayError(w, gwUpstreamTimeout)
		case timedOut.Load():
			gatewayError(w, gwPathNotReady)
		default:
			gatewayError(w, classify(err))
		}
		return
	}
	defer func() { _ = res.Body.Close() }()
	if res.StatusCode < 200 {
		gatewayError(w, gwUpstreamFailed)
		return
	}
	h := w.Header()
	drop := connectionTokens(res.Header)
	for k, vv := range res.Header {
		// errorHeader is the gateway's own word to the app: a response the
		// server sent never carries it.
		if hopByHop[k] || drop[k] || strings.HasPrefix(k, "Proxy-") || k == "Content-Length" || k == errorHeader {
			continue
		}
		h[k] = vv
	}
	if res.ContentLength >= 0 && bodyAllowed(res.StatusCode) {
		h.Set("Content-Length", strconv.FormatInt(res.ContentLength, 10))
	}
	w.WriteHeader(res.StatusCode)
	if r.Method == http.MethodHead || !bodyAllowed(res.StatusCode) {
		return
	}
	g.stream(w, res.Body)
}

// stream copies the body as it arrives. Reading waits for each write, so the
// reader's pace limits the upstream stream through QUIC flow control. A failed
// read or write aborts the connection, so the reader sees a truncated body
// rather than a complete-looking one; returning cancels the upstream stream.
func (g *gateway) stream(w http.ResponseWriter, body io.Reader) {
	bp := g.bufs.Get().(*[]byte)
	defer g.bufs.Put(bp)
	buf := *bp
	rc := http.NewResponseController(w)
	for {
		n, rerr := body.Read(buf)
		if n > 0 {
			if _, err := w.Write(buf[:n]); err != nil {
				panic(http.ErrAbortHandler)
			}
			if err := rc.Flush(); err != nil {
				panic(http.ErrAbortHandler)
			}
		}
		if errors.Is(rerr, io.EOF) {
			return
		}
		if rerr != nil {
			panic(http.ErrAbortHandler)
		}
	}
}

// forwardHeaders copies the request headers on the allowlist and sets
// Accept-Encoding: identity, so nothing is compressed or decompressed on the
// way. It adds no credential. An absent User-Agent stays absent (an empty
// value tells the HTTP/3 client to send none).
func forwardHeaders(in http.Header) http.Header {
	out := make(http.Header, len(in)+1)
	for k, vv := range in {
		silo := strings.HasPrefix(k, "X-Silo-") || strings.HasPrefix(k, "Silo-")
		if forwardedHeaders[k] || silo && k != tokenHeader {
			out[k] = append([]string(nil), vv...)
		}
	}
	out.Set("Accept-Encoding", "identity")
	if _, ok := out["User-Agent"]; !ok {
		out["User-Agent"] = []string{""}
	}
	return out
}

// connectionTokens returns the header names a Connection header lists.
func connectionTokens(h http.Header) map[string]bool {
	var m map[string]bool
	for _, v := range h["Connection"] {
		for _, f := range strings.Split(v, ",") {
			if f = strings.TrimSpace(f); f != "" {
				if m == nil {
					m = map[string]bool{}
				}
				m[http.CanonicalHeaderKey(f)] = true
			}
		}
	}
	return m
}

func bodyAllowed(status int) bool {
	return status >= 200 && status != http.StatusNoContent && status != http.StatusNotModified
}

// validTarget accepts origin form, "/path" with an optional "?query", whose
// path has no dot segment, no empty segment except a trailing slash, and no
// segment that decodes to a slash, a backslash or a NUL.
func validTarget(target string) bool {
	if len(target) == 0 || target[0] != '/' || strings.HasPrefix(target, "//") || strings.ContainsAny(target, "#\\") {
		return false
	}
	for i := 0; i < len(target); i++ {
		if target[i] <= ' ' || target[i] >= 0x7f {
			return false
		}
	}
	path, _, _ := strings.Cut(target, "?")
	segs := strings.Split(path[1:], "/")
	for i, seg := range segs {
		if seg == "" {
			if i == len(segs)-1 {
				continue
			}
			return false
		}
		dec, err := url.PathUnescape(seg)
		if err != nil || dec == "." || dec == ".." || strings.ContainsAny(dec, "/\\\x00") {
			return false
		}
	}
	return true
}

// refuse answers a request the gateway does not carry and closes the connection.
func refuse(w http.ResponseWriter, status int) {
	h := w.Header()
	h.Set("Connection", "close")
	h.Set("Cache-Control", "no-store")
	h.Set("Content-Type", "text/plain; charset=utf-8")
	w.WriteHeader(status)
	_, _ = io.WriteString(w, http.StatusText(status)+"\n")
}

// gatewayError answers 502 when no response could be had from the server.
func gatewayError(w http.ResponseWriter, code string) {
	h := w.Header()
	h.Set(errorHeader, code)
	h.Set("Cache-Control", "no-store")
	h.Set("Content-Type", "text/plain; charset=utf-8")
	w.WriteHeader(http.StatusBadGateway)
	_, _ = io.WriteString(w, code+"\n")
}

// limitListener holds at most cap(slots) accepted connections open; Accept
// waits for a slot, or returns net.ErrClosed once the listener is closed.
type limitListener struct {
	net.Listener
	slots  chan struct{}
	closed chan struct{}
	once   sync.Once
}

func newLimitListener(ln net.Listener, n int) *limitListener {
	return &limitListener{Listener: ln, slots: make(chan struct{}, n), closed: make(chan struct{})}
}

func (l *limitListener) Accept() (net.Conn, error) {
	select {
	case l.slots <- struct{}{}:
	case <-l.closed:
		return nil, net.ErrClosed
	}
	c, err := l.Listener.Accept()
	if err != nil {
		<-l.slots
		return nil, err
	}
	return &limitConn{Conn: c, release: func() { <-l.slots }}, nil
}

func (l *limitListener) Close() error {
	l.once.Do(func() { close(l.closed) })
	return l.Listener.Close()
}

type limitConn struct {
	net.Conn
	once    sync.Once
	release func()
}

func (c *limitConn) Close() error {
	err := c.Conn.Close()
	c.once.Do(c.release)
	return err
}
