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

## 3. Pixel-accurate H.264 decode and on-screen rendering  — UNVERIFIED
The decode/render path (WinRT MediaStreamSource + MediaPlayer frame server →
D3D11 texture → WriteableBitmap) **compiles and initialises** on this machine
(the D3D11 device + pipeline self-test passes on the NVIDIA GPU), but no frame
has ever been decoded to pixels, because there was no decodable 1080p stream to
feed it (the synthetic stream carries filler slice data to exercise crypto +
framing, not a real encoder output). Unknowns within this:
  - Whether `MediaStreamSource` accepts our in-band-SPS/PPS Annex-B samples and
    the timestamp/duration scheme without stalling.
  - Whether `CopyFrameToVideoSurface` + the D3D11→WriteableBitmap readback shows
    a correct, non-torn image, and at acceptable cost at 1080p60.
  - Colour/stride correctness of the BGRA copy.

## 4. End-to-end decode latency and the 250ms → Vortice decision  — NOT MEASURED
The brief says to measure MediaStreamSource latency and switch to a Vortice
MediaFoundation + D3D11 renderer if it exceeds 250ms, and to report both numbers.
I could measure only the **protocol-path** latency (arrival → decrypt → Annex-B
reframe): **~33 ms** on loopback. The **decode + present** latency cannot be
measured without a real decodable stream, so the 250ms comparison could not be
made autonomously and the Vortice fallback was **not** built (it is scaffolded in
intent only — see DECISIONS.md). The in-app diagnostics panel shows a live
"Decode lat" figure that becomes meaningful the moment a real device streams;
that is the number to read during your test.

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
