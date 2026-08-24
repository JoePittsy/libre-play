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
(Fraunhofer FDK licence). Easiest path: in the hub, the **Mirroring audio** check row
shows an **Install codec** button that fetches it from MSYS2, verifies its checksum, and
drops it next to the exe (restart to enable). Or do it by hand — `pacman -S
mingw-w64-x86_64-fdk-aac` and copy the DLL in. Details in [TESTING.md](TESTING.md).
Without it, mirroring still works — video only.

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

## Remote control (iOS) — tap, swipe & type the phone

AirPlay is view-only by design. LibrePlay adds the **input** half with
[WebDriverAgent](https://github.com/appium/WebDriverAgent) (WDA), the Appium XCUITest
runner Apple's own tooling and commercial device farms build on — no jailbreak, no MDM.
Once set up, connect AirPlay as usual and **input just works**: click the mirrored screen
to tap, drag to swipe, scroll to flick, type on your keyboard, and use the viewer's
Home / App-switcher / Lock buttons. Hold **Alt** to move the viewer window instead of
tapping. If WDA is down, the viewer stays exactly as it is today (view-only) — the AirPlay
path is never blocked.

It's driven entirely in-app: LibrePlay signs the WDA app, installs it, launches it (with
[go-ios](https://github.com/danielpaulus/go-ios)), keeps it alive across its notorious
crashes, and dispatches input. You don't need a Mac or Xcode. All three bundled tools
(go-ios, zsign, the WDA IPA) ship pinned in `third_party/ios-control/`.

### Prerequisites

1. **Apple device support on Windows** — install the **Apple Devices** app (or iTunes) so
   go-ios can see USB devices (it talks to Apple's usbmux service on `127.0.0.1:27015`).
2. **A signing identity** — a `.p12` certificate + `.mobileprovision` profile from your
   Apple Developer account:
   - **Paid ($99/yr):** certificate/profile last a year — set up once, forget for a year.
   - **Free:** 7-day certificate, 3-app limit; the hub shows an expiry countdown with a
     one-click **Re-sign now**. The profile **must include your phone's UDID**.
   - Exporting: create an **Apple Development** certificate and a matching **provisioning
     profile** (include your device) in the Apple Developer portal or via Xcode on any Mac
     you have access to, then export the certificate as `.p12` (with a password) and
     download the `.mobileprovision`. Automating this login in-app is scoped as **Backend B**
     — see [docs/ios-control-backend-b.md](docs/ios-control-backend-b.md) (not implemented;
     honest feasibility assessment included).
3. **One-time USB pairing** — plug the iPhone in **once** and tap **Trust**. This establishes
   the lockdown trust everything else runs over. First WDA launch (and relaunch after a
   crash) may need the cable; input dispatch itself is wireless once WDA is up. First contact
   is *not* wireless — don't unplug until setup completes.
4. **Developer Mode** — after the first WDA install, enable **Settings › Privacy & Security ›
   Developer Mode** on the phone (it reboots). The wizard detects and waits for this.

Phone and PC must share a network (same Wi-Fi, or a routed one like Tailscale). Host and
ports are configurable in settings.

### Set up

Hub → **Remote control (iOS)** card → **Set up remote control**: pick the device, import your
`.p12` + `.mobileprovision` (password stored with Windows DPAPI), then **Sign & install**.
Enable Developer Mode when prompted, press **Continue**, and toggle the feature on. **Repair**
re-signs and reinstalls at any time (idempotent).

#### Free Apple ID path (experimental)

To avoid needing a Mac to produce a free-account identity, LibrePlay can drive
[Sideloader](https://github.com/Dadoum/Sideloader) to sign in with an Apple ID and sign +
install WDA directly. Because Sideloader is **GPL-3.0** (LibrePlay is MIT), it is **not bundled**
— fetch it once:

```powershell
pwsh tools/fetch-sideloader.ps1
```

That downloads a pinned Sideloader build into `%APPDATA%\LibrePlay\sideloader\` and prints the
one remaining manual step (MSVC `libimobiledevice` + `libplist` + OpenSSL DLLs beside it). Then
the setup wizard shows **Use a free Apple ID** → **Test sign-in** proves login works, **Sign in
& install WDA** does the whole thing. **This is experimental and uses unofficial Apple endpoints
(like AltStore/SideStore) — it can, rarely, get an Apple ID flagged; use a spare ID if cautious.**
The manual `.p12` path above remains the default and is unaffected. Design notes and the
auto-renew plan are in [docs/ios-control-backend-b.md](docs/ios-control-backend-b.md).

### Troubleshooting — the diagnostics self-test

The card's **Diagnostics** runs a step-by-step self-test; each step is ✓/✗ with a fix:

| Step | If it fails |
|------|-------------|
| **Apple device service** | Install the Apple Devices app / iTunes (serves usbmux on `127.0.0.1:27015`). |
| **Pairing (USB trust)** | Plug in via USB once and tap **Trust** on the phone. |
| **Developer Mode** | Enable it on the phone (Settings › Privacy & Security › Developer Mode); it reboots. |
| **WebDriverAgent installed** | Run **Set up remote control** (sign + install). |
| **Tunnel (iOS 17+)** | Starts automatically on connect (userspace mode — no admin needed). If it won't come up, confirm the phone is plugged in and Apple device support is installed. |
| **WDA responding (8100)** | Start AirPlay mirroring so LibrePlay learns the phone's IP (or set a host override); confirm PC and phone share a network. |
| **Create session / Test tap** | A failure here usually means WDA's signature lapsed (free account, 7 days) — **Re-sign now**. |
| **Calibration** | Sends a centre tap; confirm it landed dead-centre. If off, the phone likely rotated after connecting — reconnect AirPlay so stream and WDA agree on orientation. |
| **Screenshot** | Diagnostics only (live video stays AirPlay); an empty capture points at a dead WDA session. |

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
src/LibrePlay.IosControl net10.0 library: iOS remote control — go-ios wrapper,
                         WDA HTTP client, zsign signing, coordinate mapper,
                         control-session state machine (no WPF/WinRT deps).
src/LibrePlay.App        WPF app: Hub + viewer, video decode/render, audio
                         playback, diagnostics, firewall, iOS-control UI, --selftest.
tests/LibrePlay.Tests    xunit: KATs, crypto vectors, full-chain + audio regressions,
                         WDA envelope/actions, coordinate mapping, state machine.
third_party/ios-control  pinned go-ios / zsign / WDA IPA (committed, copied by build).
```

See **[DECISIONS.md](DECISIONS.md)** for every judgement call and
**[NOTES.md](NOTES.md)** for how AirPlay works here.

## License

MIT — see [LICENSE](LICENSE).
