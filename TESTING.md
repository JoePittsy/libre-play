# TESTING — how to test LibrePlay with your iPhone

I could not test against a real iPhone (none available during the build), so this
is the exact procedure for **you** to run. Please follow it in order and, if it
fails, capture what each step below asks for and send it back.

## 0. Build / get the app

One command produces the single self-contained exe (the RID and single-file
settings live in the csproj):

```bash
dotnet publish src/LibrePlay.App/LibrePlay.App.csproj -c Release
```

The exe lands at:
`src/LibrePlay.App/bin/Release/net10.0-windows10.0.26100.0/win-x64/publish/LibrePlay.exe`
(a prebuilt copy is also in `publish/LibrePlay.exe`).

Before anything else, confirm the offline self-test passes on your machine:

```bash
LibrePlay.exe --selftest
```

Expect `OVERALL: PASS` and a report written to
`%TEMP%\libreplay-selftest.txt`. If this fails, capture that file — the problem
is local (build/GPU/mDNS), not the iPhone.

## 1. Same network

- PC and iPhone must be on the **same Wi-Fi / subnet**.
- Prefer a home/office network. Public Wi-Fi and "client isolation" / guest
  networks block the device-to-device traffic AirPlay needs.

## 2. Launch LibrePlay

Double-click `LibrePlay.exe`. You should see the **Hub** — a compact dark window
with a pulsing beacon and "Ready to connect", a RECEIVER card (rename the
advertised name, pick a network adapter) and a CHECKS list (network profile,
VPN, firewall, decoder, audio) with green/amber/red status dots and one-click
fix buttons. The mirrored screen itself opens in a separate borderless window
when a phone connects.

**First run** may pop a firewall message:
- If you launched **as Administrator**, it creates the firewall rules and says so.
- If **not**, it explains which ports to allow (UDP 5353; TCP+UDP 5000 and 7000).
  Windows may also show its own "Allow LibrePlay on private networks?" prompt —
  click **Allow**. For the smoothest first run, right-click ▸ **Run as
  administrator** once so the rules get created for you.

### Check the CHECKS list before you try the phone
- **Network profile** must be green. Red = a network is set to Public (the #1
  reason the phone can't see the PC) — click **Set to Private** (needs admin).
- **VPN & virtual adapters**: amber means a VPN/Tailscale/virtual adapter may
  swallow the advertisement — pick your real Wi-Fi adapter in RECEIVER ›
  Network, or turn the VPN off.
- **Windows Firewall**: amber = no LibrePlay rules found; click **Allow
  LibrePlay** (or accept Windows' own allow prompt).

## 3. Start mirroring from the iPhone

1. Open **Control Centre** (swipe down from the top-right corner).
2. Tap **Screen Mirroring**.
3. Within a few seconds **LibrePlay** should appear in the list. Tap it.

What you should see, in order:
- The Hub's beacon turns green: **iPhone connected**, with a live
  resolution / fps / Mbps / latency line.
- A separate borderless **screen window** opens showing your iPhone within ~1
  second, sized to the phone's aspect ratio.
- Hover the screen window for its controls: rotate, keep-on-top, fullscreen
  (also F11 / double-click), hide — and a live stats chip. Drag anywhere to
  move; resize from any edge (aspect stays locked).

## 4. Things to try

- Rotate the phone → the picture should follow.
- Play a normal video (Photos, YouTube in-app) → should mirror fine.
- Open **Netflix / Disney+ / Apple TV** and play protected content → you'll get a
  **black screen**, and the panel shows a red note explaining this is expected
  (FairPlay DRM), not a bug.
- **Resolution** (RECEIVER → Resolution): pick a size, reconnect the iPhone, and check the
  advertised resolution changes (iOS may still scale to its own aspect).
- **Require a PIN to pair** (RECEIVER toggle, experimental): turn it on, reconnect from the
  iPhone; it should now ask for a code, and the Hub shows a 4-digit PIN to type. If iOS refuses
  to pair, turn the toggle back off (normal mirroring is unaffected) and send the console log —
  the SRP crypto is verified in tests but iOS acceptance is device-unverified.
- Lock the phone / stop mirroring → the window returns to "Waiting…", and
  starting mirroring again should reconnect automatically.

## Enabling mirroring audio (optional)

Hearing the phone's audio while mirroring needs a native **AAC-ELD** decoder,
which Windows does not provide. LibrePlay uses **fdk-aac** for it. Without the DLL,
video mirroring works exactly as before and audio is simply off (the Diagnostics
panel says so).

To turn audio on, put **`libfdk-aac-2.dll`** in the **same folder as
`LibrePlay.exe`**, then restart. Easiest way to get it:

1. Install MSYS2 (https://www.msys2.org), open the MSYS2 shell, and run:
   ```bash
   pacman -S mingw-w64-x86_64-fdk-aac
   ```
2. Copy `C:\msys64\mingw64\bin\libfdk-aac-2.dll` next to `LibrePlay.exe`. If it
   fails to load, also copy its mingw runtime deps from that same folder
   (`libgcc_s_seh-1.dll`, `libwinpthread-1.dll`, `libstdc++-6.dll`).

The Diagnostics panel's **Audio** line shows the state: "On (WinRT AudioGraph)",
"Off — libfdk-aac-2.dll not found…", or an audio-device error. Mirroring audio is
device-verified (in sync, survives packet loss). DRM apps (Netflix) won't produce
audio either. "AirPlay just this video" (/play) also plays the URL's own audio
track — that path is newer and rougher (see UNKNOWNS).

## Diagnostic flags, env vars, and the log

The log is at `%APPDATA%\LibrePlay\libreplay-log*.txt` (rolls daily) and every
~10s records four telemetry lines worth reading when something is off:
- `mem: workingSet/private/gcHeap/threads` — should stay ~flat (~300MB casting).
- `gc: … loh=…` — which GC generation holds the memory (LOH = big buffers).
- `audio: strategy/hold/pcmPackets/quantaServed/buffered/lastErr` — pcmPackets
  rising = decoded audio flowing; quantaServed rising = the speakers consuming
  it; buffered ~≤120ms in mirroring (LiveEdge), deeper is fine for /play
  (Buffered).
- `raop: received/delivered/skipped/waited` — packet loss and whether the jitter
  buffer is skipping gaps (healthy) or stalling.

Command-line flags: `--selftest` (full offline verification), `--memtest`
(decoder/GPU/present memory stress), `--memchurn` (allocation smoke-test; note:
it never reproduced the real 12GB leak — that was the audio dequeue loop).

Env vars: `LIBREPLAY_AUDIO_MS` (mirroring live-edge audio buffer, default 120),
`LIBREPLAY_AUDIO_RESEND` (packets to wait for a lost-packet resend, default 16),
`LIBREPLAY_MEMVALVE_MB` (memory-valve threshold, 0 disables, default 1024),
`LIBREPLAY_VERBOSE=1` (per-frame protocol logging — ~10k lines/session, for
diagnosis only), `LIBREPLAY_DEMO=1` (feeds synthetic frames through the real
connect/present path — UI work and screenshots without a phone).

## Failure modes and what to capture

| Symptom | Most likely cause | What to do / capture |
|---|---|---|
| LibrePlay never appears in the iPhone's list | Public network profile, VPN adapter, firewall, or different subnet | Screenshot the **Diagnostics** panel; note network profile + any VPN warning; confirm both devices' Wi-Fi network names. |
| Appears in list, tap does nothing / spins / errors | Pairing or FairPlay handshake rejected by iOS (see UNKNOWNS #1/#2) | Note the exact iOS behaviour (spinner? error toast?). If you can, run `LibrePlay.exe` from a terminal and copy the console lines around the connection (they log pair-verify / SETUP). |
| Connects, but window stays black (non-DRM content) | Decode/render issue (this path is unverified without a device) | Note the **Live stream** stats: is bitrate > 0? frames decoded rising? decode latency? Send `%APPDATA%\LibrePlay\` if present and a screenshot of the panel. |
| Connects, black only in Netflix/Disney+ | Expected — FairPlay-protected content | Nothing to fix. |
| Video is laggy / high latency | Network or decode path | Report the **decode latency** and **bitrate** shown in the panel, and whether "dropped" is climbing. |
| Disconnects after a while | Session teardown / watchdog | Note how long it lasted and whether it auto-recovered when you re-tapped LibrePlay. |

### The single most useful thing to capture
Run from a terminal so you get the log:
```bash
"…\publish\LibrePlay.exe"
```
and copy everything the console prints from the moment you tap **LibrePlay** on
the phone through to either the picture appearing or the failure. Those lines
(`Client connected`, `PairVerified: …`, `ET:`, SETUP handling, any exception)
tell us exactly which stage broke.
