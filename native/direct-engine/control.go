package main

import (
	"bufio"
	"bytes"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/darthShadow/shunpike/coordination/protocol"
	"github.com/darthShadow/shunpike/engine"
)

// The control protocol: one JSON object per line on standard input and output.
const (
	controlProtocol = 1
	// maxLineBytes bounds one control line, not counting its line ending.
	maxLineBytes = 65536
	// These bound the inputs the contract leaves open, so no member can make
	// the helper hold large values.
	maxCoordinationURL = 2048
	maxAuthority       = 262 // a 253-byte name, a colon and a port, or a bracketed IPv6 literal
	maxTicket          = 8192
	maxSTUNServers     = 16
	maxSTUNServer      = 261
	maxPipeName        = 128
	maxPingID          = 128
)

// Error codes of the error event.
const (
	codeBadRequest     = "bad_request"
	codeAlreadyStarted = "already_started"
	codeBindFailed     = "bind_failed"
	codeEngineFailed   = "engine_failed"
)

// controlError is a refused control message. Its message is a fixed text that
// never quotes the input, so no secret can reach the error event.
type controlError struct {
	code string
	msg  string
}

func (e *controlError) Error() string { return e.code + ": " + e.msg }

func badRequest(msg string) *controlError { return &controlError{code: codeBadRequest, msg: msg} }

// members lists, for each op, the members a message may carry. Both halves
// ship together, so anything else is refused.
var members = map[string]map[string]bool{
	"start": set("op", "protocol", "coordination_url", "authority", "node_private_key", "host", "stun_servers",
		"gateway_pipe", "gateway_token", "policy", "port_mapping", "ticket"),
	"ticket": set("op", "ticket"),
	"update": set("op", "host", "policy", "stun_servers"),
	"ping":   set("op", "id"),
	"stop":   set("op"),
}

// nestedMembers lists the members of the object-valued members.
var nestedMembers = map[string]map[string]bool{
	"host":   set("node_key", "tls_pin"),
	"policy": set("ack_decimation", "receive_window_mib"),
}

func set(names ...string) map[string]bool {
	m := make(map[string]bool, len(names))
	for _, n := range names {
		m[n] = true
	}
	return m
}

// rawMessage is one control message as decoded. A member that is absent or
// null decodes to a nil pointer.
type rawMessage struct {
	Op              *string         `json:"op"`
	Protocol        *int            `json:"protocol"`
	CoordinationURL *string         `json:"coordination_url"`
	Authority       *string         `json:"authority"`
	NodePrivateKey  *string         `json:"node_private_key"`
	Host            *rawHost        `json:"host"`
	STUNServers     *[]string       `json:"stun_servers"`
	GatewayPipe     *string         `json:"gateway_pipe"`
	GatewayToken    *string         `json:"gateway_token"`
	Policy          *rawPolicy      `json:"policy"`
	PortMapping     *bool           `json:"port_mapping"`
	Ticket          *string         `json:"ticket"`
	ID              json.RawMessage `json:"id"`
}

type rawHost struct {
	NodeKey *string `json:"node_key"`
	TLSPin  *string `json:"tls_pin"`
}

type rawPolicy struct {
	ACKDecimation    *bool `json:"ack_decimation"`
	ReceiveWindowMiB *int  `json:"receive_window_mib"`
}

// hostSpec is the API host the gateway reaches: its node key and the SPKI pin
// that authenticates its TLS on the direct path.
type hostSpec struct {
	nodeKey protocol.NodeKey
	pin     string
}

// policySpec is the transport advice from the capability document. A nil
// member keeps the module's client default.
type policySpec struct {
	ackDecimation    *bool
	receiveWindowMiB *int
}

// startRequest is a validated start message.
type startRequest struct {
	coordinationURL *url.URL
	authority       string
	privateKey      engine.NodePrivate
	host            hostSpec
	stunServers     []string
	gatewayPipe     string
	gatewayToken    string
	policy          policySpec
	portMapping     bool
	ticket          string // empty when the start carries none
}

// updateRequest is a validated update message. A nil member is unchanged.
type updateRequest struct {
	host        *hostSpec
	policy      *policySpec
	stunServers *[]string
}

// decodeMessage checks the member names exactly (no unknown member, no
// duplicate, no case folding, which encoding/json would otherwise allow) and
// then decodes the message.
func decodeMessage(line []byte) (rawMessage, string, *controlError) {
	var m rawMessage
	names, cerr := memberNames(line)
	if cerr != nil {
		return m, "", cerr
	}
	if !names["op"] {
		return m, "", badRequest("op is required")
	}
	d := json.NewDecoder(bytes.NewReader(line))
	d.DisallowUnknownFields()
	if d.Decode(&m) != nil {
		// The decoder's text can quote input, so it is not passed on.
		return m, "", badRequest("a member has the wrong type")
	}
	if m.Op == nil {
		return m, "", badRequest("op is required")
	}
	allowed, ok := members[*m.Op]
	if !ok {
		return m, "", badRequest("unknown op")
	}
	for n := range names {
		if !allowed[n] {
			return m, "", badRequest("unknown member for this op")
		}
	}
	return m, *m.Op, nil
}

// memberNames returns the top-level member names of one JSON object and
// checks the names of the nested objects host and policy.
func memberNames(line []byte) (map[string]bool, *controlError) {
	malformed := badRequest("a control message must be one JSON object")
	d := json.NewDecoder(bytes.NewReader(line))
	d.UseNumber()
	names, cerr := objectNames(d, nil, malformed)
	if cerr != nil {
		return nil, cerr
	}
	if _, err := d.Token(); !errors.Is(err, io.EOF) {
		return nil, malformed
	}
	return names, nil
}

// objectNames reads one object from d. With allowed nil, the names are
// returned for the caller to check, and host and policy values are checked
// against nestedMembers; otherwise each name must be in allowed.
func objectNames(d *json.Decoder, allowed map[string]bool, malformed *controlError) (map[string]bool, *controlError) {
	tok, err := d.Token()
	if err != nil || tok != json.Delim('{') {
		return nil, malformed
	}
	names := map[string]bool{}
	for d.More() {
		tok, err := d.Token()
		name, ok := tok.(string)
		if err != nil || !ok {
			return nil, malformed
		}
		if names[name] {
			return nil, badRequest("a member appears twice")
		}
		names[name] = true
		if allowed != nil && !allowed[name] {
			return nil, badRequest("unknown member")
		}
		var raw json.RawMessage
		if err := d.Decode(&raw); err != nil {
			return nil, malformed
		}
		if nested, ok := nestedMembers[name]; ok && allowed == nil {
			if t := bytes.TrimSpace(raw); len(t) > 0 && t[0] == '{' {
				if _, cerr := objectNames(json.NewDecoder(bytes.NewReader(t)), nested, malformed); cerr != nil {
					return nil, cerr
				}
			}
		}
	}
	if tok, err := d.Token(); err != nil || tok != json.Delim('}') {
		return nil, malformed
	}
	return names, nil
}

func parseStart(m rawMessage) (startRequest, *controlError) {
	var s startRequest
	if m.Protocol == nil || *m.Protocol != controlProtocol {
		return s, badRequest("protocol must be 1")
	}
	if m.CoordinationURL == nil {
		return s, badRequest("coordination_url is required")
	}
	u, err := parseCoordinationURL(*m.CoordinationURL)
	if err != nil {
		return s, err
	}
	s.coordinationURL = u
	if m.Authority == nil {
		return s, badRequest("authority is required")
	}
	if s.authority, err = parseAuthority(*m.Authority); err != nil {
		return s, err
	}
	if m.NodePrivateKey == nil {
		return s, badRequest("node_private_key is required")
	}
	if s.privateKey, err = parseNodePrivate(*m.NodePrivateKey); err != nil {
		return s, err
	}
	if m.Host == nil {
		return s, badRequest("host is required")
	}
	if s.host, err = parseHost(*m.Host); err != nil {
		return s, err
	}
	if s.host.nodeKey == s.privateKey.Public() {
		return s, badRequest("host.node_key must differ from this node's key")
	}
	if m.STUNServers != nil {
		if s.stunServers, err = parseSTUNServers(*m.STUNServers); err != nil {
			return s, err
		}
	}
	if m.GatewayPipe == nil {
		return s, badRequest("gateway_pipe is required")
	}
	if s.gatewayPipe, err = parsePipeName(*m.GatewayPipe); err != nil {
		return s, err
	}
	if m.GatewayToken == nil || !isHex(*m.GatewayToken, 64) {
		return s, badRequest("gateway_token must be 64 hex digits")
	}
	s.gatewayToken = *m.GatewayToken
	if m.Policy != nil {
		if s.policy, err = parsePolicy(*m.Policy); err != nil {
			return s, err
		}
	}
	if m.PortMapping != nil {
		s.portMapping = *m.PortMapping
	}
	if m.Ticket != nil {
		if s.ticket, err = parseTicket(*m.Ticket); err != nil {
			return s, err
		}
	}
	return s, nil
}

func parseUpdate(m rawMessage) (updateRequest, *controlError) {
	var u updateRequest
	if m.Host != nil {
		h, err := parseHost(*m.Host)
		if err != nil {
			return u, err
		}
		u.host = &h
	}
	if m.Policy != nil {
		p, err := parsePolicy(*m.Policy)
		if err != nil {
			return u, err
		}
		u.policy = &p
	}
	if m.STUNServers != nil {
		s, err := parseSTUNServers(*m.STUNServers)
		if err != nil {
			return u, err
		}
		u.stunServers = &s
	}
	return u, nil
}

// parsePingID accepts a JSON string of at most 128 bytes or an integer, and
// returns it re-encoded.
func parsePingID(id json.RawMessage) (json.RawMessage, *controlError) {
	bad := badRequest("id must be a string of at most 128 bytes or an integer")
	t := bytes.TrimSpace(id)
	if len(t) == 0 {
		return nil, bad
	}
	if t[0] == '"' {
		var s string
		if json.Unmarshal(t, &s) != nil || len(s) > maxPingID {
			return nil, bad
		}
		b, _ := json.Marshal(s)
		return b, nil
	}
	n, err := strconv.ParseInt(string(t), 10, 64)
	if err != nil {
		return nil, bad
	}
	return strconv.AppendInt(nil, n, 10), nil
}

func hasControlOrSpace(s string) bool {
	for i := 0; i < len(s); i++ {
		if s[i] <= ' ' || s[i] >= 0x7f {
			return true
		}
	}
	return false
}

// parseCoordinationURL accepts an absolute https URL with a host and no user
// information, query or fragment, and refuses the characters that would let
// one string mean two URLs.
func parseCoordinationURL(raw string) (*url.URL, *controlError) {
	bad := badRequest("coordination_url must be an absolute https URL without user information, query or fragment")
	if raw == "" || len(raw) > maxCoordinationURL || strings.ContainsAny(raw, "?#\\") || hasControlOrSpace(raw) {
		return nil, bad
	}
	u, err := url.Parse(raw)
	if err != nil || u.Scheme != "https" || !strings.HasPrefix(raw, "https://") || u.Opaque != "" || u.User != nil ||
		u.Host == "" || u.Hostname() == "" || u.RawQuery != "" || u.ForceQuery || u.Fragment != "" || !validPort(u.Port()) {
		return nil, bad
	}
	return u, nil
}

// parseAuthority accepts host or host:port, the saved base URL's authority.
func parseAuthority(a string) (string, *controlError) {
	bad := badRequest("authority must be a host with an optional port")
	if a == "" || len(a) > maxAuthority || strings.ContainsAny(a, "/?#@\\%") || hasControlOrSpace(a) {
		return "", bad
	}
	u, err := url.Parse("https://" + a)
	if err != nil || u.Host != a || u.Hostname() == "" || u.Path != "" || !validPort(u.Port()) || strings.HasSuffix(a, ":") {
		return "", bad
	}
	return a, nil
}

func validPort(p string) bool {
	if p == "" {
		return true
	}
	n, err := strconv.Atoi(p)
	return err == nil && n >= 1 && n <= 65535 && strconv.Itoa(n) == p
}

// parsePipeName accepts the app's random pipe name: letters, digits, '.',
// '-' and '_' only, so it cannot name a path or another namespace.
func parsePipeName(s string) (string, *controlError) {
	bad := badRequest("gateway_pipe must hold 1 to 128 letters, digits, '.', '-' or '_'")
	if s == "" || len(s) > maxPipeName {
		return "", bad
	}
	for i := 0; i < len(s); i++ {
		c := s[i]
		if !('a' <= c && c <= 'z' || 'A' <= c && c <= 'Z' || '0' <= c && c <= '9' || c == '.' || c == '-' || c == '_') {
			return "", bad
		}
	}
	return s, nil
}

func parseNodePrivate(s string) (engine.NodePrivate, *controlError) {
	bad := badRequest("node_private_key must be 64 hex digits and not zero")
	if !isHex(s, 64) {
		return engine.NodePrivate{}, bad
	}
	var b [32]byte
	if _, err := hex.Decode(b[:], []byte(s)); err != nil || b == [32]byte{} {
		return engine.NodePrivate{}, bad
	}
	k := engine.NodePrivateFromBytes(b)
	clear(b[:])
	return k, nil
}

func parseHost(h rawHost) (hostSpec, *controlError) {
	var s hostSpec
	if h.NodeKey == nil || s.nodeKey.UnmarshalText([]byte(*h.NodeKey)) != nil || s.nodeKey.IsZero() {
		return s, badRequest(`host.node_key must be "nodekey:" and 64 lowercase hex digits, not zero`)
	}
	if h.TLSPin == nil || !validPin(*h.TLSPin) {
		return s, badRequest("host.tls_pin must be the base64 SHA-256 of a SubjectPublicKeyInfo")
	}
	s.pin = *h.TLSPin
	return s, nil
}

// validPin accepts the canonical standard base64 text of 32 bytes.
func validPin(pin string) bool {
	b, err := base64.StdEncoding.DecodeString(pin)
	return err == nil && len(b) == 32 && base64.StdEncoding.EncodeToString(b) == pin
}

func parseSTUNServers(list []string) ([]string, *controlError) {
	if len(list) > maxSTUNServers {
		return nil, badRequest("stun_servers holds at most 16 entries")
	}
	out := make([]string, 0, len(list))
	for _, s := range list {
		host, port, err := net.SplitHostPort(s)
		if err != nil || port == "" || !validPort(port) || len(s) > maxSTUNServer || host == "" ||
			strings.ContainsAny(host, " /\\@?#%") || hasControlOrSpace(s) {
			return nil, badRequest("stun_servers entries must be host:port")
		}
		out = append(out, s)
	}
	return out, nil
}

func parsePolicy(p rawPolicy) (policySpec, *controlError) {
	if p.ReceiveWindowMiB != nil && (*p.ReceiveWindowMiB < 4 || *p.ReceiveWindowMiB > 128) {
		return policySpec{}, badRequest("policy.receive_window_mib must be from 4 to 128")
	}
	return policySpec{ackDecimation: p.ACKDecimation, receiveWindowMiB: p.ReceiveWindowMiB}, nil
}

// parseTicket accepts a nonempty header value of visible ASCII. A ticket is a
// signed token; nothing else about it is the helper's to check.
func parseTicket(t string) (string, *controlError) {
	if t == "" || len(t) > maxTicket || hasControlOrSpace(t) {
		return "", badRequest("ticket must hold 1 to 8192 visible ASCII characters")
	}
	return t, nil
}

func isHex(s string, n int) bool {
	if len(s) != n {
		return false
	}
	for i := 0; i < len(s); i++ {
		c := s[i]
		if !('0' <= c && c <= '9' || 'a' <= c && c <= 'f' || 'A' <= c && c <= 'F') {
			return false
		}
	}
	return true
}

// lineReader reads control lines of at most maxLineBytes, not counting the
// line ending. A longer line is consumed to its end and reported as too long.
type lineReader struct {
	r *bufio.Reader
}

func newLineReader(r io.Reader) *lineReader {
	return &lineReader{r: bufio.NewReaderSize(r, maxLineBytes+2)}
}

// next returns the next line without its ending. tooLong reports a line over
// the limit, whose bytes are discarded. err is io.EOF once input ends; a last
// line without a line ending is returned before it.
func (l *lineReader) next() ([]byte, bool, error) {
	var line []byte
	tooLong := false
	for {
		chunk, err := l.r.ReadSlice('\n')
		if !tooLong {
			if len(line)+len(chunk) > maxLineBytes+2 {
				tooLong, line = true, nil
			} else {
				line = append(line, chunk...)
			}
		}
		if errors.Is(err, bufio.ErrBufferFull) {
			continue
		}
		if err != nil && len(line) == 0 && !tooLong {
			return nil, false, err
		}
		// A last line without a line ending is returned now; the next call
		// reads the end of input again.
		line = bytes.TrimSuffix(line, []byte("\n"))
		line = bytes.TrimSuffix(line, []byte("\r"))
		if len(line) > maxLineBytes {
			tooLong, line = true, nil
		}
		return line, tooLong, nil
	}
}

// Events, helper to app.
type (
	startedEvent struct {
		Ev                string   `json:"ev"`
		Protocol          int      `json:"protocol"`
		NodeKey           string   `json:"node_key"`
		UDPPort           int      `json:"udp_port"`
		EngineVersion     string   `json:"engine_version"`
		ProtocolRevisions []string `json:"protocol_revisions"`
	}
	pathEvent struct {
		Ev         string `json:"ev"`
		State      string `json:"state"`
		PortMapped bool   `json:"port_mapped"`
	}
	coordinationEvent struct {
		Ev           string `json:"ev"`
		State        string `json:"state"`
		Status       int    `json:"status,omitempty"`
		RetryAfterMS int64  `json:"retry_after_ms,omitempty"`
	}
	pongEvent struct {
		Ev string          `json:"ev"`
		ID json.RawMessage `json:"id"`
	}
	logEvent struct {
		Ev    string `json:"ev"`
		Level string `json:"level"`
		Msg   string `json:"msg"`
	}
	errorEvent struct {
		Ev   string `json:"ev"`
		Code string `json:"code"`
		Msg  string `json:"msg"`
	}
	stoppedEvent struct {
		Ev     string `json:"ev"`
		Reason string `json:"reason"`
	}
)

// maxQueuedEvents bounds the event queue for log events. Other events are
// always queued: they are few and the app must see each one.
const maxQueuedEvents = 1024

// emitter writes events, one JSON object per line, from its own goroutine.
// emit never blocks: when the queue holds maxQueuedEvents, a log event is
// dropped (and counted), any other event is still queued, so order is kept
// and nothing but diagnostics is lost to a slow or stuck reader.
type emitter struct {
	w       io.Writer
	mu      sync.Mutex
	queue   [][]byte
	dropped int
	closed  bool
	wake    chan struct{}
	done    chan struct{}
}

func newEmitter(w io.Writer) *emitter {
	e := &emitter{w: w, wake: make(chan struct{}, 1), done: make(chan struct{})}
	go e.writer()
	return e
}

func (e *emitter) writer() {
	defer close(e.done)
	broken := false
	for {
		e.mu.Lock()
		batch := e.queue
		e.queue = nil
		closed := e.closed
		e.mu.Unlock()
		for _, b := range batch {
			if !broken {
				if _, err := e.w.Write(b); err != nil {
					broken = true
				}
			}
		}
		if len(batch) > 0 {
			continue
		}
		if closed {
			return
		}
		<-e.wake
	}
}

func (e *emitter) emit(ev any) {
	b, err := json.Marshal(ev)
	if err != nil {
		return
	}
	b = append(b, '\n')
	_, isLog := ev.(logEvent)
	e.mu.Lock()
	if e.closed {
		e.mu.Unlock()
		return
	}
	if isLog {
		if len(e.queue) >= maxQueuedEvents {
			e.dropped++
			e.mu.Unlock()
			return
		}
		if e.dropped > 0 {
			note, _ := json.Marshal(logEvent{Ev: "log", Level: "warn", Msg: strconv.Itoa(e.dropped) + " log events dropped"})
			e.queue = append(e.queue, append(note, '\n'))
			e.dropped = 0
		}
	}
	e.queue = append(e.queue, b)
	e.mu.Unlock()
	select {
	case e.wake <- struct{}{}:
	default:
	}
}

// last queues ev as the final event and waits up to wait for the queue to
// be written. A stuck reader cannot hold the exit longer than that.
func (e *emitter) last(ev any, wait time.Duration) {
	e.mu.Lock()
	if e.dropped > 0 && !e.closed {
		note, _ := json.Marshal(logEvent{Ev: "log", Level: "warn", Msg: strconv.Itoa(e.dropped) + " log events dropped"})
		e.queue = append(e.queue, append(note, '\n'))
		e.dropped = 0
	}
	e.mu.Unlock()
	e.emit(ev)
	e.mu.Lock()
	e.closed = true
	e.mu.Unlock()
	select {
	case e.wake <- struct{}{}:
	default:
	}
	select {
	case <-e.done:
	case <-time.After(wait):
	}
}

func (e *emitter) fail(err *controlError) {
	e.emit(errorEvent{Ev: "error", Code: err.code, Msg: err.msg})
}
