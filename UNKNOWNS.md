# UNKNOWNS — what could not be verified without a real iPhone

No iPhone and no macOS AirPlay sender were available during the build, and there
is no ffmpeg or H.264 encoder on the machine. Everything below is therefore
either unverified or verified only indirectly. Ranked by how likely each is to
be the thing that breaks on first contact with real hardware.

## Legacy PIN pairing (SRP) — rebuilt against device-verified references, device confirm pending
Opt-in "Require a PIN to pair" (Hub → RECEIVER). First device contact (2026-08-24 log) proved
iOS DOES drive the legacy flow (/pair-pin-start, /pair-setup-pin) — and rejected the original
proof ("WRONG PIN"). Root causes found by diffing against two device-verified implementations
(UxPlay lib/srp.c server, pair_ap pair_fruit.c client): (1) the SRP identity I must be the
client's `user` device id from step 1, not "Pair-Setup" — it feeds both the verifier and M1;
(2) M1/M2/K use MINIMAL-length serialisations (H(g)=SHA1(0x02), not padded) while k and u stay
padded — Apple mixes both; (3) the client's epk is AES-GCM'd under IV+1 (last byte only, no
carry) and expects our reply under IV+2. Also: a wrong PIN must NOT drop the SRP state — iOS
retries step 1 on a fresh connection without a new pair-pin-start; failures now return 470.
All fixed and covered by LegacySrpPairingTests (RFC 5054 x vector, synthetic round-trip with
the corrected formulas, wrong-PIN rejection). Still pending: one real-device pass to confirm
step 2/3 acceptance end-to-end. Strictly opt-in; toggle off restores the proven transient path.

## Advertised resolution — implemented, iOS adaptation is device-dependent
Hub → RECEIVER → Resolution sets widthPixels/heightPixels (and rotation) in /info. This is the
size we advertise; iOS mirrors toward it but may still scale to the device's own aspect, and the
exact pixel dimensions iOS chooses for mirroring are not fully receiver-controlled. Verified: the
value reaches /info and changes the advertised display; NOT verified: how strictly a real iPhone
honours each option. The inherited AirServer EDID blob was removed (it described their 1080p panel
and would contradict a configurable size); if a device needs an EDID, that's a known follow-up.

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

## Mirroring audio (AAC-ELD) — RESOLVED: verified on a real iPhone
The full pipeline works on-device: RAOP UDP 7002/7003 → AES-CBC decrypt → AAC-ELD
decode via native fdk-aac → PCM → WinRT AudioGraph. Confirmed by ear (Balatro
music + interaction sounds in sync) and by telemetry (`audio:` log line —
pcmPackets/quantaServed rising, buffered ~≤120ms, no errors).
The road there (details in NOTES / commit log): a WinRT byte-access cast bug made
it silent; a control/data thread race crashed it; a missing-packet infinite loop
in the RAOP dequeue leaked 12GB (heap-dump-diagnosed, regression-locked); a ~1s
standing ring depth made audio lag video by ~1s (fixed by live-edge trim,
`LIBREPLAY_AUDIO_MS`); and waiting ~11s for lost-packet resends silenced lossy
streams like TikTok (fixed by a short resend window, `LIBREPLAY_AUDIO_RESEND`).
Residual: the audio listener only starts if `libfdk-aac-2.dll` is next to the
exe; otherwise audio is disabled and video is unaffected.

## AirPlay-video ("AirPlay just this video") — partially working; ROUGHEST AREA
The iOS handshake works on-device (real /play requests arrive and play), video
plays for progressive MP4, and the URL's own audio track is now decoded
(SourceReader → PCM 44.1k/2/16) into the shared AudioGraph using a dedicated
**Buffered** strategy (never trims, 4s depth, flush-on-seek, hold-on-pause) —
distinct from mirroring's LiveEdge strategy. Still open:
  - **User-reported "very dodgy" on TikTok, not yet re-tested since the Buffered
    strategy split.** Next diagnostic: the log prints the /play URL — if it's an
    HLS playlist (.m3u8, now flagged with an explicit warning at open) the
    problem is the source format, not our pipeline.
  - **HLS (.m3u8):** MF's SourceReader does not reliably open HLS, and iOS often
    hands over HLS. Progressive MP4 plays; HLS may not. A real fix likely means a
    different media backend for HLS.
  - **A/V sync is approximate:** video paces to its own PTS, audio plays on the
    graph clock as delivered. Continuity is fixed; a constant audio lead/lag
    would need PTS-based alignment (known, non-trivial next step).
  - **DRM:** Netflix/Disney+/Apple TV hand over FairPlay-encrypted HLS — cannot be
    played (no keys). This fails gracefully (logged, share not crashed).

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
  - iOS's actual H.264 decodes cleanly — confirmed on-device (continuous decode
    through app launches, rotations, hour-long sessions).
  - Colour fidelity — RESOLVED on-device: iOS mirrors **full-range BT.709**; both
    the GPU video-processor path and the CPU fallback now convert accordingly,
    and the coded-frame padding (green right edge) is cropped to the
    minimum-display-aperture.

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
