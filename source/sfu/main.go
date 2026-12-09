// Command sfu is Testgram's selective forwarding unit for group calls: it
// terminates ICE and DTLS-SRTP with each participant and forwards RTP by SSRC,
// speaking Telegram's Jingle-style join JSON on the messenger side.
package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"strconv"
	"strings"
)

func main() {
	udpAddr := env("SFU_UDP_ADDR", ":32000")
	httpAddr := env("SFU_HTTP_ADDR", ":8090")
	publicIPs := normalizePublicIPs(splitNonEmpty(os.Getenv("SFU_PUBLIC_IP")))
	if len(publicIPs) == 0 {
		log.Fatal("SFU_PUBLIC_IP is required: the address clients reach the SFU's UDP port on")
	}
	recordingDir := strings.TrimSpace(os.Getenv("SFU_RECORDING_DIR"))

	conn, err := listenUDP(udpAddr)
	if err != nil {
		log.Fatalf("listen udp %s: %v", udpAddr, err)
	}
	sfu, err := NewSFU(Config{
		PublicIPs:    publicIPs,
		UDP:          conn,
		RecordingDir: recordingDir,
	})
	if err != nil {
		log.Fatal(err)
	}
	log.Printf("SFU media on udp %s (advertised as %v), API on %s", conn.LocalAddr(), publicIPs, httpAddr)
	log.Fatal(http.ListenAndServe(httpAddr, NewAPIHandler(sfu)))
}

// listenUDP opens a dual-stack IPv4+IPv6 UDP socket and falls back to IPv4-only
// when IPv6 is unavailable in the environment.
func listenUDP(udpAddr string) (net.PacketConn, error) {
	conn, err := net.ListenPacket("udp", udpAddr)
	if err != nil {
		conn4, err4 := net.ListenPacket("udp4", udpAddr)
		if err4 != nil {
			return nil, err
		}
		log.Printf("dual-stack udp listen on %s failed (%v); falling back to udp4", udpAddr, err)
		return conn4, nil
	}
	return conn, nil
}

// NewAPIHandler is the messenger-facing API (internal network only):
//
//	POST   /v1/calls/{call}/participants/{key}  {"params": "<join params JSON>"} -> {"transport", "video", "endpoint"}
//	DELETE /v1/calls/{call}/participants/{key}
//	DELETE /v1/calls/{call}
//	GET    /v1/calls/{call}/sources -> {"sources": [...]}
//	GET    /v1/calls/{call}/stats
//	POST   /v1/calls/{call}/record/start  (and /calls/{call}/record/start)
//	POST   /v1/calls/{call}/record/stop   (and /calls/{call}/record/stop)
//	GET    /v1/calls/{call}/record/{recordingId}    (and /calls/{call}/record/{recordingId})
//	DELETE /v1/calls/{call}/record/{recordingId}    (and /calls/{call}/record/{recordingId})
func NewAPIHandler(s *SFU) http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, _ *http.Request) { w.Write([]byte("ok")) })
	mux.HandleFunc("POST /v1/calls/{call}/participants/{key}", func(w http.ResponseWriter, r *http.Request) {
		callID, ok := callIDOf(w, r)
		if !ok {
			return
		}
		var body struct {
			Params string `json:"params"`
		}
		if err := json.NewDecoder(r.Body).Decode(&body); err != nil {
			httpError(w, http.StatusBadRequest, "body must be {\"params\": \"...\"}")
			return
		}
		params, err := ParseJoinParams(body.Params)
		if err != nil {
			httpError(w, http.StatusBadRequest, err.Error())
			return
		}
		joined, err := s.Join(callID, r.PathValue("key"), params)
		if err != nil {
			httpError(w, http.StatusUnprocessableEntity, err.Error())
			return
		}
		writeJSON(w, joined)
	})
	mux.HandleFunc("DELETE /v1/calls/{call}/participants/{key}", func(w http.ResponseWriter, r *http.Request) {
		if callID, ok := callIDOf(w, r); ok {
			writeJSON(w, map[string]any{"removed": s.Leave(callID, r.PathValue("key"))})
		}
	})
	mux.HandleFunc("DELETE /v1/calls/{call}", func(w http.ResponseWriter, r *http.Request) {
		if callID, ok := callIDOf(w, r); ok {
			s.End(callID)
			writeJSON(w, map[string]any{"ended": true})
		}
	})
	mux.HandleFunc("GET /v1/calls/{call}/sources", func(w http.ResponseWriter, r *http.Request) {
		if callID, ok := callIDOf(w, r); ok {
			writeJSON(w, map[string]any{"sources": s.Sources(callID)})
		}
	})
	mux.HandleFunc("GET /v1/calls/{call}/stats", func(w http.ResponseWriter, r *http.Request) {
		if callID, ok := callIDOf(w, r); ok {
			writeJSON(w, map[string]any{"participants": s.Stats(callID)})
		}
	})

	recordStart := func(w http.ResponseWriter, r *http.Request) {
		callID, ok := callIDOf(w, r)
		if !ok {
			return
		}
		var opts RecordingOptions
		if r.Body != nil {
			raw, err := io.ReadAll(io.LimitReader(r.Body, 64<<10))
			if err != nil {
				httpError(w, http.StatusBadRequest, "failed to read request body")
				return
			}
			if trimmed := bytes.TrimSpace(raw); len(trimmed) > 0 {
				if err := json.Unmarshal(trimmed, &opts); err != nil {
					httpError(w, http.StatusBadRequest, "invalid recording options JSON")
					return
				}
			}
		}
		res, err := s.StartRecording(callID, opts)
		if err != nil {
			if errors.Is(err, errAlreadyRecording) {
				httpError(w, http.StatusConflict, err.Error())
				return
			}
			httpError(w, http.StatusInternalServerError, err.Error())
			return
		}
		writeJSON(w, res)
	}
	recordStop := func(w http.ResponseWriter, r *http.Request) {
		callID, ok := callIDOf(w, r)
		if !ok {
			return
		}
		res, err := s.StopRecording(callID)
		if err != nil {
			if errors.Is(err, errNotRecording) {
				httpError(w, http.StatusNotFound, err.Error())
				return
			}
			httpError(w, http.StatusInternalServerError, err.Error())
			return
		}
		writeJSON(w, res)
	}
	recordGet := func(w http.ResponseWriter, r *http.Request) {
		callID, ok := callIDOf(w, r)
		if !ok {
			return
		}
		recID := r.PathValue("recordingId")
		handle, err := s.GetRecording(callID, recID)
		if err != nil {
			httpError(w, http.StatusNotFound, errRecordingNotFound.Error())
			return
		}
		defer handle.Close()
		w.Header().Set("Content-Type", "audio/ogg")
		w.Header().Set("Content-Length", strconv.FormatInt(handle.size, 10))
		if handle.file != nil {
			_, _ = io.Copy(w, handle.file)
			return
		}
		_, _ = w.Write(handle.data)
	}
	recordDelete := func(w http.ResponseWriter, r *http.Request) {
		callID, ok := callIDOf(w, r)
		if !ok {
			return
		}
		recID := r.PathValue("recordingId")
		if !s.DeleteRecording(callID, recID) {
			httpError(w, http.StatusNotFound, errRecordingNotFound.Error())
			return
		}
		writeJSON(w, map[string]any{"deleted": true})
	}

	for _, prefix := range []string{"/v1", ""} {
		mux.HandleFunc("POST "+prefix+"/calls/{call}/record/start", recordStart)
		mux.HandleFunc("POST "+prefix+"/calls/{call}/record/stop", recordStop)
		mux.HandleFunc("GET "+prefix+"/calls/{call}/record/{recordingId}", recordGet)
		mux.HandleFunc("DELETE "+prefix+"/calls/{call}/record/{recordingId}", recordDelete)
	}
	return mux
}

func callIDOf(w http.ResponseWriter, r *http.Request) (int64, bool) {
	id, err := strconv.ParseInt(r.PathValue("call"), 10, 64)
	if err != nil {
		httpError(w, http.StatusBadRequest, "call id must be an integer")
		return 0, false
	}
	return id, true
}

func writeJSON(w http.ResponseWriter, v any) {
	w.Header().Set("Content-Type", "application/json")
	_ = json.NewEncoder(w).Encode(v)
}

func httpError(w http.ResponseWriter, status int, msg string) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	_ = json.NewEncoder(w).Encode(map[string]string{"error": msg})
}

func env(key, def string) string {
	if v := os.Getenv(key); v != "" {
		return v
	}
	return def
}

func splitNonEmpty(s string) []string {
	var out []string
	for _, part := range strings.Split(s, ",") {
		if part = strings.TrimSpace(part); part != "" {
			out = append(out, part)
		}
	}
	return out
}
