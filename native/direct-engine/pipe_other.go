//go:build !windows

package main

import (
	"errors"
	"net"
)

func pipePath(name string) string { return `\\.\pipe\` + name }

// listenPipe exists only on Windows; the helper ships only there.
func listenPipe(string) (net.Listener, error) {
	return nil, errors.New("the gateway pipe needs Windows")
}
