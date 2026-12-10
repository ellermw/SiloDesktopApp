package main

import (
	"bytes"
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/darthShadow/shunpike/coordination/protocol"
	"github.com/darthShadow/shunpike/engine"
)

// Coordination states.
const (
	coordOK           = "ok"
	coordRetrying     = "retrying"
	coordRejected     = "rejected"
	coordHostMismatch = "host_mismatch"
)

// The timeouts and retry schedule are the module client's
// (engine/coordclient/client.go): a registration request is bounded by
// fifteen seconds and a netmap request by protocol.NetmapRequestTimeout;
// after the n-th consecutive failure the loop waits one second doubling to
// thirty, never less than the service's Retry-After, capped at one minute.
const (
	registrationTimeout = 15 * time.Second
	retryDelay          = time.Second
	maxRetryDelay       = 30 * time.Second
	maxRetryAfter       = time.Minute
	drainLimit          = 4096
)

const ticketHeader = "Silo-Signaling-Ticket"

func retryWait(failures int, retryAfter time.Duration) time.Duration {
	wait := maxRetryDelay
	if failures < 6 {
		wait = min(retryDelay<<(failures-1), maxRetryDelay)
	}
	return max(wait, min(retryAfter, maxRetryAfter))
}

// parseRetryAfter reads a Retry-After value in seconds or as an HTTP date. It
// returns zero for an absent, malformed or past value.
func parseRetryAfter(v string, now time.Time) time.Duration {
	v = strings.TrimSpace(v)
	if v == "" {
		return 0
	}
	if secs, err := strconv.ParseUint(v, 10, 32); err == nil {
		return time.Duration(secs) * time.Second
	}
	if t, err := http.ParseTime(v); err == nil && t.After(now) {
		return t.Sub(now)
	}
	return 0
}

// statusError is a coordination request answered with a status it refuses.
type statusError struct {
	op         string
	code       int
	retryAfter time.Duration
}

func (e *statusError) Error() string { return fmt.Sprintf("%s: HTTP %d", e.op, e.code) }

// hostMismatchError is a netmap that is not this server's: it names regions,
// or none of its hosts is the host the app gave.
type hostMismatchError struct{ why string }

func (e *hostMismatchError) Error() string { return "netmap refused: " + e.why }

// coordinator is the helper's coordination loop. It is built on the engine's
// public surface (Registration, RegistrationChanged, SetRegions, SetPeers),
// as the module's coordclient is, but:
//   - it applies only the API host the app named and refuses a netmap with
//     regions (host_mismatch), where coordclient applies every host and
//     region a netmap names;
//   - it reports each failure with its status and the wait before the next
//     attempt, where coordclient logs background failures as text;
//   - it keeps trying after a failed first request, where coordclient.Run
//     returns;
//   - on 401 or 403 it reports rejected and asks again only after a new
//     ticket, and it leaves the peers to their lease, where coordclient
//     expires them;
//   - a new ticket makes a waiting loop ask again at once.
//
// One run is a registration, a netmap and then the two background loops
// (registration on change and every refresh_seconds, the netmap long poll).
// The first failure in a run ends it; the loop waits, then starts a new run.
type coordinator struct {
	base    string // coordination_url without a trailing slash
	http    *http.Client
	out     *emitter
	logs    *logSink
	hostKey func() protocol.NodeKey

	mu      sync.Mutex
	ticket  string
	engine  *engine.Engine
	regions *engine.Engine // the engine whose region was set
	running bool
	state   string
	status  int

	wake    chan struct{} // a new ticket
	restart chan struct{} // a new engine or host
	cancel  context.CancelFunc
	done    chan struct{}
}

// newCoordinator builds the loop's HTTP client: no proxy, no cookie jar, no
// redirects (a redirect would carry the ticket elsewhere), no compression,
// and the system trust unless a test passes tlsConfig.
func newCoordinator(base *url.URL, tlsConfig *tls.Config, out *emitter, logs *logSink, hostKey func() protocol.NodeKey) *coordinator {
	tr := &http.Transport{
		Proxy:                  nil,
		DisableCompression:     true,
		ForceAttemptHTTP2:      true,
		TLSHandshakeTimeout:    10 * time.Second,
		MaxResponseHeaderBytes: 64 << 10,
		IdleConnTimeout:        90 * time.Second,
	}
	if tlsConfig != nil {
		tr.TLSClientConfig = tlsConfig.Clone()
	}
	return &coordinator{
		base:    strings.TrimRight(base.String(), "/"),
		http:    &http.Client{Transport: tr, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }},
		out:     out,
		logs:    logs,
		hostKey: hostKey,
		wake:    make(chan struct{}, 1),
		restart: make(chan struct{}, 1),
		done:    make(chan struct{}),
	}
}

// headers returns the ticket header and nothing else. The engine's signaling
// dialer calls it for each WebSocket dial. The empty User-Agent stops
// net/http adding its own.
func (c *coordinator) headers(context.Context) (http.Header, error) {
	c.mu.Lock()
	t := c.ticket
	c.mu.Unlock()
	if t == "" {
		return nil, engine.ErrNoCredential
	}
	return http.Header{ticketHeader: {t}, "User-Agent": {""}}, nil
}

// setTicket replaces the ticket. The first ticket starts the loop; a later
// one makes a waiting loop ask again at once.
func (c *coordinator) setTicket(t string, e *engine.Engine) {
	c.mu.Lock()
	c.ticket = t
	c.logs.setTicket(t)
	start := !c.running
	if start {
		c.running = true
		c.engine = e
	}
	c.mu.Unlock()
	if start {
		ctx, cancel := context.WithCancel(context.Background())
		c.cancel = cancel
		go c.loop(ctx)
		return
	}
	signal(c.wake)
}

// setEngine moves the loop to a replacement engine.
func (c *coordinator) setEngine(e *engine.Engine) {
	c.mu.Lock()
	c.engine = e
	running := c.running
	c.mu.Unlock()
	if running {
		signal(c.restart)
	}
}

// hostChanged makes the loop fetch the netmap again for the new host.
func (c *coordinator) hostChanged() {
	c.mu.Lock()
	running := c.running
	c.mu.Unlock()
	if running {
		signal(c.restart)
	}
}

// stop ends the loop and waits for it.
func (c *coordinator) stop() {
	c.mu.Lock()
	running := c.running
	c.mu.Unlock()
	if running {
		c.cancel()
		<-c.done
	}
	c.http.CloseIdleConnections()
}

func signal(ch chan struct{}) {
	select {
	case ch <- struct{}{}:
	default:
	}
}

func drain(ch chan struct{}) {
	select {
	case <-ch:
	default:
	}
}

// healthy reports whether the last report was ok: the run that just ended had
// registered and held a netmap.
func (c *coordinator) healthy() bool {
	c.mu.Lock()
	defer c.mu.Unlock()
	return c.state == coordOK
}

// report emits a coordination event, except an ok that repeats the last one.
func (c *coordinator) report(state string, status int, wait time.Duration) {
	c.mu.Lock()
	same := state == coordOK && c.state == coordOK
	c.state, c.status = state, status
	c.mu.Unlock()
	if same {
		return
	}
	c.out.emit(coordinationEvent{Ev: "coordination", State: state, Status: status, RetryAfterMS: wait.Milliseconds()})
}

func (c *coordinator) loop(ctx context.Context) {
	defer close(c.done)
	failures := 0
	for ctx.Err() == nil {
		drain(c.wake)
		drain(c.restart)
		c.mu.Lock()
		e := c.engine
		c.mu.Unlock()
		err := c.run(ctx, e)
		if ctx.Err() != nil {
			return
		}
		if errors.Is(err, errRestart) {
			continue
		}
		if c.healthy() {
			// The run had reached ok, so this failure starts a new series.
			failures = 0
		}
		status, retryAfter := 0, time.Duration(0)
		if se, ok := errors.AsType[*statusError](err); ok {
			status, retryAfter = se.code, se.retryAfter
		}
		if status == http.StatusUnauthorized || status == http.StatusForbidden {
			// Ask again only with a new ticket. The peers keep their lease.
			failures = 0
			c.logs.log("warn", "coordination refused the ticket: "+err.Error())
			c.report(coordRejected, status, 0)
			select {
			case <-ctx.Done():
				return
			case <-c.wake:
			}
			continue
		}
		failures++
		wait := retryWait(failures, retryAfter)
		state := coordRetrying
		if _, ok := errors.AsType[*hostMismatchError](err); ok {
			state = coordHostMismatch
		}
		c.logs.log("warn", "coordination failed: "+err.Error())
		c.report(state, status, wait)
		timer := time.NewTimer(wait)
		select {
		case <-ctx.Done():
			timer.Stop()
			return
		case <-timer.C:
		case <-c.wake:
			timer.Stop()
			failures = 0
		case <-c.restart:
			timer.Stop()
			failures = 0
		}
	}
}

var errRestart = errors.New("coordination restarted")

// run is one run on engine e: registration, the first netmap, then the
// background loops until one fails, ctx ends or a restart is asked for.
func (c *coordinator) run(ctx context.Context, e *engine.Engine) error {
	c.mu.Lock()
	needRegions := c.regions != e
	c.mu.Unlock()
	if needRegions {
		// The server lists no regions and gives every host home region 0,
		// as the module's client then sets: region 0 at coordination_url
		// + "/signal".
		if err := e.SetRegions([]protocol.Region{{ID: 0, Code: "default", URL: c.base + "/signal"}}); err != nil {
			return fmt.Errorf("signaling region: %w", err)
		}
		c.mu.Lock()
		c.regions = e
		c.mu.Unlock()
	}
	reg, err := e.Registration()
	if err != nil {
		return fmt.Errorf("registration: %w", err)
	}
	if err := c.register(ctx, reg); err != nil {
		return err
	}
	version, refresh, err := c.netmap(ctx, e, "")
	if err != nil {
		return err
	}
	c.report(coordOK, 0, 0)

	runCtx, cancel := context.WithCancel(ctx)
	errc := make(chan error, 2)
	refreshes := make(chan time.Duration, 1)
	var wg sync.WaitGroup
	wg.Go(func() { errc <- c.registerLoop(runCtx, e, reg, refresh, refreshes) })
	wg.Go(func() { errc <- c.netmapLoop(runCtx, e, version, refreshes) })
	defer func() { cancel(); wg.Wait() }()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-c.restart:
		return errRestart
	case err := <-errc:
		return err
	}
}

func (c *coordinator) newRequest(ctx context.Context, method, target string, body io.Reader) (*http.Request, error) {
	req, err := http.NewRequestWithContext(ctx, method, target, body)
	if err != nil {
		return nil, err
	}
	h, err := c.headers(ctx)
	if err != nil {
		return nil, err
	}
	req.Header = h
	return req, nil
}

func check(op string, res *http.Response, ok bool) error {
	if !ok {
		return &statusError{op: op, code: res.StatusCode, retryAfter: parseRetryAfter(res.Header.Get("Retry-After"), time.Now())}
	}
	return nil
}

func (c *coordinator) register(ctx context.Context, reg protocol.Registration) error {
	body, err := json.Marshal(reg)
	if err != nil {
		return fmt.Errorf("registration: %w", err)
	}
	ctx, cancel := context.WithTimeout(ctx, registrationTimeout)
	defer cancel()
	req, err := c.newRequest(ctx, http.MethodPost, c.base+"/registration", bytes.NewReader(body))
	if err != nil {
		return fmt.Errorf("registration: %w", err)
	}
	req.Header.Set("Content-Type", "application/json")
	res, err := c.http.Do(req)
	if err != nil {
		return fmt.Errorf("registration: %w", err)
	}
	defer func() { _ = res.Body.Close() }()
	_, _ = io.Copy(io.Discard, io.LimitReader(res.Body, drainLimit))
	return check("registration", res, res.StatusCode >= 200 && res.StatusCode < 300)
}

// netmap requests the netmap, holding until it differs from version when
// version is not empty, applies it to e and returns its version and refresh
// interval.
func (c *coordinator) netmap(ctx context.Context, e *engine.Engine, version string) (string, time.Duration, error) {
	ctx, cancel := context.WithTimeout(ctx, protocol.NetmapRequestTimeout)
	defer cancel()
	start := time.Now()
	target := c.base + "/netmap"
	if version != "" {
		target += "?version=" + url.QueryEscape(version)
	}
	req, err := c.newRequest(ctx, http.MethodGet, target, nil)
	if err != nil {
		return "", 0, fmt.Errorf("netmap: %w", err)
	}
	res, err := c.http.Do(req)
	if err != nil {
		return "", 0, fmt.Errorf("netmap: %w", err)
	}
	defer func() { _ = res.Body.Close() }()
	if err := check("netmap", res, res.StatusCode == http.StatusOK); err != nil {
		_, _ = io.Copy(io.Discard, io.LimitReader(res.Body, drainLimit))
		return "", 0, err
	}
	nm, err := protocol.DecodeNetmap(res.Body)
	if err != nil {
		return "", 0, fmt.Errorf("netmap: %w", err)
	}
	if err := c.apply(e, nm, start); err != nil {
		return "", 0, err
	}
	// DecodeNetmap has refused a refresh below one second, so the interval the
	// register loop gives its ticker is positive.
	return nm.Version, time.Duration(nm.RefreshSeconds) * time.Second, nil
}

// apply gives the engine the API host, and only it. A netmap with regions is
// refused whole. A netmap whose hosts do not include the API host clears the
// peers and is reported as host_mismatch; an empty netmap clears them and is
// fine (the server lists the host only while it is available). The lease runs
// from start, the moment the request began.
func (c *coordinator) apply(e *engine.Engine, nm protocol.Netmap, start time.Time) error {
	if len(nm.Regions) > 0 {
		return &hostMismatchError{why: "it names signaling regions"}
	}
	key := c.hostKey()
	expires := start.Add(time.Duration(nm.LeaseSeconds) * time.Second)
	var peers []engine.Peer
	for _, h := range nm.Hosts {
		if h.NodeKey == key {
			peers = append(peers, engine.Peer{NodeKey: h.NodeKey, DiscoKey: h.DiscoKey, Endpoints: h.Endpoints, HomeRegion: h.HomeRegion, Expires: expires, Confirmation: h.Confirmation})
			break
		}
	}
	if err := e.SetPeers(peers); err != nil {
		return fmt.Errorf("apply netmap: %w", err)
	}
	if len(nm.Hosts) > 0 && len(peers) == 0 {
		return &hostMismatchError{why: "its host is not the host the app named"}
	}
	return nil
}

// registerLoop registers when the engine's registration changes and every
// refresh interval. last is the registration the service holds.
func (c *coordinator) registerLoop(ctx context.Context, e *engine.Engine, last protocol.Registration, interval time.Duration, refreshes <-chan time.Duration) error {
	tick := time.NewTicker(interval)
	defer tick.Stop()
	for {
		due := false
		select {
		case <-ctx.Done():
			return ctx.Err()
		case d := <-refreshes:
			if d != interval {
				interval = d
				tick.Reset(d)
			}
			continue
		case <-tick.C:
			due = true
		case <-e.RegistrationChanged():
		}
		reg, err := e.Registration()
		if err != nil {
			return fmt.Errorf("registration: %w", err)
		}
		if !due && sameRegistration(reg, last) {
			continue
		}
		if err := c.register(ctx, reg); err != nil {
			return err
		}
		last = reg
	}
}

func sameRegistration(a, b protocol.Registration) bool {
	return a.NodeKey == b.NodeKey && a.DiscoKey == b.DiscoKey && slices.Equal(a.Endpoints, b.Endpoints) && slices.Equal(a.Confirmations, b.Confirmations)
}

// netmapLoop long-polls the netmap and passes each refresh interval on.
func (c *coordinator) netmapLoop(ctx context.Context, e *engine.Engine, version string, refreshes chan time.Duration) error {
	for {
		v, refresh, err := c.netmap(ctx, e, version)
		if err != nil {
			return err
		}
		version = v
		select {
		case refreshes <- refresh:
		default:
			select {
			case <-refreshes:
			default:
			}
			refreshes <- refresh
		}
	}
}
