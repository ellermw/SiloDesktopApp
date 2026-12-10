// Command SiloPlayer.DirectEngine runs the shunpike direct-connection engine
// for Silo Desktop Player. It speaks the control protocol of
// docs/direct-connections-client.md on standard input and output, keeps the
// engine registered with the server's coordination service, and serves a
// named-pipe HTTP gateway that carries media requests to the API host over
// the direct path.
//
// It takes no arguments and reads no configuration from the environment or
// from files: everything, secrets included, arrives on standard input.
package main

import (
	"os"
	"strings"
)

// keptEnvironment is what the app passes and the helper keeps. The Go
// runtime and the linked packages read other variables lazily (for example
// SSLKEYLOGFILE, which would make tailscale.com/net/tlsdial append TLS keys
// to a file, the proxy variables and TS_* debug knobs), so the helper drops
// everything else before it starts anything. Variables read during package
// initialization, before main, are the app's to keep out.
var keptEnvironment = []string{"SystemRoot", "windir", "TEMP", "TMP"}

func sanitizeEnvironment() {
	kept := map[string]string{}
	for _, kv := range os.Environ() {
		name, value, ok := strings.Cut(kv, "=")
		if !ok || name == "" {
			continue
		}
		for _, k := range keptEnvironment {
			if strings.EqualFold(name, k) {
				kept[k] = value
			}
		}
	}
	os.Clearenv()
	for k, v := range kept {
		_ = os.Setenv(k, v)
	}
}

func main() {
	if len(os.Args) > 1 {
		os.Exit(2)
	}
	sanitizeEnvironment()
	os.Exit(run(os.Stdin, os.Stdout, options{}))
}
