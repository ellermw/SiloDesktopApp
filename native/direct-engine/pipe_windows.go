package main

import (
	"net"

	"github.com/tailscale/wireguard-go/ipc/namedpipe"
	"golang.org/x/sys/windows"
)

// Pipe buffer quotas. The output side holds one response chunk in flight
// while the app reads the previous one.
const (
	pipeInputBuffer  = 64 << 10
	pipeOutputBuffer = 256 << 10
)

// pipePath is the gateway's pipe for a validated gateway_pipe name.
func pipePath(name string) string { return `\\.\pipe\` + name }

// listenPipe creates \\.\pipe\<name> as the first instance of that name
// (FILE_CREATE, so it fails when any process already holds the name), with
// remote clients refused (FILE_PIPE_REJECT_REMOTE_CLIENTS) and an access
// list that grants the current user, and nobody else, access. The access
// list is protected, so nothing is inherited into it; Administrators,
// SYSTEM, other users and the network cannot open the pipe. Objects without
// an integrity label get Medium with no write-up, so a Low or AppContainer
// process of the same user cannot open it for writing either.
func listenPipe(name string) (net.Listener, error) {
	tok := windows.GetCurrentProcessToken()
	user, err := tok.GetTokenUser()
	if err != nil {
		return nil, err
	}
	sd, err := windows.SecurityDescriptorFromString("D:P(A;;GA;;;" + user.User.Sid.String() + ")")
	if err != nil {
		return nil, err
	}
	c := namedpipe.ListenConfig{
		SecurityDescriptor: sd,
		InputBufferSize:    pipeInputBuffer,
		OutputBufferSize:   pipeOutputBuffer,
	}
	return c.Listen(pipePath(name))
}
