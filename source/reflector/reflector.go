package main

import (
	"bytes"
	"encoding/binary"
	"errors"
	"io"
	"log"
	"net"
	"sync"
	"sync/atomic"
	"time"
)

// Reflector is the UDP/TCP relay Telegram lists as phoneConnection (with a peer_tag) next to
// its TURN servers, speaking tgcalls' v2 ReflectorPort protocol:
//
//	a client's tag  = peer_tag[0:12] + its own random 4 bytes
//	hello / ping    = [own tag 16][0xFF x12][0xFE][0xFF x3][u64 123], padded to 4 bytes
//	data            = [target tag 16][sender random 4][size u32 BE][payload], padded to 4 bytes
//
// Over TCP, each packet uses WebRTC RFC 4571 2-byte big-endian uint16 length-prefixed framing
// ([uint16 BE len][payload], max 65535 bytes).
//
// The reflector learns where every (peer_tag[0:12], random) lives from what it sends, echoes
// hellos (any packet carrying the client's peer_tag makes its port ready), and forwards data
// packets unchanged to the client whose tag they name: the receiving client checks only the
// first 12 bytes and reads the sender's random tag at offset 16.
type Reflector struct {
	conn       net.PacketConn
	idleTTL    time.Duration
	expireOnce sync.Once

	mu    sync.Mutex
	peers map[peerKey]*peerEntry

	Forwarded atomic.Uint64
	Hellos    atomic.Uint64
	Dropped   atomic.Uint64
}

type peerKey struct {
	tag    [12]byte
	random [4]byte
}

type tcpPeer struct {
	conn     net.Conn
	mu       sync.Mutex
	writeBuf []byte
}

func (tp *tcpPeer) writePacket(p []byte) error {
	if len(p) > maxTCPPacket {
		return errors.New("reflector tcp packet exceeds 65535 bytes")
	}
	tp.mu.Lock()
	defer tp.mu.Unlock()
	need := 2 + len(p)
	if cap(tp.writeBuf) < need {
		tp.writeBuf = make([]byte, need)
	}
	frame := tp.writeBuf[:need]
	binary.BigEndian.PutUint16(frame[:2], uint16(len(p)))
	copy(frame[2:], p)
	_ = tp.conn.SetWriteDeadline(time.Now().Add(5 * time.Second))
	_, err := tp.conn.Write(frame)
	return err
}

type peerEntry struct {
	udpAddr  net.Addr
	tcp      *tcpPeer
	lastSeen time.Time
}

const (
	tagSize      = 16
	headerSize   = tagSize + 4 + 4
	maxPacket    = 1 << 16
	maxTCPPacket = 65535
)

var specialMarker = bytes.Repeat([]byte{0xff}, 12)

func NewReflector(conn net.PacketConn, idleTTL time.Duration) *Reflector {
	return &Reflector{conn: conn, idleTTL: idleTTL, peers: map[peerKey]*peerEntry{}}
}

func (r *Reflector) startExpire() {
	if r.idleTTL <= 0 {
		return
	}
	r.expireOnce.Do(func() {
		go r.expireLoop()
	})
}

// Serve reads UDP packets until the socket is closed.
func (r *Reflector) Serve() error {
	r.startExpire()
	buf := make([]byte, maxPacket)
	for {
		n, addr, err := r.conn.ReadFrom(buf)
		if err != nil {
			return err
		}
		r.handle(buf[:n], addr, nil)
	}
}

// ServeTCP accepts TCP connections using RFC 4571 2-byte big-endian length framing until ln is closed.
func (r *Reflector) ServeTCP(ln net.Listener) error {
	r.startExpire()
	for {
		conn, err := ln.Accept()
		if err != nil {
			return err
		}
		go r.serveTCPConn(conn)
	}
}

func (r *Reflector) serveTCPConn(conn net.Conn) {
	tp := &tcpPeer{conn: conn}
	defer func() {
		_ = conn.Close()
		r.removeTCPPeer(tp)
	}()

	var hdr [2]byte
	buf := make([]byte, maxTCPPacket)
	for {
		if r.idleTTL > 0 {
			_ = conn.SetReadDeadline(time.Now().Add(r.idleTTL))
		}
		if _, err := io.ReadFull(conn, hdr[:]); err != nil {
			return
		}
		n := int(binary.BigEndian.Uint16(hdr[:]))
		if n == 0 {
			r.Dropped.Add(1)
			continue
		}
		if _, err := io.ReadFull(conn, buf[:n]); err != nil {
			return
		}
		r.handle(buf[:n], nil, tp)
	}
}

func (r *Reflector) handle(p []byte, fromUDP net.Addr, fromTCP *tcpPeer) {
	if len(p) < tagSize {
		r.Dropped.Add(1)
		return
	}
	var key peerKey
	copy(key.tag[:], p[0:12])

	// A hello (or keepalive ping) carries the sender's own tag first.
	if len(p) >= tagSize+12 && bytes.Equal(p[tagSize:tagSize+12], specialMarker) {
		copy(key.random[:], p[12:16])
		r.remember(key, fromUDP, fromTCP)
		r.Hellos.Add(1)
		_ = r.sendTo(fromUDP, fromTCP, p)
		return
	}

	if len(p) < headerSize {
		r.Dropped.Add(1)
		return
	}
	sender := key
	copy(sender.random[:], p[16:20])
	r.remember(sender, fromUDP, fromTCP)

	target := key
	copy(target.random[:], p[12:16])
	r.mu.Lock()
	var destUDP net.Addr
	var destTCP *tcpPeer
	if dest := r.peers[target]; dest != nil {
		destUDP = dest.udpAddr
		destTCP = dest.tcp
	}
	r.mu.Unlock()
	if destUDP == nil && destTCP == nil {
		r.Dropped.Add(1)
		return
	}
	if err := r.sendTo(destUDP, destTCP, p); err == nil {
		r.Forwarded.Add(1)
	}
}

func (r *Reflector) sendTo(udpAddr net.Addr, tp *tcpPeer, p []byte) error {
	if tp != nil {
		return tp.writePacket(p)
	}
	if udpAddr != nil && r.conn != nil {
		_, err := r.conn.WriteTo(p, udpAddr)
		return err
	}
	return errors.New("reflector peer has no transport")
}

func (r *Reflector) remember(key peerKey, udpAddr net.Addr, tp *tcpPeer) {
	r.mu.Lock()
	e := r.peers[key]
	if e == nil {
		e = &peerEntry{}
		r.peers[key] = e
	}
	e.udpAddr = udpAddr
	e.tcp = tp
	e.lastSeen = time.Now()
	r.mu.Unlock()
}

func (r *Reflector) removeTCPPeer(tp *tcpPeer) {
	r.mu.Lock()
	for k, e := range r.peers {
		if e.tcp == tp {
			delete(r.peers, k)
		}
	}
	r.mu.Unlock()
}

func (r *Reflector) expireLoop() {
	interval := r.idleTTL / 2
	if interval <= 0 {
		interval = time.Second
	}
	ticker := time.NewTicker(interval)
	defer ticker.Stop()
	for range ticker.C {
		cutoff := time.Now().Add(-r.idleTTL)
		var staleTCP []*tcpPeer
		r.mu.Lock()
		for k, e := range r.peers {
			if e.lastSeen.Before(cutoff) {
				if e.tcp != nil {
					staleTCP = append(staleTCP, e.tcp)
				}
				delete(r.peers, k)
			}
		}
		n := len(r.peers)
		r.mu.Unlock()
		for _, tp := range staleTCP {
			_ = tp.conn.Close()
		}
		if n > 0 {
			log.Printf("reflector: %d peers, %d forwarded, %d hellos, %d dropped", n, r.Forwarded.Load(), r.Hellos.Load(), r.Dropped.Load())
		}
	}
}
