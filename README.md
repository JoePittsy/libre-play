# LibrePlay

A Windows 11 desktop app that turns your PC into an **AirPlay receiver** for an
iPhone over Wi-Fi. It advertises itself over mDNS/Bonjour, shows up in the
iPhone's *Screen Mirroring* list, and plays the phone's screen — **with audio**
— in a window. It also handles "AirPlay just this video" for non-DRM media.

> **Status: work in progress — but it works.** Screen mirroring with audio is
> verified end-to-end on a real iPhone (pairing → FairPlay → RTSP → decode →
> render, through app launches, orientation changes, and hour-long sessions).
> Some features are rough or missing; see below.

- **WPF on .NET 10** (`net10.0-windows10.0.26100.0`), single-file
  self-contained `win-x64` exe.
- Protocol layer originally lifted from the MIT-licensed
  [SteeBono/airplayreceiver](https://github.com/SteeBono/airplayreceiver),
  since heavily reworked; crypto ported to BouncyCastle. MIT-clean (no GPL).
- Managed mDNS via Makaretu.Dns — no Apple Bonjour, no native install.

## What works

**Screen mirroring (device-verified)**
- H.264 video: AES-CTR decrypt → Media Foundation decoder (low-latency MFT)
  → GPU NV12→BGRA (D3D11 video processor, CPU fallback) → WPF render in a
  borderless viewer window. Full-range BT.709 colour, aperture crop.
- **Mirroring audio**: AAC-ELD decoded via native fdk-aac, played through the
  WinRT AudioGraph at the live edge (~120 ms buffer). Survives packet loss
  (RTP resend requests on the RAOP channel).
- Auto-reconnect watchdog; keeps advertising after a session drops.

**AirPlay video ("AirPlay just this video")**
- HTTP control server (`/play`, `/rate`, `/scrub`, `/stop`, playback-info).
- Plays progressive HTTP media (MP4 etc.) with its audio track, via a Media
  Foundation source reader. This is the roughest area — see gaps below.

**Pairing & crypto**
- Transient pairing (`pair-setup` / `pair-verify`, X25519 + Ed25519) and the
  FairPlay `fp-setup` handshake with OmgHax key unwrap, validated against 20
  known-answer vectors plus RFC 8032/7748 test vectors.
- Optional **pairing PIN** (legacy SRP6a) — crypto is KAT-verified, but iOS
  wire acceptance is still unverified; treat as experimental.

**App & quality of life**
- Two-window UI: a Hub (status, device rename, adapter picker, advertised
  resolution, PIN toggle, diagnostic checks with one-click fixes) and a
  standalone aspect-fit viewer with manual rotate.
- Diagnostics: network-profile detection (with "Set to Private" fix), VPN /
  virtual-adapter warnings, firewall rule setup (`netsh`), live fps/latency
  stats, rolling logs in `%APPDATA%\LibrePlay`.
- Settings persisted to `%APPDATA%\LibrePlay\settings.json` (device name,
  adapter, rotation, resolution, window geometry, PIN).
- Headless `--selftest` covering the full offline chain, plus an xunit suite.

### Audio needs one extra DLL

AAC-ELD decoding uses **`libfdk-aac-2.dll`**, which is *not* in the repo
(Fraunhofer FDK licence). Drop it in `native/` (or next to the exe) — e.g.
from MSYS2: `pacman -S mingw-w64-x86_64-fdk-aac`. Details in
[TESTING.md](TESTING.md). Without it, mirroring still works — video only.

## Missing / known gaps

- **AirPlay 2 is not implemented** — this is an AirPlay-1-style receiver
  (RAOP + mirroring + AirPlay video). No buffered-audio mode, no multi-room.
- **HLS (`.m3u8`) casting is unreliable** — the Media Foundation source
  reader doesn't open HLS dependably, and iOS often hands over HLS URLs.
  Progressive MP4 works. **DRM media (Netflix, Disney+, Apple TV) can never
  play** — no FairPlay content keys; it fails gracefully.
- **Audio codecs**: only AAC-ELD (what iOS mirroring actually uses) is truly
  supported. **ALAC is not supported**, and the PCM fallback path is broken.
- **Volume control isn't applied** — the iPhone's `SET_PARAMETER volume:` is
  parsed and raised as an event, but nothing subscribes to it yet.
- **A/V sync is approximate** — video paces on its own PTS, audio plays as
  delivered. In-sync by ear for mirroring; URL playback isn't PTS-aligned.
- **Single session** — a new connection tears down the previous one.
- **PIN pairing** unverified against real iOS (may use HomeKit pairing).
- Rotation is a viewer-side transform, not stream negotiation; the advertised
  resolution is a hint iOS may override.
- Apple wire-format fidelity beyond what a real iPhone has exercised is
  unproven — the self-test's synthetic sender validates internal consistency,
  not Apple's exact bytes. Full risk list in **[UNKNOWNS.md](UNKNOWNS.md)**.

## Build & run

```bash
# one-command single-file publish
dotnet publish src/LibrePlay.App/LibrePlay.App.csproj -c Release
```

Output: `src/LibrePlay.App/bin/Release/net10.0-windows10.0.26100.0/win-x64/publish/LibrePlay.exe`

Run it, then on the iPhone: **Control Centre ▸ Screen Mirroring ▸ LibrePlay**.
Full instructions and failure modes are in **[TESTING.md](TESTING.md)**.

### Verify without an iPhone

```bash
LibrePlay.exe --selftest        # headless full-chain pass/fail report
dotnet test                     # xunit: FairPlay KATs, RFC crypto, SRP, full chain, audio buffers
```

## Layout

```
src/LibrePlay.Protocol   net10.0 library: listeners, pairing, FairPlay, RAOP
                         audio, plist, mDNS, and the self-test harness.
src/LibrePlay.App        WPF app: Hub + viewer, video decode/render, audio
                         playback, diagnostics, firewall, --selftest.
tests/LibrePlay.Tests    xunit: KATs, crypto vectors, full-chain + audio regressions.
```

See **[DECISIONS.md](DECISIONS.md)** for every judgement call and
**[NOTES.md](NOTES.md)** for how AirPlay works here.

## License

MIT — see [LICENSE](LICENSE).
