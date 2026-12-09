package main

import (
	"bytes"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"log"
	"os"
	"path/filepath"
	"sync"
	"time"

	"github.com/pion/rtp"
	"github.com/pion/webrtc/v4/pkg/media/oggwriter"
)

const (
	defaultRecordingMaxBytes int64 = 128 * 1024 * 1024 // 128 MB
	defaultRecordingTTL            = 15 * time.Minute
	recordingOpusSampleRate        = 48000
	recordingOpusChannels          = 2
	recordingFrameSamples          = 960 // 20ms @ 48kHz
	recordingNormalizedSSRC uint32 = 1
)

var (
	errAlreadyRecording      = errors.New("call is already recording")
	errNotRecording          = errors.New("call is not recording")
	errRecordingNotFound     = errors.New("recording not found")
	errRecordingLimitReached = errors.New("recording size limit reached")
)

type RecordingOptions struct {
	Title    string `json:"title"`
	Video    bool   `json:"video"`
	Portrait bool   `json:"portrait"`
}

type RecordingStartResult struct {
	RecordingID string `json:"recording_id"`
	StartedAt   int64  `json:"started_at"`
	Title       string `json:"title"`
}

type RecordingStopResult struct {
	RecordingID     string `json:"recording_id"`
	MimeType        string `json:"mime_type"`
	DurationSeconds int    `json:"duration_seconds"`
	Size            int64  `json:"size"`
	Packets         uint64 `json:"packets"`
	Title           string `json:"title"`
	DownloadPath    string `json:"download_path"`
}

type recordingKey struct {
	callID int64
	id     string
}

type finishedRecording struct {
	id        string
	callID    int64
	title     string
	size      int64
	packets   uint64
	duration  int
	data      []byte // populated when stored in memory
	filePath  string // populated when stored on disk
	expiresAt time.Time
}

type recordingReadHandle struct {
	data []byte
	file *os.File
	size int64
}

func (h *recordingReadHandle) Close() error {
	if h.file != nil {
		return h.file.Close()
	}
	return nil
}

// boundedWriter enforces a hard byte limit without emitting a truncated write.
type boundedWriter struct {
	w       io.Writer
	max     int64
	written int64
}

func (b *boundedWriter) Write(p []byte) (int, error) {
	if b.max > 0 && b.written+int64(len(p)) > b.max {
		return 0, errRecordingLimitReached
	}
	n, err := b.w.Write(p)
	b.written += int64(n)
	return n, err
}

// callRecorder captures Opus RTP packets from any speaker in a call into a single
// normalized Ogg/Opus stream (48kHz stereo) using pion's oggwriter.
type callRecorder struct {
	id        string
	callID    int64
	title     string
	video     bool
	portrait  bool
	startedAt time.Time

	mu        sync.Mutex
	ogg       *oggwriter.OggWriter
	bw        *boundedWriter
	buf       *bytes.Buffer
	file      *os.File
	filePath  string
	seq       uint16
	lastTS    uint32
	firstAt   time.Time
	hasPacket bool
	packets   uint64
	limitHit  bool
	closed    bool
}

func newRecordingID() string {
	b := make([]byte, 16)
	_, _ = rand.Read(b)
	return hex.EncodeToString(b)
}

func newCallRecorder(callID int64, opts RecordingOptions, dir string, maxBytes int64) (*callRecorder, error) {
	id := newRecordingID()
	rec := &callRecorder{
		id:        id,
		callID:    callID,
		title:     opts.Title,
		video:     opts.Video,
		portrait:  opts.Portrait,
		startedAt: time.Now(),
	}

	var sink io.Writer
	if dir != "" {
		if err := os.MkdirAll(dir, 0o755); err != nil {
			return nil, fmt.Errorf("create recording dir: %w", err)
		}
		path := filepath.Join(dir, fmt.Sprintf("call-%d-%s.ogg", callID, id))
		f, err := os.Create(path)
		if err != nil {
			return nil, fmt.Errorf("create recording file: %w", err)
		}
		rec.file = f
		rec.filePath = path
		sink = f
	} else {
		rec.buf = &bytes.Buffer{}
		sink = rec.buf
	}

	rec.bw = &boundedWriter{w: sink, max: maxBytes}
	ogg, err := oggwriter.NewWith(rec.bw, recordingOpusSampleRate, recordingOpusChannels)
	if err != nil {
		if rec.file != nil {
			_ = rec.file.Close()
			_ = os.Remove(rec.filePath)
		}
		return nil, fmt.Errorf("init oggwriter: %w", err)
	}
	rec.ogg = ogg
	return rec, nil
}

// writeAudioRTP normalizes an incoming Opus audio packet from any speaker into a single
// continuous SSRC with monotonic sequence number and 48kHz RTP timestamp, writing it to Ogg.
func (r *callRecorder) writeAudioRTP(h *rtp.Header, payload []byte, now time.Time) {
	if len(payload) == 0 {
		return
	}
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed || r.limitHit || r.ogg == nil {
		return
	}

	var ts uint32
	if !r.hasPacket {
		r.firstAt = now
		r.hasPacket = true
		ts = 0
	} else {
		elapsed := now.Sub(r.firstAt)
		if elapsed < 0 {
			elapsed = 0
		}
		ts = uint32(elapsed.Microseconds() * (recordingOpusSampleRate / 1000) / 1000)
		if int32(ts-r.lastTS) <= 0 {
			ts = r.lastTS + recordingFrameSamples
		}
	}

	nextSeq := r.seq + 1
	pt := h.PayloadType
	if pt == 0 {
		pt = opusPayloadType
	}
	pkt := &rtp.Packet{
		Header: rtp.Header{
			Version:        2,
			PayloadType:    pt,
			SequenceNumber: nextSeq,
			Timestamp:      ts,
			SSRC:           recordingNormalizedSSRC,
		},
		Payload: payload,
	}

	if err := r.ogg.WriteRTP(pkt); err != nil {
		if errors.Is(err, errRecordingLimitReached) {
			r.limitHit = true
		}
		return
	}

	r.seq = nextSeq
	r.lastTS = ts
	r.packets++
}

func (r *callRecorder) finish(ttl time.Duration) (*finishedRecording, *RecordingStopResult, error) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.closed {
		return nil, nil, errNotRecording
	}
	r.closed = true

	var closeErr error
	if r.ogg != nil {
		closeErr = r.ogg.Close()
		r.ogg = nil
	}
	if r.file != nil {
		if err := r.file.Close(); err != nil && closeErr == nil {
			closeErr = err
		}
		r.file = nil
	}

	dur := int(time.Since(r.startedAt) / time.Second)
	if dur < 0 {
		dur = 0
	}

	var size int64
	var data []byte
	if r.filePath != "" {
		if fi, err := os.Stat(r.filePath); err == nil {
			size = fi.Size()
		} else {
			size = r.bw.written
		}
	} else if r.buf != nil {
		data = r.buf.Bytes()
		size = int64(len(data))
	}

	finished := &finishedRecording{
		id:        r.id,
		callID:    r.callID,
		title:     r.title,
		size:      size,
		packets:   r.packets,
		duration:  dur,
		data:      data,
		filePath:  r.filePath,
		expiresAt: time.Now().Add(ttl),
	}
	res := &RecordingStopResult{
		RecordingID:     r.id,
		MimeType:        "audio/ogg",
		DurationSeconds: dur,
		Size:            size,
		Packets:         r.packets,
		Title:           r.title,
		DownloadPath:    fmt.Sprintf("/v1/calls/%d/record/%s", r.callID, r.id),
	}
	return finished, res, closeErr
}

// StartRecording begins recording a group call's Opus audio stream into Ogg.
// Creates the call if absent; returns errAlreadyRecording if a recording is already active.
func (s *SFU) StartRecording(callID int64, opts RecordingOptions) (*RecordingStartResult, error) {
	c := s.call(callID, true)
	c.mu.Lock()
	if c.recorder != nil {
		c.mu.Unlock()
		return nil, errAlreadyRecording
	}
	rec, err := newCallRecorder(callID, opts, s.recordingDir, s.recordingMaxBytes)
	if err != nil {
		c.mu.Unlock()
		return nil, err
	}
	c.recorder = rec
	c.mu.Unlock()

	return &RecordingStartResult{
		RecordingID: rec.id,
		StartedAt:   rec.startedAt.Unix(),
		Title:       rec.title,
	}, nil
}

// StopRecording finalizes the active recording for callID and retains it for download until TTL.
func (s *SFU) StopRecording(callID int64) (*RecordingStopResult, error) {
	c := s.call(callID, false)
	if c == nil {
		return nil, errNotRecording
	}
	c.mu.Lock()
	rec := c.recorder
	if rec == nil {
		c.mu.Unlock()
		return nil, errNotRecording
	}
	c.recorder = nil
	empty := len(c.participants) == 0
	c.mu.Unlock()

	finished, res, err := rec.finish(s.recordingTTL)
	if err != nil {
		if finished != nil && finished.filePath != "" {
			_ = os.Remove(finished.filePath)
		}
		return nil, err
	}
	s.storeFinishedRecording(finished)

	if empty {
		s.cleanupCallIfEmpty(callID, c)
	}
	return res, nil
}

func (s *SFU) storeFinishedRecording(f *finishedRecording) {
	if f == nil {
		return
	}
	s.recordingsMu.Lock()
	s.recordings[recordingKey{callID: f.callID, id: f.id}] = f
	s.recordingsMu.Unlock()
}

// GetRecording returns a read handle to a finished recording's raw audio/ogg data.
func (s *SFU) GetRecording(callID int64, recordingID string) (*recordingReadHandle, error) {
	key := recordingKey{callID: callID, id: recordingID}
	s.recordingsMu.Lock()
	defer s.recordingsMu.Unlock()

	rec := s.recordings[key]
	if rec == nil || time.Now().After(rec.expiresAt) {
		return nil, errRecordingNotFound
	}
	if rec.filePath != "" {
		f, err := os.Open(rec.filePath)
		if err != nil {
			return nil, errRecordingNotFound
		}
		return &recordingReadHandle{file: f, size: rec.size}, nil
	}
	return &recordingReadHandle{data: rec.data, size: rec.size}, nil
}

// DeleteRecording frees a finished recording from memory/disk.
func (s *SFU) DeleteRecording(callID int64, recordingID string) bool {
	key := recordingKey{callID: callID, id: recordingID}
	s.recordingsMu.Lock()
	rec := s.recordings[key]
	if rec != nil {
		delete(s.recordings, key)
	}
	s.recordingsMu.Unlock()

	if rec == nil {
		return false
	}
	if rec.filePath != "" {
		_ = os.Remove(rec.filePath)
	}
	return true
}

func (s *SFU) recordingSweepLoop() {
	interval := s.recordingTTL / 2
	if interval > time.Minute {
		interval = time.Minute
	}
	if interval < 10*time.Millisecond {
		interval = 10 * time.Millisecond
	}
	ticker := time.NewTicker(interval)
	defer ticker.Stop()
	for range ticker.C {
		s.sweepExpiredRecordings(time.Now())
	}
}

func (s *SFU) sweepExpiredRecordings(now time.Time) {
	var expiredPaths []string
	s.recordingsMu.Lock()
	for k, rec := range s.recordings {
		if now.After(rec.expiresAt) {
			if rec.filePath != "" {
				expiredPaths = append(expiredPaths, rec.filePath)
			}
			delete(s.recordings, k)
		}
	}
	s.recordingsMu.Unlock()

	for _, path := range expiredPaths {
		if err := os.Remove(path); err != nil && !os.IsNotExist(err) {
			log.Printf("sfu: removing expired recording %s: %v", path, err)
		}
	}
}
