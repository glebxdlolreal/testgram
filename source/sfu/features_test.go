package main

import (
	"bytes"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/pion/rtcp"
	"github.com/pion/rtp"
	"github.com/pion/webrtc/v4"
)

func TestDualStack_NormalizePublicIPsAndTransportFromOffer(t *testing.T) {
	gotIPs := normalizePublicIPs([]string{
		" 203.0.113.1 ",
		"[2001:0db8:0000::1]",
		"::ffff:198.51.100.7",
		"[2001:db8::2]/[fd00::2]",
		"",
	})
	wantIPs := []string{"203.0.113.1", "2001:db8::1", "198.51.100.7", "2001:db8::2/fd00::2"}
	if len(gotIPs) != len(wantIPs) {
		t.Fatalf("normalizePublicIPs = %v, want %v", gotIPs, wantIPs)
	}
	for i := range wantIPs {
		if gotIPs[i] != wantIPs[i] {
			t.Fatalf("normalizePublicIPs[%d] = %q, want %q", i, gotIPs[i], wantIPs[i])
		}
	}

	offer := strings.Join([]string{
		"v=0",
		"o=- 1 2 IN IP4 127.0.0.1",
		"s=-",
		"t=0 0",
		"m=audio 9 UDP/TLS/RTP/SAVPF 111",
		"c=IN IP4 0.0.0.0",
		"a=mid:0",
		"a=ice-ufrag:testufrag",
		"a=ice-pwd:testpassword1234567890",
		"a=fingerprint:sha-256 aa:bb:cc:dd",
		"a=candidate:1 1 udp 2122260223 203.0.113.1 32000 typ host",
		"a=candidate:2 1 udp 2122194687 2001:0db8::1 32000 typ host",
		"a=candidate:3 1 udp 2122194687 [2001:db8::1] 32000 typ host", // duplicate after canonicalization
		"a=candidate:4 1 udp 2122129151 fe80::1%eth0 32000 typ host",  // link-local: should be skipped
		"a=candidate:5 1 udp 2122063615 ::ffff:198.51.100.9 32000 typ host",
		"a=candidate:6 1 udp 2122000000 :: 32000 typ host",            // unspecified: should be skipped
		"a=candidate:7 2 udp 2122260222 203.0.113.1 32001 typ host",   // component 2: should be skipped
		"m=video 9 UDP/TLS/RTP/SAVPF 100",
		"a=mid:1",
		"m=application 9 UDP/DTLS/SCTP webrtc-datachannel",
		"a=mid:2",
		"",
	}, "\r\n")

	tr, mids, err := TransportFromOffer(offer)
	if err != nil {
		t.Fatalf("TransportFromOffer: %v", err)
	}
	if len(mids) != 3 {
		t.Fatalf("mids = %v, want 3", mids)
	}
	wantCands := []string{"203.0.113.1", "2001:db8::1", "198.51.100.9"}
	if len(tr.Candidates) != len(wantCands) {
		t.Fatalf("candidates = %+v, want IPs %v", tr.Candidates, wantCands)
	}
	for i, wantIP := range wantCands {
		if tr.Candidates[i].IP != wantIP || tr.Candidates[i].Port != "32000" {
			t.Fatalf("candidate[%d] = %+v, want IP=%s Port=32000", i, tr.Candidates[i], wantIP)
		}
	}
}

func TestDualStack_ListenUDPAndSFUConfig(t *testing.T) {
	conn, err := listenUDP(":0")
	if err != nil {
		t.Fatalf("listenUDP(:0): %v", err)
	}
	defer conn.Close()

	s, err := NewSFU(Config{
		PublicIPs:       []string{"203.0.113.10", "[2001:db8::10]"},
		UDP:             conn,
		IncludeLoopback: true,
	})
	if err != nil {
		t.Fatalf("NewSFU dual-stack: %v", err)
	}
	c := newTGClient(t)
	params, err := ParseJoinParams(c.params)
	if err != nil {
		t.Fatal(err)
	}
	joined, err := s.Join(901, "dual", params)
	if err != nil {
		t.Fatalf("Join dual-stack: %v", err)
	}
	defer s.End(901)

	var sawV4 bool
	for _, cand := range joined.Transport.Candidates {
		if cand.IP == "203.0.113.10" {
			sawV4 = true
		}
	}
	if !sawV4 {
		t.Fatalf("expected IPv4 candidate 203.0.113.10, got %+v", joined.Transport.Candidates)
	}

	// Verify IPv6 UDP6 socket + IPv6 NAT1To1 rewrite works when IPv6 loopback is available.
	if conn6, err := net.ListenPacket("udp6", "[::1]:0"); err == nil {
		defer conn6.Close()
		s6, err := NewSFU(Config{
			PublicIPs:       []string{"[2001:0db8::10]"},
			UDP:             conn6,
			IncludeLoopback: true,
		})
		if err != nil {
			t.Fatalf("NewSFU udp6: %v", err)
		}
		joined6, err := s6.Join(902, "v6", params)
		if err != nil {
			t.Fatalf("Join udp6: %v", err)
		}
		defer s6.End(902)
		if len(joined6.Transport.Candidates) == 0 || joined6.Transport.Candidates[0].IP != "2001:db8::10" {
			t.Fatalf("udp6 candidates = %+v, want 2001:db8::10", joined6.Transport.Candidates)
		}
	}
}

type captureRTPWriter struct {
	mu   sync.Mutex
	pkts []rtp.Packet
}

func (w *captureRTPWriter) WriteRTP(header *rtp.Header, payload []byte) (int, error) {
	w.mu.Lock()
	defer w.mu.Unlock()
	w.pkts = append(w.pkts, rtp.Packet{
		Header:  header.Clone(),
		Payload: append([]byte(nil), payload...),
	})
	return header.MarshalSize() + len(payload), nil
}

func (w *captureRTPWriter) Write(b []byte) (int, error) { return len(b), nil }

func (w *captureRTPWriter) snapshot() []rtp.Packet {
	w.mu.Lock()
	defer w.mu.Unlock()
	out := make([]rtp.Packet, len(w.pkts))
	copy(out, w.pkts)
	return out
}

func TestRTPPacketCache_RingWrapSSRCCapAndConcurrency(t *testing.T) {
	cache := newRTPPacketCache(512, 3)

	// Empty slot 0 must not hit.
	if _, _, ok := cache.get(100, 0); ok {
		t.Fatal("empty cache returned packet for seq 0")
	}

	// Fill > 512 packets to verify ring wraparound and deep copy.
	payload := []byte{1, 2, 3, 4}
	for seq := uint16(0); seq < 520; seq++ {
		h := &rtp.Header{Version: 2, PayloadType: 100, SSRC: 100, SequenceNumber: seq, Timestamp: uint32(seq) * 3000}
		payload[0] = byte(seq)
		cache.put(h, payload)
		payload[0] = 0xff // mutate caller buffer immediately after put
	}
	for seq := uint16(0); seq < 8; seq++ {
		if _, _, ok := cache.get(100, seq); ok {
			t.Fatalf("overwritten seq %d should not be in 512-slot ring", seq)
		}
	}
	for seq := uint16(8); seq < 520; seq++ {
		h, p, ok := cache.get(100, seq)
		if !ok || h.SequenceNumber != seq || p[0] != byte(seq) {
			t.Fatalf("cache.get(100, %d) = (%+v, %v, %v)", seq, h, p, ok)
		}
	}

	// Verify SSRC cap evicts least-recently-used SSRC.
	cache.put(&rtp.Header{SSRC: 200, SequenceNumber: 1}, []byte{2})
	cache.put(&rtp.Header{SSRC: 300, SequenceNumber: 1}, []byte{3})
	cache.put(&rtp.Header{SSRC: 100, SequenceNumber: 521}, []byte{1}) // refresh SSRC 100
	cache.put(&rtp.Header{SSRC: 400, SequenceNumber: 1}, []byte{4})   // should evict SSRC 200 (oldest)
	if _, _, ok := cache.get(200, 1); ok {
		t.Fatal("expected oldest SSRC 200 to be evicted when exceeding maxSSRCs=3")
	}
	for _, ssrc := range []uint32{100, 300, 400} {
		seq := uint16(1)
		if ssrc == 100 {
			seq = 521
		}
		if _, _, ok := cache.get(ssrc, seq); !ok {
			t.Fatalf("expected SSRC %d to remain cached", ssrc)
		}
	}

	// Concurrency smoke test.
	var wg sync.WaitGroup
	for g := 0; g < 4; g++ {
		ssrc := uint32(1000 + g)
		wg.Add(1)
		go func() {
			defer wg.Done()
			for i := 0; i < 600; i++ {
				h := &rtp.Header{SSRC: ssrc, SequenceNumber: uint16(i)}
				cache.put(h, []byte{byte(i)})
				_, _, _ = cache.get(ssrc, uint16(i))
			}
		}()
	}
	wg.Wait()
}

func TestRTCPNACK_RetransmitsCachedPacketsWithoutRecachingAndUpdatesStats(t *testing.T) {
	call := &Call{ID: 55, participants: map[string]*Participant{}}
	ft := newForwardTrack("video-55-viewer", webrtc.RTPCodecTypeVideo)
	writer := &captureRTPWriter{}
	ft.writer = writer

	viewer := &Participant{
		Key:      "viewer",
		Source:   1111,
		call:     call,
		videoOut: ft,
	}
	call.participants["viewer"] = viewer

	// Forward 5 packets on SSRC 9001 and 2 packets on SSRC 9002.
	for seq := uint16(10); seq < 15; seq++ {
		h := &rtp.Header{Version: 2, PayloadType: 100, SSRC: 9001, SequenceNumber: seq, Timestamp: uint32(seq) * 3000}
		if !ft.write(h, []byte{0xaa, byte(seq)}) {
			t.Fatalf("write seq %d failed", seq)
		}
	}
	for seq := uint16(10); seq < 12; seq++ {
		h := &rtp.Header{Version: 2, PayloadType: 100, SSRC: 9002, SequenceNumber: seq, Timestamp: uint32(seq) * 3000}
		if !ft.write(h, []byte{0xbb, byte(seq)}) {
			t.Fatalf("write ssrc 9002 seq %d failed", seq)
		}
	}

	clockBefore := ft.cache.clock
	// Viewer NACKs seq 11, 13 (present) and 99 (missing) on SSRC 9001.
	nackPkt := &rtcp.TransportLayerNack{
		SenderSSRC: 1111,
		MediaSSRC:  9001,
		Nacks:      rtcp.NackPairsFromSequenceNumbers([]uint16{11, 13, 99}),
	}
	viewer.processRTCP([]rtcp.Packet{nackPkt}, viewer.videoOut)

	// Retransmitting must NOT re-cache (clock unchanged).
	if ft.cache.clock != clockBefore {
		t.Fatalf("retransmit modified cache clock: %d -> %d", clockBefore, ft.cache.clock)
	}
	if got := viewer.nackRetransmitted.Load(); got != 2 {
		t.Fatalf("nackRetransmitted = %d, want 2", got)
	}

	pkts := writer.snapshot()
	if len(pkts) != 9 { // 5 + 2 forwarded + 2 retransmitted
		t.Fatalf("total written packets = %d, want 9", len(pkts))
	}
	re1, re2 := pkts[7], pkts[8]
	if re1.SSRC != 9001 || re1.SequenceNumber != 11 || !bytes.Equal(re1.Payload, []byte{0xaa, 11}) {
		t.Fatalf("unexpected first retransmit: %+v %x", re1.Header, re1.Payload)
	}
	if re2.SSRC != 9001 || re2.SequenceNumber != 13 || !bytes.Equal(re2.Payload, []byte{0xaa, 13}) {
		t.Fatalf("unexpected second retransmit: %+v %x", re2.Header, re2.Payload)
	}
}

func TestRTCP_PLIAndFIRTriggerCameraKeyframe_AndEndToEndNACKOverWebRTC(t *testing.T) {
	s := newTestSFU(t)
	camera, viewer := newTGClientWith(t, true), newTGClientWith(t, true)
	join(t, s, 61, "camera", camera)
	join(t, s, 61, "viewer", viewer)
	defer s.End(61)

	waitFor(t, "both participants connected", func() bool {
		st := s.Stats(61)
		return len(st) == 2 && st[0].Connected && st[1].Connected
	})

	call := s.call(61, false)
	call.mu.RLock()
	camPart := call.participants["camera"]
	viewerPart := call.participants["viewer"]
	call.mu.RUnlock()

	// PLI for camera's base video SSRC triggers a keyframe request on the camera.
	beforePLI := camPart.keyframes.Load()
	viewerPart.processRTCP([]rtcp.Packet{
		&rtcp.PictureLossIndication{SenderSSRC: viewer.ssrc, MediaSSRC: camera.videoSsrc[0]},
	}, viewerPart.videoOut)
	if camPart.keyframes.Load() != beforePLI+1 {
		t.Fatalf("PLI did not trigger camera keyframe: before=%d after=%d", beforePLI, camPart.keyframes.Load())
	}

	// FIR targeting upper simulcast layer SSRC triggers keyframe for that layer.
	beforeLayer2 := camPart.layerPLIs[2].Load()
	viewerPart.processRTCP([]rtcp.Packet{
		&rtcp.FullIntraRequest{
			SenderSSRC: viewer.ssrc,
			FIR:        []rtcp.FIREntry{{SSRC: camera.videoSsrc[2], SequenceNumber: 1}},
		},
	}, viewerPart.videoOut)
	if camPart.layerPLIs[2].Load() != beforeLayer2+1 {
		t.Fatalf("FIR did not trigger layer 2 keyframe: before=%d after=%d", beforeLayer2, camPart.layerPLIs[2].Load())
	}

	// End-to-end NACK over real DTLS-SRTCP: seed viewer's audioOut cache with the
	// sender's declared SSRC (which pion routes RTCP to sender.Read for) and send a
	// real TransportLayerNack from the client's PeerConnection.
	var audioSenderSSRC uint32
	for _, sender := range viewerPart.pc.GetSenders() {
		if sender.Track() == viewerPart.audioOut {
			audioSenderSSRC = uint32(sender.GetParameters().Encodings[0].SSRC)
			break
		}
	}
	if audioSenderSSRC == 0 {
		t.Fatal("could not find viewer audio sender SSRC")
	}
	viewerPart.audioOut.write(
		&rtp.Header{Version: 2, PayloadType: opusPayloadType, SSRC: audioSenderSSRC, SequenceNumber: 4242, Timestamp: 9600},
		[]byte{0xf8, 0xff, 0xfe},
	)

	if err := viewer.pc.WriteRTCP([]rtcp.Packet{
		&rtcp.TransportLayerNack{
			SenderSSRC: viewer.ssrc,
			MediaSSRC:  audioSenderSSRC,
			Nacks:      rtcp.NackPairsFromSequenceNumbers([]uint16{4242}),
		},
	}); err != nil {
		t.Fatalf("viewer WriteRTCP NACK: %v", err)
	}

	waitFor(t, "end-to-end NACK retransmission counter in stats", func() bool {
		for _, st := range s.Stats(61) {
			if st.Key == "viewer" && st.NackRetransmitted >= 1 {
				return true
			}
		}
		return false
	})
}

func TestRecording_EndToEnd_MultiSpeakerOggOpusAndEndpoints(t *testing.T) {
	s := newTestSFU(t)
	srv := httptest.NewServer(NewAPIHandler(s))
	defer srv.Close()

	const callID = 77

	// Start recording before anyone joins (creates call if absent).
	startBody := `{"title":"Team Standup","video":false,"portrait":false}`
	resp, err := http.Post(fmt.Sprintf("%s/v1/calls/%d/record/start", srv.URL, callID), "application/json", strings.NewReader(startBody))
	if err != nil {
		t.Fatal(err)
	}
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("record/start status = %d, want 200", resp.StatusCode)
	}
	var started RecordingStartResult
	if err := json.NewDecoder(resp.Body).Decode(&started); err != nil {
		t.Fatal(err)
	}
	resp.Body.Close()
	if len(started.RecordingID) == 0 || started.StartedAt <= 0 || started.Title != "Team Standup" {
		t.Fatalf("unexpected start response: %+v", started)
	}
	if _, err := hex.DecodeString(started.RecordingID); err != nil {
		t.Fatalf("recording_id %q is not valid hex: %v", started.RecordingID, err)
	}

	// Duplicate start must return 409 Conflict.
	dupResp, err := http.Post(fmt.Sprintf("%s/v1/calls/%d/record/start", srv.URL, callID), "application/json", strings.NewReader("{}"))
	if err != nil {
		t.Fatal(err)
	}
	dupResp.Body.Close()
	if dupResp.StatusCode != http.StatusConflict {
		t.Fatalf("duplicate record/start status = %d, want 409", dupResp.StatusCode)
	}

	// Join two speakers and stream Opus packets from both concurrently.
	alice, bob := newTGClient(t), newTGClient(t)
	join(t, s, callID, "alice", alice)
	join(t, s, callID, "bob", bob)
	defer s.End(callID)

	stopTalk := make(chan struct{})
	go alice.speak(stopTalk)
	go bob.speak(stopTalk)

	waitFor(t, "both speakers' audio to flow through SFU", func() bool {
		return bob.count(alice.ssrc) >= 15 && alice.count(bob.ssrc) >= 15
	})
	close(stopTalk)

	// Stop recording via /v1 endpoint.
	stopResp, err := http.Post(fmt.Sprintf("%s/v1/calls/%d/record/stop", srv.URL, callID), "application/json", nil)
	if err != nil {
		t.Fatal(err)
	}
	if stopResp.StatusCode != http.StatusOK {
		t.Fatalf("record/stop status = %d, want 200", stopResp.StatusCode)
	}
	var stopped RecordingStopResult
	if err := json.NewDecoder(stopResp.Body).Decode(&stopped); err != nil {
		t.Fatal(err)
	}
	stopResp.Body.Close()

	wantPath := fmt.Sprintf("/v1/calls/%d/record/%s", callID, started.RecordingID)
	if stopped.RecordingID != started.RecordingID ||
		stopped.MimeType != "audio/ogg" ||
		stopped.DurationSeconds < 0 ||
		stopped.Size <= 0 ||
		stopped.Packets < 20 ||
		stopped.Title != "Team Standup" ||
		stopped.DownloadPath != wantPath {
		t.Fatalf("unexpected stop response: %+v", stopped)
	}

	// Stopping again when not recording must return 404.
	stopAgain, err := http.Post(fmt.Sprintf("%s/v1/calls/%d/record/stop", srv.URL, callID), "application/json", nil)
	if err != nil {
		t.Fatal(err)
	}
	stopAgain.Body.Close()
	if stopAgain.StatusCode != http.StatusNotFound {
		t.Fatalf("second record/stop status = %d, want 404", stopAgain.StatusCode)
	}

	// Download via download_path and verify valid Ogg/Opus container.
	dlResp, err := http.Get(srv.URL + stopped.DownloadPath)
	if err != nil {
		t.Fatal(err)
	}
	data, err := io.ReadAll(dlResp.Body)
	dlResp.Body.Close()
	if err != nil {
		t.Fatal(err)
	}
	if dlResp.StatusCode != http.StatusOK || dlResp.Header.Get("Content-Type") != "audio/ogg" {
		t.Fatalf("GET recording: status=%d content-type=%q", dlResp.StatusCode, dlResp.Header.Get("Content-Type"))
	}
	if int64(len(data)) != stopped.Size {
		t.Fatalf("downloaded %d bytes, stop reported %d", len(data), stopped.Size)
	}
	if !bytes.HasPrefix(data, []byte("OggS")) {
		t.Fatalf("recording does not start with OggS magic: %x", data[:min(16, len(data))])
	}
	if !bytes.Contains(data, []byte("OpusHead")) {
		t.Fatal("recording does not contain OpusHead identification header")
	}
	if !bytes.Contains(data, []byte("OpusTags")) {
		t.Fatal("recording does not contain OpusTags comment header")
	}
	if pages := bytes.Count(data, []byte("OggS")); pages < 22 {
		t.Fatalf("expected >= 22 OggS pages (headers + >=20 Opus packets), got %d", pages)
	}

	// Unprefixed alias GET /calls/{call}/record/{recordingId} returns identical bytes.
	aliasResp, err := http.Get(fmt.Sprintf("%s/calls/%d/record/%s", srv.URL, callID, started.RecordingID))
	if err != nil {
		t.Fatal(err)
	}
	aliasData, _ := io.ReadAll(aliasResp.Body)
	aliasResp.Body.Close()
	if aliasResp.StatusCode != http.StatusOK || !bytes.Equal(aliasData, data) {
		t.Fatalf("unprefixed GET mismatch: status=%d len=%d", aliasResp.StatusCode, len(aliasData))
	}

	// Delete recording and confirm GET returns 404 afterwards.
	delReq, _ := http.NewRequest(http.MethodDelete, srv.URL+stopped.DownloadPath, nil)
	delResp, err := http.DefaultClient.Do(delReq)
	if err != nil {
		t.Fatal(err)
	}
	delResp.Body.Close()
	if delResp.StatusCode != http.StatusOK {
		t.Fatalf("DELETE recording status = %d, want 200", delResp.StatusCode)
	}

	goneResp, err := http.Get(srv.URL + stopped.DownloadPath)
	if err != nil {
		t.Fatal(err)
	}
	goneResp.Body.Close()
	if goneResp.StatusCode != http.StatusNotFound {
		t.Fatalf("GET after DELETE status = %d, want 404", goneResp.StatusCode)
	}
}

func TestRecording_UnprefixedRoutesFileDirLimitTTLandEndCleanup(t *testing.T) {
	dir := t.TempDir()
	conn, err := net.ListenPacket("udp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()

	s, err := NewSFU(Config{
		PublicIPs:         []string{"127.0.0.1"},
		UDP:               conn,
		IncludeLoopback:   true,
		RecordingDir:      dir,
		RecordingMaxBytes: 1024 * 1024,
		RecordingTTL:      120 * time.Millisecond,
	})
	if err != nil {
		t.Fatal(err)
	}
	srv := httptest.NewServer(NewAPIHandler(s))
	defer srv.Close()

	// Unprefixed start with empty body.
	resp, err := http.Post(srv.URL+"/calls/88/record/start", "application/json", nil)
	if err != nil {
		t.Fatal(err)
	}
	var started RecordingStartResult
	if err := json.NewDecoder(resp.Body).Decode(&started); err != nil || resp.StatusCode != http.StatusOK {
		t.Fatalf("unprefixed start: status=%d err=%v", resp.StatusCode, err)
	}
	resp.Body.Close()

	// Feed multi-speaker Opus packets directly into the active call recorder.
	call := s.call(88, false)
	call.mu.RLock()
	rec := call.recorder
	call.mu.RUnlock()
	now := time.Now()
	for i := 0; i < 10; i++ {
		ssrc := uint32(5001)
		if i%2 == 1 {
			ssrc = 5002
		}
		rec.writeAudioRTP(&rtp.Header{PayloadType: opusPayloadType, SSRC: ssrc, SequenceNumber: uint16(i + 1)}, []byte{0xf8, 0xff, 0xfe}, now.Add(time.Duration(i)*20*time.Millisecond))
	}

	// Unprefixed stop.
	stopResp, err := http.Post(srv.URL+"/calls/88/record/stop", "application/json", nil)
	if err != nil {
		t.Fatal(err)
	}
	var stopped RecordingStopResult
	if err := json.NewDecoder(stopResp.Body).Decode(&stopped); err != nil || stopResp.StatusCode != http.StatusOK {
		t.Fatalf("unprefixed stop: status=%d err=%v", stopResp.StatusCode, err)
	}
	stopResp.Body.Close()
	if stopped.Packets != 10 {
		t.Fatalf("packets = %d, want 10", stopped.Packets)
	}

	expectedFile := filepath.Join(dir, fmt.Sprintf("call-88-%s.ogg", started.RecordingID))
	if _, err := os.Stat(expectedFile); err != nil {
		t.Fatalf("expected file-backed recording at %s: %v", expectedFile, err)
	}

	// Verify download succeeds before TTL expires.
	getResp, err := http.Get(fmt.Sprintf("%s/calls/88/record/%s", srv.URL, started.RecordingID))
	if err != nil {
		t.Fatal(err)
	}
	raw, _ := io.ReadAll(getResp.Body)
	getResp.Body.Close()
	if getResp.StatusCode != http.StatusOK || !bytes.HasPrefix(raw, []byte("OggS")) || !bytes.Contains(raw, []byte("OpusHead")) {
		t.Fatalf("file-backed GET failed: status=%d len=%d", getResp.StatusCode, len(raw))
	}

	// Wait for TTL sweep to remove both map entry and file on disk.
	waitFor(t, "expired file-backed recording cleanup", func() bool {
		_, err := os.Stat(expectedFile)
		return os.IsNotExist(err)
	})
	expiredResp, _ := http.Get(fmt.Sprintf("%s/calls/88/record/%s", srv.URL, started.RecordingID))
	expiredResp.Body.Close()
	if expiredResp.StatusCode != http.StatusNotFound {
		t.Fatalf("GET after TTL expiry status = %d, want 404", expiredResp.StatusCode)
	}

	// Verify SFU.End cleanly stops an active recording.
	if _, err := s.StartRecording(89, RecordingOptions{Title: "Ended Mid-Recording"}); err != nil {
		t.Fatal(err)
	}
	s.End(89)
	if _, err := s.StopRecording(89); err != errNotRecording {
		t.Fatalf("StopRecording after End = %v, want errNotRecording", err)
	}

	// Verify bounded in-memory recording enforces RecordingMaxBytes without corrupting Ogg headers.
	boundedRec, err := newCallRecorder(90, RecordingOptions{}, "", 256)
	if err != nil {
		t.Fatal(err)
	}
	for i := 0; i < 100; i++ {
		boundedRec.writeAudioRTP(&rtp.Header{PayloadType: opusPayloadType, SSRC: 1, SequenceNumber: uint16(i + 1)}, []byte{0xf8, 0xff, 0xfe}, now.Add(time.Duration(i)*20*time.Millisecond))
	}
	fin, _, err := boundedRec.finish(time.Minute)
	if err != nil {
		t.Fatal(err)
	}
	if fin.size > 256 {
		t.Fatalf("bounded recording size %d exceeded limit 256", fin.size)
	}
	if !bytes.HasPrefix(fin.data, []byte("OggS")) || !bytes.Contains(fin.data, []byte("OpusHead")) {
		t.Fatal("bounded recording did not preserve valid Ogg/Opus headers")
	}
}
