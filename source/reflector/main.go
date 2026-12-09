// Command reflector is Testgram's UDP/TCP relay for 1:1 calls (phoneConnection with a peer_tag).
package main

import (
	"log"
	"net"
	"os"
	"time"
)

func main() {
	addr := os.Getenv("REFLECTOR_UDP_ADDR")
	if addr == "" {
		addr = ":599"
	}
	conn, err := net.ListenPacket("udp", addr)
	if err != nil {
		log.Fatalf("listen udp %s: %v", addr, err)
	}
	r := NewReflector(conn, 2*time.Minute)

	if tcpAddr := os.Getenv("REFLECTOR_TCP_ADDR"); tcpAddr != "" {
		ln, err := net.Listen("tcp", tcpAddr)
		if err != nil {
			log.Fatalf("listen tcp %s: %v", tcpAddr, err)
		}
		log.Printf("reflector on tcp %s", tcpAddr)
		go func() {
			if err := r.ServeTCP(ln); err != nil {
				log.Printf("reflector tcp %s stopped: %v", tcpAddr, err)
			}
		}()
	}

	log.Printf("reflector on udp %s", addr)
	log.Fatal(r.Serve())
}
