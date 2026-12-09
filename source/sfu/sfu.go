package main

import (
	"crypto/rand"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"log"
	"net"
	"os"
	"sort"
	"sync"
	"sync/atomic"
	"time"

	"github.com/pion/interceptor"
	"github.com/pion/interceptor/pkg/nack"
	"github.com/pion/rtcp"
	"github.com/pion/rtp"
	"github.com/pion/webrtc/v4"
)

// SFU forwards every participant's audio to everybody else in the same call, keeping the
// sender's SSRC: tgcalls opens an incoming audio channel for an unknown opus SSRC once it has
// looked it up with phone.getGroupParticipants. Video is received on every simulcast layer and
// each viewer gets one of them, rewritten onto the first SSRC of the camera's SIM group, which is
// the only SSRC tgcalls renders for a participant.
type SFU struct {
	api               *webrtc.API
	keyframeInterval  time.Duration
	recordingDir      string
	recordingMaxBytes int64
	recordingTTL      time.Duration

	mu    sync.Mutex
	calls map[int64]*Call

	recordingsMu sync.Mutex
	recordings   map[recordingKey]*finishedRecording
}

type Call struct {
	ID int64

	mu           sync.RWMutex
	participants map[string]*Participant
	recorder     *callRecorder
}

type Participant struct {
	Key      string
	Source   uint32
	Endpoint string
	call     *Call
	pc       *webrtc.PeerConnection
	audioOut *forwardTrack
	videoOut *forwardTrack

	videoMain uint32
	videoRtx  uint32
	layers    []videoLayer
	layerOf   map[uint32]int
	layerSeen []atomic.Int64 // unix nanos of the last packet per layer

	selMu     sync.Mutex
	selectors map[*Participant]*layerSelector // per viewer

	dc              atomic.Pointer[webrtc.DataChannel]
	constraints     atomic.Pointer[receiverConstraints]
	sentIdealHeight int // guarded by mu; -1 until the first SenderVideoConstraints

	connected         atomic.Bool
	received          atomic.Uint64
	forwarded         atomic.Uint64
	keyframes         atomic.Uint64
	nackRetransmitted atomic.Uint64
	layerPLIs         [8]atomic.Uint64

	mu      sync.Mutex
	sources map[uint32]struct{}
	closed  bool
}

// JoinResult is what the messenger turns into updateGroupCallConnection.params.
type JoinResult struct {
	Transport *Transport     `json:"transport"`
	Video     map[string]any `json:"video"`
	Endpoint  string         `json:"endpoint"`
}

type Config struct {
	PublicIPs []string
	UDP       net.PacketConn
	// IncludeLoopback lets tests reach the SFU over 127.0.0.1 / ::1.
	IncludeLoopback bool
	// KeyframeInterval is how often a camera somebody watches is asked for a keyframe
	// (default 3s). A viewer's own picture-loss requests name the camera's SSRC, which pion
	// may not route to the sender, so the SFU also asks on a schedule.
	KeyframeInterval time.Duration
	// RecordingDir stores recordings on disk when non-empty; otherwise bounded in-memory buffers are used.
	RecordingDir string
	// RecordingMaxBytes caps a single recording's size (default 128 MB).
	RecordingMaxBytes int64
	// RecordingTTL is how long finished recordings stay downloadable before cleanup (default 15m).
	RecordingTTL time.Duration
}

var videoRTCPFeedback = []webrtc.RTCPFeedback{
	{Type: "goog-remb"}, {Type: "transport-cc"}, {Type: "ccm", Parameter: "fir"}, {Type: "nack"}, {Type: "nack", Parameter: "pli"},
}

func NewSFU(cfg Config) (*SFU, error) {
	me := &webrtc.MediaEngine{}
	if err := me.RegisterCodec(webrtc.RTPCodecParameters{
		RTPCodecCapability: webrtc.RTPCodecCapability{
			MimeType:     webrtc.MimeTypeOpus,
			ClockRate:    48000,
			Channels:     2,
			SDPFmtpLine:  "minptime=10;useinbandfec=1",
			RTCPFeedback: []webrtc.RTCPFeedback{{Type: "transport-cc"}},
		},
		PayloadType: opusPayloadType,
	}, webrtc.RTPCodecTypeAudio); err != nil {
		return nil, err
	}
	for _, c := range videoCodecs {
		if err := me.RegisterCodec(webrtc.RTPCodecParameters{
			RTPCodecCapability: webrtc.RTPCodecCapability{MimeType: "video/" + c.name, ClockRate: 90000, SDPFmtpLine: c.fmtpLine, RTCPFeedback: videoRTCPFeedback},
			PayloadType:        webrtc.PayloadType(c.pt),
		}, webrtc.RTPCodecTypeVideo); err != nil {
			return nil, err
		}
		if err := me.RegisterCodec(webrtc.RTPCodecParameters{
			RTPCodecCapability: webrtc.RTPCodecCapability{MimeType: webrtc.MimeTypeRTX, ClockRate: 90000, SDPFmtpLine: fmt.Sprintf("apt=%d", c.pt)},
			PayloadType:        webrtc.PayloadType(c.rtxPT),
		}, webrtc.RTPCodecTypeVideo); err != nil {
			return nil, err
		}
	}
	// Registration order is id order: 1 audio level, 2 abs-send-time, 3 transport-cc. Video
	// orientation (13) is not registered: forwarded packets keep their extensions untouched.
	for _, uri := range []string{extAudioLevel, extAbsSendTime, extTransportCC} {
		if err := me.RegisterHeaderExtension(webrtc.RTPHeaderExtensionCapability{URI: uri}, webrtc.RTPCodecTypeAudio); err != nil {
			return nil, err
		}
	}
	// The same ids on video, so the cameras' transport-cc numbers are read and fed back: a
	// sender whose bandwidth estimate never gets feedback never turns its upper layers on.
	for _, uri := range []string{extAbsSendTime, extTransportCC} {
		if err := me.RegisterHeaderExtension(webrtc.RTPHeaderExtensionCapability{URI: uri}, webrtc.RTPCodecTypeVideo); err != nil {
			return nil, err
		}
	}
	registry := &interceptor.Registry{}
	if err := webrtc.ConfigureTWCCSender(me, registry); err != nil {
		return nil, err
	}
	if err := webrtc.ConfigureRTCPReports(registry); err != nil {
		return nil, err
	}
	// Ask cameras to resend what was lost on the way in. No responder: the outgoing tracks carry
	// other participants' SSRCs, so their retransmission buffers would mix streams.
	generator, err := nack.NewGeneratorInterceptor()
	if err != nil {
		return nil, err
	}
	registry.Add(generator)

	se := webrtc.SettingEngine{}
	se.SetICEUDPMux(webrtc.NewICEUDPMux(nil, cfg.UDP))
	se.SetNetworkTypes([]webrtc.NetworkType{webrtc.NetworkTypeUDP4, webrtc.NetworkTypeUDP6})
	if publicIPs := normalizePublicIPs(cfg.PublicIPs); len(publicIPs) > 0 {
		se.SetNAT1To1IPs(publicIPs, webrtc.ICECandidateTypeHost)
	}
	se.SetIncludeLoopbackCandidate(cfg.IncludeLoopback)
	// Telegram clients never send their candidates; the SFU learns them from
	// their connectivity checks (peer-reflexive), so keep waiting a little longer.
	se.SetICETimeouts(10*time.Second, 30*time.Second, 2*time.Second)

	interval := cfg.KeyframeInterval
	if interval <= 0 {
		interval = 3 * time.Second
	}
	recMaxBytes := cfg.RecordingMaxBytes
	if recMaxBytes <= 0 {
		recMaxBytes = defaultRecordingMaxBytes
	}
	recTTL := cfg.RecordingTTL
	if recTTL <= 0 {
		recTTL = defaultRecordingTTL
	}
	s := &SFU{
		api:               webrtc.NewAPI(webrtc.WithMediaEngine(me), webrtc.WithSettingEngine(se), webrtc.WithInterceptorRegistry(registry)),
		keyframeInterval:  interval,
		recordingDir:      cfg.RecordingDir,
		recordingMaxBytes: recMaxBytes,
		recordingTTL:      recTTL,
		calls:             map[int64]*Call{},
		recordings:        map[recordingKey]*finishedRecording{},
	}
	go s.keyframeLoop()
	go s.recordingSweepLoop()
	return s, nil
}

// keyframeLoop asks every camera that has a viewer for a keyframe now and then, so a viewer that
// lost a packet, or joined between requests, recovers within one interval.
func (s *SFU) keyframeLoop() {
	ticker := time.NewTicker(s.keyframeInterval)
	defer ticker.Stop()
	for range ticker.C {
		s.mu.Lock()
		calls := make([]*Call, 0, len(s.calls))
		for _, c := range s.calls {
			calls = append(calls, c)
		}
		s.mu.Unlock()
		for _, c := range calls {
			c.mu.RLock()
			viewers := 0
			for _, p := range c.participants {
				if p.connected.Load() {
					viewers++
				}
			}
			if viewers > 1 {
				for _, p := range c.participants {
					if p.connected.Load() && p.videoMain != 0 {
						for _, layer := range p.watchedLayers() {
							p.requestKeyframe(layer)
						}
					}
				}
			}
			c.mu.RUnlock()
		}
	}
}

func (s *SFU) call(id int64, create bool) *Call {
	s.mu.Lock()
	defer s.mu.Unlock()
	c := s.calls[id]
	if c == nil && create {
		c = &Call{ID: id, participants: map[string]*Participant{}}
		s.calls[id] = c
	}
	return c
}

// Join allocates (or replaces) the participant's connection and returns the
// transport the client must connect to, with the video section of the answer.
func (s *SFU) Join(callID int64, key string, params *JoinParams) (*JoinResult, error) {
	c := s.call(callID, true)

	// Plan B semantics: the answer lists every simulcast layer as an SSRC of the one video
	// section, and pion only opens receivers for the extra SSRCs of a section under Plan B.
	pc, err := s.api.NewPeerConnection(webrtc.Configuration{SDPSemantics: webrtc.SDPSemanticsPlanB})
	if err != nil {
		return nil, err
	}
	p := &Participant{
		Key:      key,
		Source:   params.Ssrc32(),
		Endpoint: newEndpointID(),
		call:     c,
		pc:       pc,
		sources:   map[uint32]struct{}{params.Ssrc32(): {}},
		layerOf:   map[uint32]int{},
		selectors: map[*Participant]*layerSelector{},

		sentIdealHeight: -1,
	}
	if layers := params.VideoLayers(); len(layers) > 0 {
		p.layers = layers
		p.videoMain, p.videoRtx = layers[0].ssrc, layers[0].rtx
		p.layerSeen = make([]atomic.Int64, len(layers))
		for i, l := range layers {
			p.layerOf[l.ssrc] = i
			p.sources[l.ssrc] = struct{}{}
		}
	}
	p.audioOut = newForwardTrack(fmt.Sprintf("audio-%d-%s", callID, key), webrtc.RTPCodecTypeAudio)
	p.videoOut = newForwardTrack(fmt.Sprintf("video-%d-%s", callID, key), webrtc.RTPCodecTypeVideo)

	audioSender, err := pc.AddTrack(p.audioOut)
	if err != nil {
		pc.Close()
		return nil, err
	}
	go p.handleRTCP(audioSender, p.audioOut)
	videoSender, err := pc.AddTrack(p.videoOut)
	if err != nil {
		pc.Close()
		return nil, err
	}
	go p.handleRTCP(videoSender, p.videoOut)

	if err := p.openDataChannel(); err != nil {
		pc.Close()
		return nil, err
	}

	pc.OnTrack(func(track *webrtc.TrackRemote, _ *webrtc.RTPReceiver) {
		go p.receive(track)
	})
	pc.OnConnectionStateChange(func(state webrtc.PeerConnectionState) {
		log.Printf("call %d participant %s: %s", callID, key, state)
		switch state {
		case webrtc.PeerConnectionStateConnected:
			p.connected.Store(true)
			// A newcomer needs a keyframe from every camera before it can show anything.
			c.mu.RLock()
			for _, other := range c.participants {
				if other != p && other.videoMain != 0 {
					for i := range other.layers {
						other.requestKeyframe(i)
					}
				}
			}
			c.mu.RUnlock()
		case webrtc.PeerConnectionStateFailed:
			p.connected.Store(false)
			// Forget a connection that failed: the client's next phone.checkGroupCall then misses
			// its source and tgcalls rejoins with a fresh connection.
			s.dropIfCurrent(callID, p)
		case webrtc.PeerConnectionStateClosed:
			p.connected.Store(false)
		}
	})

	offer, err := pc.CreateOffer(nil)
	if err != nil {
		pc.Close()
		return nil, err
	}
	gathered := webrtc.GatheringCompletePromise(pc)
	if err := pc.SetLocalDescription(offer); err != nil {
		pc.Close()
		return nil, err
	}
	select {
	case <-gathered:
	case <-time.After(5 * time.Second):
		pc.Close()
		return nil, errors.New("ICE gathering timed out")
	}

	transport, mids, err := TransportFromOffer(pc.LocalDescription().SDP)
	if err != nil {
		pc.Close()
		return nil, err
	}
	if len(mids) != 3 {
		pc.Close()
		return nil, fmt.Errorf("offer has %d media sections, want audio, video and data", len(mids))
	}
	if err := pc.SetRemoteDescription(webrtc.SessionDescription{Type: webrtc.SDPTypeAnswer, SDP: params.RemoteAnswer(mids[0], mids[1], mids[2])}); err != nil {
		pc.Close()
		return nil, fmt.Errorf("client params do not form a usable answer: %w", err)
	}

	c.mu.Lock()
	previous := c.participants[key]
	c.participants[key] = p
	others := make([]*Participant, 0, len(c.participants))
	for _, o := range c.participants {
		others = append(others, o)
	}
	c.mu.Unlock()
	if previous != nil {
		for _, o := range others {
			o.forgetViewer(previous)
		}
		previous.close()
	}
	return &JoinResult{Transport: transport, Video: VideoDescription(p.Endpoint, probingSsrc()), Endpoint: p.Endpoint}, nil
}

// receive forwards one incoming RTP stream to every other participant: audio as it is, video
// through each viewer's layer selector.
func (p *Participant) receive(track *webrtc.TrackRemote) {
	ssrc := uint32(track.SSRC())
	p.mu.Lock()
	p.sources[ssrc] = struct{}{}
	p.mu.Unlock()
	video := track.Kind() == webrtc.RTPCodecTypeVideo
	layer := 0
	if video {
		l, ok := p.layerOf[ssrc]
		if !ok {
			return
		}
		layer = l
		p.requestKeyframe(layer)
	}

	buf := make([]byte, 1500)
	var pkt rtp.Packet
	for {
		n, _, err := track.Read(buf)
		if err != nil {
			return
		}
		if err := pkt.Unmarshal(buf[:n]); err != nil {
			continue
		}
		p.received.Add(1)
		now := time.Now()
		if video {
			p.layerSeen[layer].Store(now.UnixNano())
		}

		p.call.mu.RLock()
		rec := p.call.recorder
		for _, other := range p.call.participants {
			if other == p {
				continue
			}
			if !video {
				if other.audioOut.write(&pkt.Header, pkt.Payload) {
					other.forwarded.Add(1)
				}
				continue
			}
			sel := p.selectorFor(other)
			target := p.targetLayer(other, now)
			_, _, ask := sel.forward(layer, target, p.videoMain, &pkt.Header, pkt.Payload, now, func(h *rtp.Header, payload []byte) {
				if other.videoOut.write(h, payload) {
					other.forwarded.Add(1)
				}
			})
			if ask {
				p.requestKeyframe(target)
			}
		}
		p.call.mu.RUnlock()

		if !video && rec != nil {
			rec.writeAudioRTP(&pkt.Header, pkt.Payload, now)
		}
	}
}

func (p *Participant) selectorFor(viewer *Participant) *layerSelector {
	p.selMu.Lock()
	defer p.selMu.Unlock()
	sel := p.selectors[viewer]
	if sel == nil {
		sel = newLayerSelector()
		p.selectors[viewer] = sel
	}
	return sel
}

// layerActiveFor is how long a layer may stay silent before it counts as switched off: tgcalls
// stops its upper encodings when its bandwidth estimate drops.
const layerActiveFor = time.Second

// targetLayer is the layer a viewer should get from this camera: the highest one the camera is
// sending, capped by the viewer's ReceiverVideoConstraints. -1: the viewer wants none.
func (p *Participant) targetLayer(viewer *Participant, now time.Time) int {
	limit := viewer.maxLayerFor(p)
	if limit < 0 {
		return -1
	}
	for i := limit; i > 0; i-- {
		if now.UnixNano()-p.layerSeen[i].Load() < int64(layerActiveFor) {
			return i
		}
	}
	return 0
}

// maxLayerFor is the highest layer the viewer accepts from a camera, -1 for none.
func (viewer *Participant) maxLayerFor(camera *Participant) int {
	return layerForHeight(viewer.constraints.Load().heightFor(camera.Endpoint), len(camera.layers))
}

// watchedLayers are the layers some viewer is currently getting.
func (p *Participant) watchedLayers() []int {
	p.selMu.Lock()
	defer p.selMu.Unlock()
	seen := map[int]bool{}
	out := []int{}
	for _, sel := range p.selectors {
		if l := sel.layer(); l >= 0 && !seen[l] {
			seen[l] = true
			out = append(out, l)
		}
	}
	if len(out) == 0 {
		out = append(out, 0)
	}
	return out
}

// requestKeyframe asks the participant's encoder for a keyframe of one video layer.
func (p *Participant) requestKeyframe(layer int) {
	if layer < 0 || layer >= len(p.layers) {
		return
	}
	if err := p.pc.WriteRTCP([]rtcp.Packet{&rtcp.PictureLossIndication{MediaSSRC: p.layers[layer].ssrc}}); err == nil {
		p.keyframes.Add(1)
		if layer < len(p.layerPLIs) {
			p.layerPLIs[layer].Add(1)
		}
	}
}

func (p *Participant) close() {
	p.mu.Lock()
	if p.closed {
		p.mu.Unlock()
		return
	}
	p.closed = true
	p.mu.Unlock()
	_ = p.pc.Close()
}

func (s *SFU) Leave(callID int64, key string) bool {
	c := s.call(callID, false)
	if c == nil {
		return false
	}
	c.mu.Lock()
	p := c.participants[key]
	delete(c.participants, key)
	empty := len(c.participants) == 0
	others := make([]*Participant, 0, len(c.participants))
	for _, o := range c.participants {
		others = append(others, o)
	}
	c.mu.Unlock()
	if p != nil {
		for _, o := range others {
			o.forgetViewer(p)
		}
		c.updateSenderConstraints()
	}
	if p != nil {
		p.close()
	}
	if empty {
		s.cleanupCallIfEmpty(callID, c)
	}
	return p != nil
}

func (s *SFU) cleanupCallIfEmpty(callID int64, c *Call) {
	s.mu.Lock()
	if cur := s.calls[callID]; cur == c {
		c.mu.RLock()
		if len(c.participants) == 0 && c.recorder == nil {
			delete(s.calls, callID)
		}
		c.mu.RUnlock()
	}
	s.mu.Unlock()
}

func (p *Participant) forgetViewer(viewer *Participant) {
	p.selMu.Lock()
	delete(p.selectors, viewer)
	p.selMu.Unlock()
}

func (s *SFU) dropIfCurrent(callID int64, p *Participant) {
	c := s.call(callID, false)
	if c == nil {
		return
	}
	c.mu.Lock()
	current := c.participants[p.Key] == p
	c.mu.Unlock()
	if current {
		log.Printf("call %d participant %s: connection failed, dropping it", callID, p.Key)
		s.Leave(callID, p.Key)
	}
}

func (s *SFU) End(callID int64) {
	s.mu.Lock()
	c := s.calls[callID]
	delete(s.calls, callID)
	s.mu.Unlock()
	if c == nil {
		return
	}
	c.mu.Lock()
	ps := c.participants
	c.participants = map[string]*Participant{}
	rec := c.recorder
	c.recorder = nil
	c.mu.Unlock()
	for _, p := range ps {
		p.close()
	}
	if rec != nil {
		if finished, _, err := rec.finish(s.recordingTTL); err == nil {
			s.storeFinishedRecording(finished)
		} else if finished != nil && finished.filePath != "" {
			_ = os.Remove(finished.filePath)
		}
	}
}

// Sources lists the SSRCs the call's participants hold, connected or still
// connecting: what phone.checkGroupCall answers with. Telegram's SFU counts a
// source as soon as it is allocated, and tgcalls rejoins when its own goes missing.
func (s *SFU) Sources(callID int64) []int32 {
	c := s.call(callID, false)
	if c == nil {
		return []int32{}
	}
	c.mu.RLock()
	defer c.mu.RUnlock()
	out := []int32{}
	for _, p := range c.participants {
		p.mu.Lock()
		for ssrc := range p.sources {
			out = append(out, int32(ssrc))
		}
		p.mu.Unlock()
	}
	sort.Slice(out, func(i, j int) bool { return out[i] < out[j] })
	return out
}

type ParticipantStats struct {
	Key               string `json:"key"`
	Source            int32  `json:"source"`
	Endpoint          string `json:"endpoint"`
	Connected         bool   `json:"connected"`
	Received          uint64 `json:"received_packets"`
	Forwarded         uint64 `json:"forwarded_packets"`
	Keyframes         uint64 `json:"keyframe_requests"`
	NackRetransmitted uint64 `json:"nack_retransmitted"`
	// Layers is the simulcast layer of this participant's camera each viewer gets, by viewer key.
	Layers map[string]int `json:"layers,omitempty"`
	// LayerKeyframes counts the keyframe requests sent for each of the camera's layers.
	LayerKeyframes []uint64 `json:"layer_keyframe_requests,omitempty"`
	DataChannel    bool     `json:"data_channel"`
	// IdealHeight is the last SenderVideoConstraints sent to this camera (-1: none yet).
	IdealHeight int `json:"ideal_height"`
}

func (s *SFU) Stats(callID int64) []ParticipantStats {
	c := s.call(callID, false)
	if c == nil {
		return []ParticipantStats{}
	}
	c.mu.RLock()
	defer c.mu.RUnlock()
	out := []ParticipantStats{}
	for _, p := range c.participants {
		st := ParticipantStats{
			Key: p.Key, Source: int32(p.Source), Endpoint: p.Endpoint, Connected: p.connected.Load(),
			Received: p.received.Load(), Forwarded: p.forwarded.Load(), Keyframes: p.keyframes.Load(),
			NackRetransmitted: p.nackRetransmitted.Load(),
			DataChannel:       p.dc.Load() != nil,
		}
		p.mu.Lock()
		st.IdealHeight = p.sentIdealHeight
		p.mu.Unlock()
		for i := range p.layers {
			if i < len(p.layerPLIs) {
				st.LayerKeyframes = append(st.LayerKeyframes, p.layerPLIs[i].Load())
			}
		}
		p.selMu.Lock()
		for viewer, sel := range p.selectors {
			if l := sel.layer(); l >= 0 {
				if st.Layers == nil {
					st.Layers = map[string]int{}
				}
				st.Layers[viewer.Key] = l
			}
		}
		p.selMu.Unlock()
		out = append(out, st)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].Key < out[j].Key })
	return out
}

// handleRTCP reads incoming RTCP feedback on an outgoing sender, serving NACK
// retransmissions from the track's per-SSRC packet cache and relaying PLI/FIR
// keyframe requests to the owning camera.
func (p *Participant) handleRTCP(sender *webrtc.RTPSender, out *forwardTrack) {
	buf := make([]byte, 1500)
	for {
		n, _, err := sender.Read(buf)
		if err != nil {
			return
		}
		pkts, err := rtcp.Unmarshal(buf[:n])
		if err != nil {
			continue
		}
		p.processRTCP(pkts, out)
	}
}

func (p *Participant) processRTCP(pkts []rtcp.Packet, out *forwardTrack) {
	for _, pkt := range pkts {
		switch fb := pkt.(type) {
		case *rtcp.TransportLayerNack:
			if out == nil {
				continue
			}
			for _, pair := range fb.Nacks {
				pair.Range(func(seq uint16) bool {
					if out.retransmit(fb.MediaSSRC, seq) {
						p.nackRetransmitted.Add(1)
					}
					return true
				})
			}
		case *rtcp.PictureLossIndication:
			p.requestKeyframeForSSRC(fb.MediaSSRC)
		case *rtcp.FullIntraRequest:
			triggered := map[uint32]bool{}
			for _, entry := range fb.FIR {
				if entry.SSRC != 0 && !triggered[entry.SSRC] {
					triggered[entry.SSRC] = true
					p.requestKeyframeForSSRC(entry.SSRC)
				}
			}
			if fb.MediaSSRC != 0 && !triggered[fb.MediaSSRC] {
				p.requestKeyframeForSSRC(fb.MediaSSRC)
			}
		}
	}
}

func (p *Participant) requestKeyframeForSSRC(mediaSSRC uint32) {
	if mediaSSRC == 0 || p.call == nil {
		return
	}
	var camera *Participant
	layer := 0

	p.call.mu.RLock()
	for _, other := range p.call.participants {
		if other.videoMain == mediaSSRC {
			camera = other
			other.selMu.Lock()
			if sel := other.selectors[p]; sel != nil {
				if l := sel.layer(); l >= 0 {
					layer = l
				}
			}
			other.selMu.Unlock()
			break
		}
		if l, ok := other.layerOf[mediaSSRC]; ok {
			camera = other
			layer = l
			break
		}
	}
	p.call.mu.RUnlock()

	if camera != nil {
		camera.requestKeyframe(layer)
	}
}

// newEndpointID mints a participant's video endpoint id, shaped like Telegram's (24 hex digits).
func newEndpointID() string {
	b := make([]byte, 12)
	_, _ = rand.Read(b)
	return hex.EncodeToString(b)
}

// probingSsrc is the server_sources entry: an SSRC no participant sends on.
func probingSsrc() int32 {
	var b [4]byte
	_, _ = rand.Read(b[:])
	return int32(binary.BigEndian.Uint32(b[:]) | 0x80000000)
}

const (
	nackCacheSize = 512
	nackMaxSSRCs  = 64
)

type cachedRTPPacket struct {
	valid   bool
	seq     uint16
	header  rtp.Header
	payload []byte
}

type ssrcRing struct {
	slots    []cachedRTPPacket
	lastUsed uint64
}

// rtpPacketCache is a thread-safe per-SSRC ring buffer of forwarded RTP packets
// used to answer RTCP NACK retransmission requests.
type rtpPacketCache struct {
	mu       sync.RWMutex
	size     int
	maxSSRCs int
	clock    uint64
	bySSRC   map[uint32]*ssrcRing
}

func newRTPPacketCache(size, maxSSRCs int) *rtpPacketCache {
	if size <= 0 {
		size = nackCacheSize
	}
	if maxSSRCs <= 0 {
		maxSSRCs = nackMaxSSRCs
	}
	return &rtpPacketCache{
		size:     size,
		maxSSRCs: maxSSRCs,
		bySSRC:   map[uint32]*ssrcRing{},
	}
}

func (c *rtpPacketCache) put(h *rtp.Header, payload []byte) {
	if h == nil {
		return
	}
	clonedHeader := h.Clone()
	clonedPayload := append([]byte(nil), payload...)

	c.mu.Lock()
	defer c.mu.Unlock()
	if c.size <= 0 {
		c.size = nackCacheSize
	}
	if c.maxSSRCs <= 0 {
		c.maxSSRCs = nackMaxSSRCs
	}
	if c.bySSRC == nil {
		c.bySSRC = map[uint32]*ssrcRing{}
	}

	c.clock++
	ring := c.bySSRC[h.SSRC]
	if ring == nil {
		if len(c.bySSRC) >= c.maxSSRCs {
			var oldestSSRC uint32
			var oldestTick uint64
			first := true
			for ssrc, r := range c.bySSRC {
				if first || r.lastUsed < oldestTick {
					oldestSSRC = ssrc
					oldestTick = r.lastUsed
					first = false
				}
			}
			delete(c.bySSRC, oldestSSRC)
		}
		ring = &ssrcRing{slots: make([]cachedRTPPacket, c.size)}
		c.bySSRC[h.SSRC] = ring
	}
	ring.lastUsed = c.clock
	slot := &ring.slots[int(h.SequenceNumber)%len(ring.slots)]
	slot.valid = true
	slot.seq = h.SequenceNumber
	slot.header = clonedHeader
	slot.payload = clonedPayload
}

func (c *rtpPacketCache) get(ssrc uint32, seq uint16) (rtp.Header, []byte, bool) {
	c.mu.RLock()
	defer c.mu.RUnlock()
	ring := c.bySSRC[ssrc]
	if ring == nil || len(ring.slots) == 0 {
		return rtp.Header{}, nil, false
	}
	slot := &ring.slots[int(seq)%len(ring.slots)]
	if !slot.valid || slot.seq != seq {
		return rtp.Header{}, nil, false
	}
	return slot.header.Clone(), append([]byte(nil), slot.payload...), true
}

// forwardTrack is the one outgoing track per participant and kind. Unlike pion's
// static tracks it keeps each packet's own SSRC, so every speaker and camera reaches
// the listener as a separate stream, as from Telegram's SFU.
type forwardTrack struct {
	id    string
	kind  webrtc.RTPCodecType
	cache *rtpPacketCache

	mu     sync.RWMutex
	writer webrtc.TrackLocalWriter
}

func newForwardTrack(id string, kind webrtc.RTPCodecType) *forwardTrack {
	return &forwardTrack{
		id:    id,
		kind:  kind,
		cache: newRTPPacketCache(nackCacheSize, nackMaxSSRCs),
	}
}

func (t *forwardTrack) Bind(ctx webrtc.TrackLocalContext) (webrtc.RTPCodecParameters, error) {
	codecs := ctx.CodecParameters()
	if len(codecs) == 0 {
		return webrtc.RTPCodecParameters{}, webrtc.ErrUnsupportedCodec
	}
	t.mu.Lock()
	t.writer = ctx.WriteStream()
	t.mu.Unlock()
	return codecs[0], nil
}

func (t *forwardTrack) Unbind(webrtc.TrackLocalContext) error {
	t.mu.Lock()
	t.writer = nil
	t.mu.Unlock()
	return nil
}

func (t *forwardTrack) ID() string                { return t.id }
func (t *forwardTrack) RID() string               { return "" }
func (t *forwardTrack) StreamID() string          { return t.id }
func (t *forwardTrack) Kind() webrtc.RTPCodecType { return t.kind }

// write forwards a packet as it came, payload type included: every client uses the
// SFU's payload type table, so the numbers mean the same thing on both legs.
func (t *forwardTrack) write(h *rtp.Header, payload []byte) bool {
	t.mu.RLock()
	w := t.writer
	t.mu.RUnlock()
	if w == nil {
		return false
	}
	if t.cache != nil {
		t.cache.put(h, payload)
	}
	header := h.Clone()
	_, err := w.WriteRTP(&header, payload)
	return err == nil
}

// retransmit resends a cached RTP packet matching (ssrc, seq) without re-caching it.
func (t *forwardTrack) retransmit(ssrc uint32, seq uint16) bool {
	if t.cache == nil {
		return false
	}
	header, payload, ok := t.cache.get(ssrc, seq)
	if !ok {
		return false
	}
	t.mu.RLock()
	w := t.writer
	t.mu.RUnlock()
	if w == nil {
		return false
	}
	_, err := w.WriteRTP(&header, payload)
	return err == nil
}
