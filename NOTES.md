# NOTES — protocol findings, how the pieces fit, dead ends

## How AirPlay screen mirroring works here (as implemented)

1. **Discovery (mDNS).** The receiver advertises two Bonjour services:
   `_raop._tcp` on `AirTunesPort` (RTSP/pairing control) and `_airplay._tcp` on
   `AirPlayPort` (AirPlay HTTP + the mirroring data channel). The `_airplay._tcp`
   TXT record (`deviceid`, `features=0x5A7FFFF7,0x1E`, `flags`, `model=AppleTV5,3`,
   `pk`, `srcvers=220.68`, `vv`) is what makes the device appear in the iPhone's
   Screen Mirroring list.

2. **Pairing (transient).**
   - `POST /pair-setup` → receiver returns its 32-byte Ed25519 public key.
   - `POST /pair-verify` #1 (flag byte `0x01`): sender sends its X25519 public
     key + Ed25519 public key. Receiver does X25519 ECDH, derives an AES-CTR key
     (SHA-512 of `"Pair-Verify-AES-Key" || sharedSecret`), signs
     `ourEcdh || theirEcdh` with Ed25519, encrypts the signature, and returns
     `ourEcdh(32) || encryptedSig(64)`.
   - `POST /pair-verify` #2 (flag byte `0x00`): sender sends its own signature,
     encrypted with the **same AES-CTR keystream advanced by 64 bytes** (the
     receiver decrypts by processing 64 zero bytes first, then the signature).
     Receiver verifies it over `theirEcdh || ourEcdh`.

3. **FairPlay (`fp-setup`).** Two messages. Msg1 (16 bytes) → a 142-byte reply
   selected by `body[14]` (mode). Msg2 (164 bytes, the `FPLY` block) is stored;
   reply is a 32-byte header + 20 bytes echoed from the request. The real key
   unwrap happens later via **OmgHax**.

4. **RTSP `SETUP`.** Two requests (binary plists):
   - #1 carries `ekey` (72-byte encrypted AES key), `eiv`, and
     `isScreenMirroringSession=true`.
   - #2 carries a `streams` array with `type=110` (mirroring) and a 64-bit
     `streamConnectionID`. This starts the `MirroringListener` on `AirPlayPort`.

5. **Mirroring data channel.** Raw framed stream on `AirPlayPort`: a 128-byte
   header + payload. `payloadType==1` is the avcC (SPS/PPS) config, sent in the
   clear. `payloadType==0` is an AES-CTR-encrypted H.264 access unit in **AVCC**
   framing (4-byte big-endian NAL length prefixes). The receiver:
   - unwraps the AES key with `OmgHax.DecryptAesKey(keyMsg, ekey)` (FairPlay),
   - derives the stream key: `eaes = SHA512(decryptedAesKey || ecdhShared)`, then
     `key = SHA512("AirPlayStreamKey"+connId || eaes[0:16])[0:16]` and the IV
     likewise with `"AirPlayStreamIV"`,
   - AES-CTR-decrypts each frame, rewrites AVCC length prefixes to Annex-B start
     codes (`00 00 00 01`), and for IDR frames (`nal_type==5`) prepends SPS/PPS.
   - Result is raised as `OnH264DataReceived` for the renderer.

Note the stream key derivation ignores `eiv`/`AesIv`; the IV comes from the
`"AirPlayStreamIV"` hash. That surprised me and is worth remembering.

## How the pieces fit (projects)

- `LibrePlay.Protocol` (`net10.0`) — everything non-UI: listeners, pairing,
  FairPlay, plist, mDNS, and the self-test harness (synthetic sender + runner).
  Raises `OnH264DataReceived`. No Windows dependency, so tests run anywhere.
- `LibrePlay.App` (`net10.0-windows`, WPF) — subscribes to the receiver, decodes
  and renders H.264, hosts the diagnostics panel and firewall setup. `--selftest`
  short-circuits WPF and runs `SelfTestRunner`.
- `LibrePlay.Tests` (`net10.0`, xunit) — KATs + the full-chain regression.

## Video path (how it ended up, after real-device testing)

The brief's MediaStreamSource-first plan did not survive contact with a real
iPhone. What actually works:

- **Decoder:** the WinRT `MediaPlayer` + `MediaStreamSource` frame server was
  abandoned. On a live stream its `VideoFrameAvailable` event reliably stopped
  firing after ~7-9s while the decoder kept consuming samples — a presentation-
  clock stall that no timestamp / `SetSurfaceSize` / `RealTimePlayback` tweak
  fixed (a counter log proved the event itself stopped). It was replaced with a
  **direct Media Foundation H.264 decoder MFT** (`MfH264Decoder`) on its own
  thread: Annex-B in, NV12 out, converted to BGRA and pushed to a
  `WriteableBitmap`. No presentation clock → no stall.
- **Verification without hardware:** `--selftest` encodes real H.264 with the
  Windows encoder MFT and decodes it back through the exact app decode path,
  asserting continuous frames with non-trivial pixels. This caught real bugs
  (an `E_FAIL` from not resetting the reused output buffer's length between
  `ProcessOutput` calls) before the device ever saw them.
- **The crash:** a raw-pointer NV12→BGRA loop read out of bounds on detailed
  scene-change frames (wrong UV-plane offset assumption), which is an access
  violation that kills the process instantly. Fixed with a corrected
  (`stride*height`) UV offset and per-access bounds checks; plus process-wide
  unhandled-exception logging so any future crash is captured with a stack.
- **iOS quirks seen on the wire:** the receiver caches the *first* frame's PTS
  and reuses it, so the app must generate its own timestamps; the mirror stream
  carries a `type=5` payload (~25KB and small variants) in addition to video
  (type 0) and codec config (type 1) — large ones are probed as video via a
  fresh, independent cipher; during an app launch / orientation change iOS
  pauses the video stream for several seconds (only heartbeats), which looks
  like a freeze but recovers on its own.

## Audio path (mirroring + URL playback; after real-device testing)

Two genuinely different use cases share one output (a WinRT `AudioGraph` frame-
input node fed from a PCM ring, `AirPlay.Utils.PcmRing`) but use opposite
buffering strategies (`AudioPlayer.SetStrategy`):

- **LiveEdge (mirroring).** RAOP UDP (7002/7003) → AES-CBC decrypt → AAC-ELD via
  native fdk-aac → PCM. Real-time rules: keep at most ~120ms queued
  (`LIBREPLAY_AUDIO_MS`), drop the oldest — same philosophy as present-latest for
  video. Without the trim the ring settled ~1s deep and audio lagged video by ~1s.
  On packet loss the jitter buffer waits only a short resend window (~16 packets,
  `LIBREPLAY_AUDIO_RESEND`) then skips the gap — waiting until the buffer filled
  (~11s) made lossy streams (TikTok) effectively silent.
- **Buffered (AirPlay-video `/play`).** The URL's own audio track is decoded by the
  MF SourceReader to PCM (44.1k/2/16). Buffered-media rules: NEVER trim (the reader
  delivers audio in bursts ahead of the paced video; trimming those bursts caused
  stutter), 4s of depth, flush on seek, and pause holds the ring in place
  (silence without consuming) so pause/resume stays in sync.

### The 12GB leak (war story, in full in the commit log)

A real session ballooned to 12-18GB and pegged the machine. Every headless
harness (`--memtest`, `--memchurn`) measured flat — the leak needed a *lost audio
packet* to trigger. The chain that found it: per-10s memory telemetry → per-GC-
generation telemetry (all growth on the LOH, gen0/1/2 flat) → a full `dotnet-dump`
taken DURING casting, whose `dumpheap -stat` named it: a single `List<PcmData>`
backing array of 12.9GB. Root cause: on a missing packet, `RaopBufferDequeue`
returned a non-null buffer without advancing `FirstSeqNum`, so the caller's
`while (Dequeue() != null)` loop appended a `PcmData` forever. Fixed + regression-
locked (`AudioDequeueLeakTests`, verified to fail on the old code). Defence in
depth kept: bounded decoder queue, memory valve (blocking LOH-compacting GC above
1GB on a threadpool timer — a Background-priority DispatcherTimer is starved
during mirroring and never fired), Workstation+Concurrent GC with ConserveMemory.
Lesson: the harness can only catch what it exercises; the dump ended a day of
plausible-but-wrong theories.

## Dead ends / things that bit me

- **Abandoned crypto packages.** The original four crypto NuGets don't belong on
  .NET 10. Ported to BouncyCastle (see DECISIONS.md). Not a native dep — good.
- **`BinaryFormatter`** is a build error on modern .NET; the dead fallback branch
  was removed.
- **Makaretu version muddle.** `Makaretu.Dns.Multicast` 0.27.0 pins core
  `Makaretu.Dns` 2.0.1; the `ServiceProfile(string,string,ushort)` ctor exists in
  the netstandard2.0 build I compile against but not the net472 build, so API
  reflection can mislead. The high-level `ServiceDiscovery` query API is used for
  the self-check.
- **Binary plist integer typing.** The reader boxes integers as `short` (<4B),
  `int` (<8B) or `long` (8B), and the receiver hard-casts `streamConnectionID` to
  `Int64`. The synthetic sender therefore uses a value > `int.MaxValue` so it
  serialises to 8 bytes and round-trips as `long`.
- **No ffmpeg / no iPhone.** See UNKNOWNS.md for how "known H.264 stream" and
  decode latency are handled without them.
