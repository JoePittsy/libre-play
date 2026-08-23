# DECISIONS

Every judgement call and its reasoning. Fixed decisions from the brief are not
re-litigated here; this records the ones I actually had to make.

## Foundation: lifted, not built on in place

The brief said to build on `SteeBono/airplayreceiver` and, if it could not be
made to build after three serious attempts, to lift its protocol layer into a
clean project.

SteeBono's project is a **.NET Core 2.2 console app** whose crypto depends on
four packages that are abandoned and do not restore/run cleanly on .NET 10:
`Chaos.NaCl.Core`, `Curve25519`, `curve25519-pcl`, and the legacy `BouncyCastle`
(1.8.6.1). It also hard-depends on native C++ `fdk-aac` / `alac` codec DLLs via
`LibraryLoader`, which the brief explicitly says to strip. Getting a 2.2 console
app with abandoned native-interop crypto to run as a **WPF library on .NET 10**
is not a "fix the TFM" job — the audio/codec removal plus crypto replacement
*is* the lift.

**Decision:** lift the protocol layer into a clean `LibrePlay.Protocol`
(`net10.0`) library, reusing SteeBono's protocol/crypto source essentially
verbatim (pairing, fp-setup, RTSP framing, packet framing, FairPlay OmgHax,
binary plist, mDNS TXT records) and leaving its audio + codec code behind. This
is the sanctioned fallback and it is honest about what changed.

The lifted code keeps its original `AirPlay.*` namespaces to minimise churn, and
`LibrePlay.Protocol` sets `<RootNamespace>AirPlay</RootNamespace>` so the
embedded FairPlay tables still resolve by their manifest name
`AirPlay.Resources.table_sN.bin`.

## Crypto port (the load-bearing change)

The abandoned packages were replaced with **BouncyCastle.Cryptography 2.5.1**
(pre-approved), in `src/LibrePlay.Protocol/Crypto/CurveCrypto.cs`:

| Was | Now | Why it's equivalent |
|-----|-----|---------------------|
| `Chaos.NaCl.Ed25519` sign/verify | `Ed25519Signer` / `Ed25519*KeyParameters` | Both implement RFC 8032 deterministically → identical public keys and signatures for the same seed. Verified against the RFC 8032 test vector (`CryptoRfcTests`). |
| `org.whispersystems.curve25519` DH | `X25519Agreement` | Both are RFC 7748 X25519 with standard clamping → identical shared secret. Verified against the RFC 7748 vector. |
| legacy `BouncyCastle` AES/CTR | `BouncyCastle.Cryptography` AES/CTR | Same API (`CipherUtilities.GetCipher("AES/CTR/NoPadding")`), maintained package. |

Chaos.NaCl exposed a 64-byte "expanded private key" (`seed || pub`); BouncyCastle
derives everything from the 32-byte seed, so the code now carries the seed.

**FairPlay `OmgHax` is unchanged** — byte-for-byte the SteeBono implementation,
including the 10 binary lookup tables. It is validated against **20 known-answer
vectors** taken directly from `openairplay/airplay2-receiver`'s `fp_decrypt.py`
(`FairPlayVectors.g.cs`, auto-generated; `FairPlayKatTests`). All 20 match.

## `BinaryFormatter` removed

`BinaryPlistWriter.AddData` had a `BinaryFormatter` fallback for non-`byte[]`
data values. `BinaryFormatter` is removed on modern .NET (SYSLIB0011, error). In
AirPlay every plist "data" value is already a `byte[]`, so that branch was dead;
it now throws `NotSupportedException` instead of depending on an insecure,
removed serializer.

## Audio is stripped, not stubbed — SUPERSEDED

*(Original decision, kept for the record:)* `AudioListener`, the `Decoders/*`,
`Models/Audio/*`, `LibraryLoader` etc. were removed and the receiver negotiated
video (stream type 110) only.

**Superseded on user request:** mirroring audio was re-added, with the user
explicitly approving the one exception to the no-native-deps rule it requires —
AAC-ELD has no Windows decoder, so `libfdk-aac-2.dll` (fetched from the official
MSYS2 repo, kept out of git for licence reasons) is loaded at runtime if present
next to the exe; absent, audio is off and video is unaffected. Playback is a
WinRT `AudioGraph` (managed). Later, "AirPlay just this video" (/play) gained the
URL's own audio track via the MF SourceReader (no extra native dep).

## Two audio buffering strategies, not one

Mirroring and /play are opposite audio problems, and one pipeline served both
badly (user-directed split). `AudioPlayer` selects a strategy on the shared
ring (`AirPlay.Utils.PcmRing`, platform-free and unit-tested):
- **LiveEdge** (mirroring): ≤~120ms queued, oldest dropped — real-time, matches
  the video path's present-latest. Fixed a constant ~1s audio lag.
- **Buffered** (/play): never trims, 4s depth, flush-on-seek, hold-on-pause —
  continuity over latency. The live-edge trim had been discarding the reader's
  audio bursts.
The RAOP jitter buffer waits only a short resend window for lost packets
(default 16 packets) before skipping the gap; waiting until the buffer filled
(~11s) silenced lossy streams.

## Memory: Workstation GC + a blocking valve, after the 12GB incident

After the leak's root cause (an infinite audio dequeue loop — see NOTES) was
fixed, the defence-in-depth stays: explicit Workstation+Concurrent GC with
`ConserveMemory=5`/`RetainVM=false` (mirroring allocates LOH-sized buffers that
the default settings hoard), a bounded decoder input queue (16, not 256 — MB-
sized AUs make deep queues hold hundreds of MB live), and a memory valve on a
**threadpool** timer (a Background-priority DispatcherTimer is starved during
mirroring) that forces a *blocking* LOH-compacting GC above 1GB
(`LIBREPLAY_MEMVALVE_MB`; non-blocking collection proved unable to keep up).

## mDNS

Managed via `Makaretu.Dns.Multicast` 0.27.0 (which pins `Makaretu.Dns` 2.0.1) —
no Apple Bonjour, no native dependency, as required. `AirPlayReceiver` can
advertise on all adapters or bind to one chosen adapter's address (for the
diagnostics adapter dropdown). The self-check (`MdnsSelfCheck`) uses the same
library's `ServiceDiscovery` to query the local machine and assert the SRV port
and the TXT keys iOS needs.

## Verification approach (no iPhone)

- **FairPlay:** 20 reference KAT vectors.
- **Pairing crypto:** RFC 8032 / RFC 7748 KAT vectors.
- **End to end:** a headless synthetic *sender* (`SyntheticSender`) drives a real
  in-process receiver through pair-setup → pair-verify → fp-setup → RTSP SETUP →
  AES-CTR-encrypted H.264, and the harness asserts the receiver decrypts and
  reframes to Annex-B. See `SelfTestRunner`, exposed via `--selftest`.
- The synthetic sender is written against the **receiver's own wire contract**,
  not a captured iOS trace (none available). It therefore proves the state
  machine + crypto + framing are internally correct, not Apple-wire fidelity.
  See UNKNOWNS.md.

## Ports

SteeBono's port wiring is preserved: RTSP/pairing control on `AirTunesPort`
(default 5000, advertised as `_raop._tcp`), and the AirPlay service / mirroring
data channel on `AirPlayPort` (default 7000, advertised as `_airplay._tcp`). I
did not second-guess this; it is the layer the brief says to build on.

## Video path — MediaStreamSource chosen; Vortice fallback NOT built — SUPERSEDED

**Superseded after real-device testing:** the frame-server path stalled its
presentation clock on live streams (~7-9s in) and was replaced with a direct
Media Foundation H.264 decoder MFT plus a D3D11 video-processor for NV12→BGRA
(full-range BT.709) — effectively the "Vortice fallback" became the primary.
Details and the evidence trail are in NOTES ("Video path"). The original
reasoning below is kept for the record.

The brief: implement `MediaStreamSource` (BufferTime=0, RealTimePlayback=true)
first, measure end-to-end latency, and switch to Vortice MediaFoundation + D3D11
if it exceeds 250ms, reporting both numbers.

**Decision:** implemented the WinRT `MediaStreamSource` + `MediaPlayer`
frame-server path (the H.264 decoder MFT is handled internally by Windows;
`BufferTime = TimeSpan.Zero`, `RealTimePlayback = true`, `IsLive = true`).
Decoded frames are copied via `CopyFrameToVideoSurface` into a D3D11 texture I
own (Vortice.Direct3D11) and read back into a WPF `WriteableBitmap`. I chose the
CPU readback over the D3D9/`D3DImage` shared-surface bridge deliberately: it is
far less fragile, needs a single documented native interop
(`CreateDirect3D11SurfaceFromDXGISurface`), and is the difference between a
working app and one that might not run — which the brief prioritises.

**I did not build the Vortice fallback renderer**, for an honest reason: the
250ms trigger is a *measured decode+present latency*, and I cannot measure that
without a real decodable 1080p stream (no iPhone, no ffmpeg, no encoder). The
only latency I could measure is the **protocol path** (arrival → decrypt →
Annex-B reframe): ~33 ms on loopback. So the switch condition never had an input.
Rather than build a second full renderer I couldn't benchmark or verify, I
implemented the mandated primary well and left the fallback documented. The
diagnostics panel reports live decode latency the moment a real device streams —
that is the number to compare against 250ms in the field. See UNKNOWNS #3/#4.

## Rendering readback vs. zero-copy

Copying every 1080p frame CPU-side is not the lowest-latency option, but it is
robust and lets the pipeline show pixels in classic WPF without D3D9 interop. If
real-device latency turns out too high, the documented next step is the Vortice
MF + D3D11 swapchain in a child HWND (`HwndHost`) the brief describes.

## Diagnostics: PowerShell/netsh over COM

Network-profile read/write uses the `NetConnectionProfile` PowerShell cmdlets and
firewall rules use `netsh advfirewall`, rather than `INetworkListManager` /
`INetFwPolicy2` COM. Reason: far less interop surface, no CLSID marshalling, and
these are stable built-in commands. Cost: a short-lived child process per action
(acceptable for diagnostics). Elevation is detected up front and the not-elevated
path gives a clear message instead of failing silently.

## Firewall rules

First run (and an on-demand button) create inbound rules for UDP 5353 (mDNS) and
TCP+UDP on both AirPlay ports, scoped to `private,domain` profiles. Not elevated
→ a plain-English message telling the user exactly which ports to allow. The app
runs `asInvoker` (no forced UAC on launch), per the brief's "clear message if it
lacks the privileges" wording.

## Single-file publish

`PublishSingleFile`, `SelfContained`, `IncludeNativeLibrariesForSelfExtract`,
`win-x64`, all in the csproj so `dotnet publish -c Release` alone produces one
`LibrePlay.exe` (~167 MB; includes the .NET runtime, WPF, the Windows SDK
projections and Vortice natives). Not Native AOT (AOT + COM/WinRT interop is
trouble, per the brief). Verified: the published single file runs `--selftest`
to a full PASS, so native self-extract works.

## Legacy PIN pairing (opt-in) + advertised resolution

Two spec features added on request.

**PIN pairing** — the native iOS PIN flow (the user chose this over a PC-side approval
gate). Implemented as the legacy AirPlay SRP6a device-verification: `/pair-pin-start`
displays a PIN in the Hub, `/pair-setup-pin` runs SHA-1 SRP6a over the RFC 5054 2048-bit
group with Apple's K/M1/M2 formulas, then an AES-GCM Ed25519 key exchange (BouncyCastle
GCM — the BCL `AesGcm` rejects Apple's 16-byte IV). Strictly opt-in: only when the Hub
toggle is on do we advertise pw=true / the PIN flag and route pairing through SRP, so the
proven transient path is untouched when off. The crypto is verified (RFC 5054 KAT for x,
full synthetic round-trip, wrong-PIN rejection); iOS-wire acceptance is device-unverified
and flagged HIGH RISK in UNKNOWNS — the honest reason it's labelled "experimental" in the UI.

**Resolution** — the `/info` `displays` widthPixels/heightPixels are now configurable
(Hub → RECEIVER → Resolution) instead of hardcoded 1080p, so we advertise what we support
and iOS mirrors toward it. Dropped the inherited AirServer EDID blob (it described their
panel and would contradict a configurable size). iOS may still scale to its own aspect.
