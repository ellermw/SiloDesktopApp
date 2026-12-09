package main

import (
	"context"
	"crypto/tls"
	"io"
	"log"
	"log/slog"
	"net/http"
	"os"
	"runtime"
	"runtime/debug"
	"slices"
	"sync"
	"sync/atomic"
	"time"

	"github.com/darthShadow/shunpike/coordination/protocol"
	"github.com/darthShadow/shunpike/engine"
)

const (
	pathPollInterval = 250 * time.Millisecond
	// readyWait is the longest a request waits for the API host to be a
	// current peer with a confirmed direct path before the gateway answers
	// path_not_ready.
	readyWait      = 3 * time.Second
	readyPoll      = 50 * time.Millisecond
	stopFlushWait  = 2 * time.Second
	shunpikeModule = "github.com/darthShadow/shunpike"
	// memoryLimit is the Go memory limit the helper sets at start. A paused
	// stream can hold up to its connection's receive window: 1.5 times the
	// largest stream window (128 MiB), 192 MiB. An update can leave an old
	// connection draining beside a new one for a moment, so two windows, plus
	// 128 MiB for the engine, the gateway's 64 copy buffers (16 MiB) and the
	// runtime.
	memoryLimit = 2*192<<20 + 128<<20
)

// Path states.
const (
	pathNone   = "none"
	pathDirect = "direct"
)

// Stop reasons.
const (
	reasonStop        = "stop"
	reasonInputClosed = "input_closed"
	reasonFatal       = "fatal"
)

// options are seams for tests. The control protocol and the environment
// cannot set them; main passes the zero value.
type options struct {
	// coordTLS, when set, verifies the coordination service and signaling
	// instead of the system trust.
	coordTLS *tls.Config
	// staticNetwork disables the network monitor and port mapping.
	staticNetwork bool
	// headerTimeout replaces the gateway's wait for response headers.
	headerTimeout time.Duration
}

// node is the current engine, API host and HTTP/3 transport. A changed host
// or policy makes a new node on the same engine; new STUN servers make a new
// engine. Requests take the node once, so a swap never mixes two.
type node struct {
	engine *engine.Engine
	host   hostSpec
	policy policySpec
	tr     *directTransport
}

type helper struct {
	opts  options
	out   *emitter
	logs  *logSink
	fatal chan string

	mu       sync.Mutex
	started  bool
	start    startRequest
	stun     []string
	cur      atomic.Pointer[node]
	gw       *gateway
	coord    *coordinator
	pollStop chan struct{}
	pollDone chan struct{}
	stopping atomic.Bool
}

// run speaks the control protocol on in and out until stop, the end of in,
// or a fatal error, and returns the exit code.
func run(in io.Reader, out io.Writer, opts options) int {
	debug.SetMemoryLimit(memoryLimit)
	e := newEmitter(out)
	h := &helper{opts: opts, out: e, logs: newLogSink(e), fatal: make(chan string, 1)}
	log.SetFlags(0)
	log.SetOutput(stdLogWriter{h.logs})
	defer log.SetOutput(os.Stderr)
	type line struct {
		b       []byte
		tooLong bool
		err     error
	}
	lines := make(chan line)
	quit := make(chan struct{})
	defer close(quit)
	go func() {
		r := newLineReader(in)
		for {
			b, tooLong, err := r.next()
			select {
			case lines <- line{b, tooLong, err}:
			case <-quit:
				return
			}
			if err != nil {
				return
			}
		}
	}()
	for {
		select {
		case l := <-lines:
			if l.err != nil {
				return h.shutdown(reasonInputClosed)
			}
			if l.tooLong {
				e.fail(badRequest("a control line is longer than 65536 bytes"))
				continue
			}
			if len(l.b) == 0 {
				continue
			}
			if stop := h.handle(l.b); stop {
				return h.shutdown(reasonStop)
			}
		case msg := <-h.fatal:
			h.logs.log("error", msg)
			return h.shutdown(reasonFatal)
		}
	}
}

// handle runs one control message and reports whether it was stop.
func (h *helper) handle(line []byte) bool {
	m, op, err := decodeMessage(line)
	if err != nil {
		h.out.fail(err)
		return false
	}
	switch op {
	case "start":
		h.handleStart(m)
	case "ticket":
		h.handleTicket(m)
	case "update":
		h.handleUpdate(m)
	case "ping":
		id, err := parsePingID(m.ID)
		if err != nil {
			h.out.fail(err)
			return false
		}
		h.out.emit(pongEvent{Ev: "pong", ID: id})
	case "stop":
		return true
	}
	return false
}

func (h *helper) handleStart(m rawMessage) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if h.started {
		h.out.fail(&controlError{code: codeAlreadyStarted, msg: "start was already accepted"})
		return
	}
	s, cerr := parseStart(m)
	if cerr != nil {
		h.out.fail(cerr)
		return
	}
	h.logs.addSecret(s.gatewayToken)
	h.logs.addSecret(*m.NodePrivateKey)
	ln, err := listenPipe(s.gatewayPipe)
	if err != nil {
		h.out.fail(&controlError{code: codeBindFailed, msg: "the gateway pipe could not be created"})
		return
	}
	h.start = s
	h.stun = s.stunServers
	h.coord = newCoordinator(s.coordinationURL, h.opts.coordTLS, h.out, h.logs, func() protocol.NodeKey { return h.cur.Load().host.nodeKey })
	e, err := h.newEngine(s.stunServers)
	if err != nil {
		_ = ln.Close()
		h.out.fail(&controlError{code: codeEngineFailed, msg: "the engine did not start: " + h.logs.redact(err.Error())})
		return
	}
	h.cur.Store(&node{engine: e, host: s.host, policy: s.policy, tr: newDirectTransport(e, s.host, clientPolicy(s.policy))})
	h.gw = newGateway(ln, s.gatewayToken, s.authority, h)
	if h.opts.headerTimeout > 0 {
		h.gw.headerTimeout = h.opts.headerTimeout
	}
	go h.gw.serve()
	go func() {
		if err := <-h.gw.done; err != nil && !h.stopping.Load() {
			h.die("the gateway stopped: " + err.Error())
		}
	}()
	h.started = true
	h.out.emit(startedEvent{
		Ev:                "started",
		Protocol:          controlProtocol,
		NodeKey:           e.PublicKey().String(),
		UDPPort:           int(e.LocalPort()),
		EngineVersion:     engineVersion(),
		ProtocolRevisions: []string{protocol.Revision},
	})
	h.logs.openEngine()
	h.pollStop, h.pollDone = make(chan struct{}), make(chan struct{})
	go h.pollPath()
	if s.ticket != "" {
		h.coord.setTicket(s.ticket, e)
	}
}

func (h *helper) newEngine(stun []string) (*engine.Engine, error) {
	s := h.start
	return engine.New(context.Background(), engine.Config{
		PrivateKey: s.privateKey,
		Port:       0,
		Logger:     slog.New(engineHandler{h.logs}),
		Signaling: &engine.Signaling{
			// The server lists no regions and gives every host home region
			// 0; the coordinator names region 0 coordination_url + "/signal".
			RegionID: 0,
			Dial:     engine.WebSocketDialer(h.opts.coordTLS, h.coord.headers),
		},
		STUNServers: stun,
		PortMapping: s.portMapping && !h.opts.staticNetwork,
		// UDP segmentation offload stays off on Windows, as the module's
		// README advises.
		GSO:                runtime.GOOS != "windows",
		RelayedDataAllowed: nil, // relayed data is never allowed
		StaticNetwork:      h.opts.staticNetwork,
	})
}

func (h *helper) handleTicket(m rawMessage) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if !h.started {
		h.out.fail(badRequest("ticket before start"))
		return
	}
	if m.Ticket == nil {
		h.out.fail(badRequest("ticket is required"))
		return
	}
	t, err := parseTicket(*m.Ticket)
	if err != nil {
		h.out.fail(err)
		return
	}
	h.coord.setTicket(t, h.cur.Load().engine)
}

func (h *helper) handleUpdate(m rawMessage) {
	h.mu.Lock()
	defer h.mu.Unlock()
	if !h.started {
		h.out.fail(badRequest("update before start"))
		return
	}
	u, err := parseUpdate(m)
	if err != nil {
		h.out.fail(err)
		return
	}
	if u.host != nil && u.host.nodeKey == h.start.privateKey.Public() {
		h.out.fail(badRequest("host.node_key must differ from this node's key"))
		return
	}
	old := h.cur.Load()
	next := *old
	if u.host != nil {
		next.host = *u.host
	}
	if u.policy != nil {
		next.policy = *u.policy
	}
	newEngine := u.stunServers != nil && !slices.Equal(*u.stunServers, h.stun)
	hostChanged := next.host != old.host
	if newEngine {
		// The engine takes its STUN servers only at start, so new ones need
		// a new engine with the same node key. A failure keeps the old one.
		e, err := h.newEngine(*u.stunServers)
		if err != nil {
			h.out.fail(&controlError{code: codeEngineFailed, msg: "the engine did not restart: " + h.logs.redact(err.Error())})
			return
		}
		h.stun = *u.stunServers
		next.engine = e
	}
	if !newEngine && !hostChanged && samePolicy(next.policy, old.policy) {
		return
	}
	next.tr = newDirectTransport(next.engine, next.host, clientPolicy(next.policy))
	h.cur.Store(&next)
	// Requests on the old transport fail now with path_not_ready; the app
	// replans them.
	old.tr.close()
	if newEngine {
		h.coord.setEngine(next.engine)
		_ = old.engine.Close()
		h.logs.log("info", "engine restarted for new STUN servers")
	} else if hostChanged {
		h.coord.hostChanged()
	}
}

func samePolicy(a, b policySpec) bool {
	return eqPtr(a.ackDecimation, b.ackDecimation) && eqPtr(a.receiveWindowMiB, b.receiveWindowMiB)
}

func eqPtr[T comparable](a, b *T) bool {
	if a == nil || b == nil {
		return a == b
	}
	return *a == *b
}

// pathOf reports the path to the API host and whether the engine holds a
// router port mapping (an endpoint with source engine.SourcePortMapped). The
// engine's PathRelayed cannot occur, since relayed data is never allowed; it
// and PathNone are "none".
func pathOf(n *node) (string, bool) {
	state := pathNone
	if n.engine.IsPeer(n.host.nodeKey) && n.engine.Path(n.host.nodeKey).Class == engine.PathDirect {
		state = pathDirect
	}
	mapped := false
	if eps, err := n.engine.Endpoints(); err == nil {
		for _, ep := range eps {
			if ep.Source == engine.SourcePortMapped {
				mapped = true
				break
			}
		}
	}
	return state, mapped
}

// pollPath watches the engine, which has no notification of its own, and
// sends a path event on every change of either member.
func (h *helper) pollPath() {
	defer close(h.pollDone)
	tick := time.NewTicker(pathPollInterval)
	defer tick.Stop()
	first := true
	var last pathEvent
	for {
		state, mapped := pathOf(h.cur.Load())
		ev := pathEvent{Ev: "path", State: state, PortMapped: mapped}
		if first || ev != last {
			first, last = false, ev
			h.out.emit(ev)
		}
		select {
		case <-h.pollStop:
			return
		case <-tick.C:
		}
	}
}

func directPath(n *node) bool {
	return n.engine.IsPeer(n.host.nodeKey) && n.engine.Path(n.host.nodeKey).Class == engine.PathDirect
}

// ready implements upstream: it waits up to readyWait for the API host to be
// a current peer with a confirmed direct path.
func (h *helper) ready(ctx context.Context) error {
	deadline := time.Now().Add(readyWait)
	for {
		if h.stopping.Load() {
			return errStopping
		}
		if directPath(h.cur.Load()) {
			return nil
		}
		wait := time.Until(deadline)
		if wait <= 0 {
			return errPathNotReady
		}
		t := time.NewTimer(min(wait, readyPoll))
		select {
		case <-ctx.Done():
			t.Stop()
			return ctx.Err()
		case <-t.C:
		}
	}
}

func (h *helper) directNow() bool { return directPath(h.cur.Load()) }

func (h *helper) roundTrip(r *http.Request) (*http.Response, error) {
	if h.stopping.Load() {
		return nil, errStopping
	}
	return h.cur.Load().tr.RoundTrip(r)
}

// die asks the main loop to stop with reason fatal.
func (h *helper) die(msg string) {
	select {
	case h.fatal <- msg:
	default:
	}
}

// shutdown closes everything, writes stopped and returns the exit code.
func (h *helper) shutdown(reason string) int {
	h.stopping.Store(true)
	h.mu.Lock()
	defer h.mu.Unlock()
	if h.started {
		h.gw.close()
		h.coord.stop()
		close(h.pollStop)
		<-h.pollDone
		n := h.cur.Load()
		n.tr.close()
		if err := n.engine.Close(); err != nil {
			h.logs.log("warn", "engine close: "+err.Error())
		}
	}
	h.out.last(stoppedEvent{Ev: "stopped", Reason: reason}, stopFlushWait)
	if reason == reasonFatal {
		return 1
	}
	return 0
}

// engineVersion is the shunpike module version linked into this binary.
func engineVersion() string {
	if bi, ok := debug.ReadBuildInfo(); ok {
		for _, d := range bi.Deps {
			if d.Path == shunpikeModule {
				if d.Replace != nil {
					return d.Replace.Version
				}
				return d.Version
			}
		}
	}
	return "unknown"
}
