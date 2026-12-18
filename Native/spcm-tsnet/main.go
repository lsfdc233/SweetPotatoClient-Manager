// SPDX-License-Identifier: BSD-3-Clause
// Build with the Tailscale source tree checked out beside the Manager project.
// Lightweight userspace client based on tailscale.com/tsnet (no TUN, no service, no admin).
package main

import (
	"context"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"strconv"
	"strings"
	"time"

	"tailscale.com/tsnet"
)

type relaySpec struct {
	Local  int `json:"local"`
	Remote int `json:"remote"`
}

func out(format string, a ...any) {
	fmt.Printf(format+"\n", a...)
	_ = os.Stdout.Sync()
}

func main() {
	controlURL := flag.String("control-url", "", "Headscale control URL")
	stateDir := flag.String("state-dir", "", "persistent tsnet state directory")
	hostname := flag.String("hostname", "spcm-player", "node hostname")
	targetIP := flag.String("target-ip", "100.64.0.1", "tailnet target IP")
	bindIP := flag.String("bind-ip", "127.0.0.1", "local IP to bind relay listeners on")
	relayStr := flag.String("relays", "25555=25555,25565=25565", "comma-separated local=remote TCP relays")
	probeTarget := flag.String("probe-target", "100.64.0.1:25565", "tailnet TCP target to verify after READY")
	serve := flag.Bool("serve", false, "listen on the tailnet and forward to a local TCP target")
	listenPort := flag.Int("listen-port", 25565, "tailnet TCP port to listen on in serve mode")
	localTarget := flag.String("local-target", "127.0.0.1:25565", "local TCP target in serve mode")
	verbose := flag.Bool("v", false, "verbose tsnet logs")
	parentStdin := flag.Bool("parent-stdin", false, "exit when the parent closes stdin")
	flag.Parse()
	log.SetOutput(os.Stderr)
	if *stateDir == "" || *controlURL == "" {
		fmt.Fprintln(os.Stderr, "usage: spcm-tsnet -control-url URL -state-dir DIR [-hostname NAME] [-target-ip IP] [-relays local=remote,...]")
		os.Exit(2)
	}
	if err := os.MkdirAll(*stateDir, 0o700); err != nil {
		out("FATAL state_dir %q", err.Error())
		os.Exit(1)
	}
	relays := parseRelays(*relayStr)

	var s *tsnet.Server
	logf := func(format string, a ...any) {
		line := fmt.Sprintf(format, a...)
		out("LOG %s", line)
	}
	s = &tsnet.Server{
		ControlURL: *controlURL,
		Dir:        *stateDir,
		Hostname:   *hostname,
		UserLogf:   logf,
	}
	if *verbose {
		s.Logf = logf
	}
	out("START control=%s state=%s hostname=%s target=%s", *controlURL, *stateDir, *hostname, *targetIP)
	if err := s.Start(); err != nil {
		out("FATAL start %q", err.Error())
		os.Exit(1)
	}
	defer s.Close()

	if *parentStdin {
		// Closing stdin from the parent Manager terminates the lightweight client.
		go func() {
			_, _ = io.Copy(io.Discard, os.Stdin)
			out("PARENT_CLOSED")
			_ = s.Close()
			os.Exit(0)
		}()
	}

	lc, err := s.LocalClient()
	if err != nil {
		out("FATAL localclient %q", err.Error())
		os.Exit(1)
	}
	ctx := context.Background()
	lastState, lastAuth, lastIPs := "", "", ""
	relaysStarted := false
	serveStarted := false
	lastStatusAt := time.Time{}
	for {
		st, err := lc.Status(ctx)
		if err != nil {
			out("ERROR status %q", err.Error())
		} else {
			state := st.BackendState
			authURL := st.AuthURL
			ips := make([]string, 0, len(st.TailscaleIPs))
			for _, ip := range st.TailscaleIPs {
				if ip.IsValid() {
					ips = append(ips, ip.String())
				}
			}
			ipsText := strings.Join(ips, ",")
			if authURL != "" && authURL != lastAuth {
				out("AUTH_URL %s", authURL)
				lastAuth = authURL
			}
			if state != lastState || ipsText != lastIPs || authURL != lastAuth || time.Since(lastStatusAt) > 15*time.Second {
				payload := map[string]any{
					"state":      state,
					"auth_url":   authURL,
					"ips":        ips,
					"hostname":   *hostname,
					"target_ip":  *targetIP,
					"relays":     relays,
				}
				raw, _ := json.Marshal(payload)
				out("STATUS %s", raw)
				lastState, lastIPs, lastStatusAt = state, ipsText, time.Now()
			}
			if state == "Running" && len(ips) > 0 {
				if *serve {
					if !serveStarted {
						serveStarted = true
						if err := startServe(s, *listenPort, *localTarget); err == nil {
							out("READY ip=%s hostname=%s", ips[0], *hostname)
							out("SERVE_READY ip=%s listen=%d local=%s", ips[0], *listenPort, *localTarget)
						}
					}
				} else if !relaysStarted {
					relaysStarted = true
					startRelays(s, relays, *targetIP, *bindIP)
					out("READY ip=%s hostname=%s", ips[0], *hostname)
					go probeTargetConnectivity(s, *probeTarget)
				}
			} else if !*serve && relaysStarted && state != "Running" {
				relaysStarted = false
				out("NOT_READY state=%s", state)
			}
		}
		time.Sleep(750 * time.Millisecond)
	}
}

func startServe(s *tsnet.Server, listenPort int, localTarget string) error {
	ln, err := s.Listen("tcp", ":"+strconv.Itoa(listenPort))
	if err != nil {
		out("SERVE_ERROR listen=%d error=%q", listenPort, err.Error())
		return err
	}
	out("SERVE_OK listen=%d local=%s", listenPort, localTarget)
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				out("SERVE_ERROR accept=%q", err.Error())
				return
			}
			go forwardToLocal(c, localTarget)
		}
	}()
	return nil
}

func forwardToLocal(c net.Conn, localTarget string) {
	defer c.Close()
	d, err := net.DialTimeout("tcp", localTarget, 5*time.Second)
	if err != nil {
		out("SERVE_DIAL_ERROR target=%s error=%q", localTarget, err.Error())
		return
	}
	defer d.Close()
	done := make(chan struct{}, 2)
	go func() { _, _ = io.Copy(d, c); d.Close(); done <- struct{}{} }()
	go func() { _, _ = io.Copy(c, d); c.Close(); done <- struct{}{} }()
	<-done
	<-done
}

func probeTargetConnectivity(s *tsnet.Server, target string) {
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	c, err := s.Dial(ctx, "tcp", target)
	if err != nil {
		out("PROBE_ERROR target=%s error=%q", target, err.Error())
		return
	}
	_ = c.Close()
	out("PROBE_OK target=%s", target)
}

func parseRelays(text string) []relaySpec {
	var result []relaySpec
	for _, item := range strings.Split(text, ",") {
		item = strings.TrimSpace(item)
		if item == "" {
			continue
		}
		parts := strings.SplitN(item, "=", 2)
		local, err1 := strconv.Atoi(strings.TrimSpace(parts[0]))
		remote := local
		var err2 error
		if len(parts) == 2 {
			remote, err2 = strconv.Atoi(strings.TrimSpace(parts[1]))
		}
		if err1 != nil || err2 != nil || local <= 0 || local > 65535 || remote <= 0 || remote > 65535 {
			out("RELAY_CONFIG_ERROR %s", item)
			continue
		}
		result = append(result, relaySpec{Local: local, Remote: remote})
	}
	return result
}

func startRelays(s *tsnet.Server, relays []relaySpec, targetIP, bindIP string) {
	for _, r := range relays {
		listenAddr := net.JoinHostPort(bindIP, strconv.Itoa(r.Local))
		ln, err := net.Listen("tcp", listenAddr)
		if err != nil {
			out("RELAY_ERROR local=%d remote=%d error=%q", r.Local, r.Remote, err.Error())
			continue
		}
		out("RELAY_OK local=%d remote=%d", r.Local, r.Remote)
		go func(r relaySpec, ln net.Listener) {
			for {
				c, err := ln.Accept()
				if err != nil {
					out("RELAY_ERROR local=%d error=%q", r.Local, err.Error())
					return
				}
				go func(c net.Conn) {
					defer c.Close()
					ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
					defer cancel()
					remoteAddr := net.JoinHostPort(targetIP, strconv.Itoa(r.Remote))
					d, err := s.Dial(ctx, "tcp", remoteAddr)
					if err != nil {
						out("RELAY_DIAL_ERROR local=%d remote=%d error=%q", r.Local, r.Remote, err.Error())
						return
					}
					defer d.Close()
					done := make(chan struct{}, 2)
					go func() { _, _ = io.Copy(d, c); d.Close(); done <- struct{}{} }()
					go func() { _, _ = io.Copy(c, d); c.Close(); done <- struct{}{} }()
					<-done
					<-done
				}(c)
			}
		}(r, ln)
	}
}
