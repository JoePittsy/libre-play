# UNKNOWNS — what could not be verified without a real iPhone

No iPhone and no macOS AirPlay sender were available during the build, and there
is no ffmpeg or H.264 encoder on the machine. Everything below is therefore
either unverified or verified only indirectly. Ranked by how likely each is to
be the thing that breaks on first contact with real hardware.

## 1. Apple wire-format fidelity of pairing / fp-setup / SETUP  — HIGHEST RISK
The synthetic sender is written against **this receiver's own contract**, not a
captured iOS trace. So the crypto and state machine are proven internally
consistent (pair-setup → pair-verify → fp-setup → SETUP all pass on loopback),
but if real iOS sends a header, ordering, plist field, or fp-setup mode the
lifted SteeBono code doesn't anticipate, only a device will reveal it. This is
the most probable first-contact failure. Capture: the console log from tap to
failure (see TESTING.md).

## 2. The advertised `pk` does not match the receiver's real Ed25519 key
The mDNS TXT `pk` and the `/info` `pk` are hard-coded constants inherited from
SteeBono, while the actual pair-setup public key is derived from the fixed seed
`0x00..0x1F`. Transient AirPlay pairing appears not to cross-check these, but a
stricter iOS build could reject the receiver. Fix if needed: derive the TXT `pk`
from the real Ed25519 public key.

## Mirroring audio (AAC-ELD) — built; playback verified, decode needs a codec DLL
Added on request (originally excluded because Windows has no AAC-ELD decoder). The
full pipeline is implemented: audio RTP receive on UDP 7002/7003 → AES-CBC decrypt
→ AAC-ELD decode via native fdk-aac (P/Invoke to libfdk-aac-2.dll) → PCM → WinRT
AudioGraph playback.
Verified on this machine: the AudioGraph playback path initialises AND serves audio
quanta from PCM cleanly (self-test: 40 quanta, no error — after fixing a WinRT
IMemoryBufferByteAccess cast bug that had made audio silent); and
with the real fdk-aac (libfdk-aac-2.dll, fetched from the official MSYS2 repo) the
**AAC-ELD decoder binding is verified** — aacDecoder_Open + aacDecoder_ConfigRaw
succeed (rc=0), the PCM frame size is correct (1920B = 480×2×16-bit), and dispose
is clean after fixing a heap-corruption bug in the lifted code (see below).
NOT verifiable here (residual risks):
  - **Decoding real ELD frames from a device.** Open/config are proven, and Fill/
    DecodeFrame use the same binding pattern, but no actual iOS ELD access unit has
    been decoded to PCM — that's device-verified. If it's silent/garbled, the log
    shows the decoder error code per frame.
  - The audio listener only starts if `libfdk-aac-2.dll` is next to the exe;
    otherwise audio is disabled and video is unaffected.
  - **A/V sync.** Audio is played as it arrives via a ~1s ring buffer with the
    decoder's own timing; lip-sync against the video path is untuned and unverified.
  - **Decrypt/format specifics** (AES-CBC keying, ELD ASC config, 480-sample
    frames) are lifted from SteeBono and unverified against a live device.

## AirPlay-video ("AirPlay just this video") — built; player verified, iOS/HLS not
Added on request (beyond the original brief, which excluded HLS/video streaming).
The URL player is verified headlessly (`--selftest` writes a real H.264 MP4 and
plays it back through the actual `AirPlayVideoPlayer`: open URL → decode → present).
Unverified without the device / network:
  - Whether iOS actually drives our persistent control listener on the AirPlay
    port with the /play, /rate, /scrub, /stop, /playback-info sequence we
    implemented (the handshake is written to the known AirPlay-video protocol, not
    a captured trace).
  - **HLS (.m3u8):** MP4 playback is proven, but Windows Media Foundation's
    SourceReader does not reliably open HLS playlists, and iOS often hands over
    HLS. Progressive MP4 URLs (some Reddit/Safari content) will play; HLS may not.
  - **DRM:** Netflix/Disney+/Apple TV hand over FairPlay-encrypted HLS — cannot be
    played (no keys). This fails gracefully (logged, share not crashed).
  - The mirror↔video port hand-off (stop mirroring listener → bind control
    listener and vice-versa) works in the self-test but is timing-sensitive on
    real hardware.

## RESOLVED — verified against a real iPhone
Live screen mirroring works end to end on a real iPhone, including through an app
launch + orientation change (Balatro): pairing, FairPlay, RTSP SETUP, continuous
encrypted-H.264 decode, and on-screen rendering all confirmed. The items below are
kept for history / residual risk.

The road there (see NOTES "Video path"): the WinRT MediaPlayer frame server was
replaced with a direct Media Foundation H.264 decoder after its VideoFrameAvailable
event proved to stall on live streams; a raw-pointer NV12→BGRA out-of-bounds read
that crashed the process on detailed scene-changes was fixed with a corrected,
bounds-checked converter plus process-wide crash logging.

## 3. H.264 decode  — VERIFIED on real hardware
The decode path was reworked to drive the **Media Foundation H.264 decoder MFT
directly** (no WinRT MediaPlayer frame server — that path stalled its
presentation clock after ~7-9s on a real device; see NOTES). The `--selftest`
now **encodes real H.264 with Windows' encoder MFT and decodes it back through
the app's exact decode path**, asserting continuous decoded frames at the right
size with non-trivial pixels (~11 ms latency). So decode itself is verified on
this machine. What a real device still exercises for the first time:
  - Whether iOS's actual H.264 (its specific SPS/PPS, long P-frame GOPs) decodes
    as cleanly as the encoder-round-trip stream (very likely — same decoder).
  - Colour fidelity: the NV12→BGRA conversion assumes BT.709 limited-range. If
    iOS mirrors as full-range or BT.601 the colours will look slightly off
    (easy tweak in `MfH264Decoder.ConvertNv12ToBgra`).

## 4. End-to-end decode latency  — measured in the self-test
Decode latency through the real path measures ~7-27 ms per frame in the
encoder→decoder self-test, and protocol-path latency (arrival → decrypt →
reframe) is ~33 ms on loopback — both far under the brief's 250 ms threshold, so
no fallback renderer was needed. The diagnostics panel shows live decode latency
during a real session.

## 5. FairPlay acceptance by a live device
OmgHax key **unwrap** is proven against 20 reference vectors, but a real
`fp-setup` round trip (reply-message bytes for the mode iOS actually requests)
is exercised only structurally by the synthetic sender.

## 6. FairPlay-protected "black screen" detection
The heuristic samples decoded-frame luma and flags a suspected-protected stream
when it stays near-black. Since no real frames have been decoded, the threshold
(`avg < 4`) is a guess and may false-positive on genuinely dark content or
false-negative on partially-black DRM output.

## 7. Network-profile "Set to Private" and firewall rule creation
These shell out to `Set-NetConnectionProfile` and `netsh advfirewall` and require
elevation. The **not-elevated** paths (detection + clear message) are exercised;
the **elevated success** paths were not run elevated in this environment, so the
exact success/permission behaviour on your machine is unconfirmed. They are
standard commands, but treat first use as unverified.

## 8. mDNS visibility to iOS specifically
The mDNS advertise + self-check passes on loopback/multicast **on this PC** (the
service, port, and TXT keys are found and correct). Whether iOS's stricter
Bonjour browser lists it — and whether Makaretu's multicast reaches the iPhone
across your particular Wi-Fi/AP — is unverified. VPN/virtual adapters and AP
client-isolation are the usual culprits; the diagnostics panel flags the first.
