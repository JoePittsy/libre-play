# iOS remote control — where we are (handoff)

_Last updated: 2026-08-24._

## TL;DR

iOS **remote control** (tap/swipe/type over the AirPlay mirror, via WebDriverAgent) is built
end-to-end and the manual-signing path (Backend A) is complete. The **free Apple ID** path
(Backend B, via the Sideloader sidecar) is wired and gets all the way through Apple **login +
2FA trigger** — but is currently **blocked on one thing: the 2FA code prompt never appears in
the app.** Everything up to and including password entry is on tested ground.

## What works (done)

- **Components 1–4** (see `src/LibrePlay.IosControl/` and `src/LibrePlay.App/IosControl/`):
  - `IosDeviceService` — go-ios wrapper (list/info/install/devmode, userspace tunnel, runwda),
    lifecycle-managed child processes.
  - `WdaClient` + envelope/actions — HTTP client, W3C pointer actions, hardware buttons.
  - `CoordinateMapper` — viewer→stream→WDA-points incl. rotation + letterbox (unit-tested).
  - `IosControlSession` + state machine — discovery, launch, `/status` health loop, crash
    auto-relaunch with backoff (unit-tested).
  - `ViewerInputController` — auto input over the viewer (Alt = move window), wheel=swipe,
    keyboard=text, Home/Lock/App-switcher.
- **Device association**: phone's LAN IP surfaced from the AirPlay mirroring connection
  (`AirPlayReceiver.MirroringClientAddress`) → WDA targets the same device automatically.
- **Backend A signing** (`ZsignWdaSigner`) — `.p12` + `.mobileprovision`, idempotent
  sign+install, DPAPI-protected password, 7-day expiry countdown in the hub.
- **Diagnostics self-test** (`IosControlDiagnostics`) + hub card + setup wizard.
- **Hub install buttons**: "Install codec" (fetches `libfdk-aac-2.dll` from MSYS2 via managed
  zstd+tar — verified end-to-end) and "Download free-Apple-ID signer" (fetches Sideloader +
  native DLL bundle).
- **Pinned binaries** committed in `third_party/ios-control/` (go-ios 1.3.2, zsign 1.1.2, WDA
  16.8.0 IPA). Sideloader is **NOT** committed (GPL) — fetched to `%APPDATA%` at runtime.
- **66 unit tests pass**; AirPlay `--selftest` still passes (feature is purely additive).

## UPDATE 2026-08-24 (late) — ConPTY evaluated, 2FA reworked

Investigated the pseudo-console (ConPTY) route and **did not wire it** — it doesn't cleanly
solve this case. Findings (see `ConPtyProcess.cs`, kept as a tested primitive):
- ConPTY **is** available (Win11) and the class works, but Sideloader's bare `Apple ID: ` prompt
  still didn't emit incrementally under it — ConPTY does its own screen buffering and only
  surfaced the prompt when the process exited.
- ConPTY's terminal-handshake bytes were consumed by Sideloader's first `readln` as the
  username → "Username is invalid". Behaviour was inconsistent between runs.

**New 2FA approach (shipped, needs your real-account test):** stop trying to detect the invisible
2FA prompt at all. Credentials are written up-front (proven), and the **2FA field is revealed as
soon as login starts** (on the flushed "Logging in"/"account informations" marker). You type the
code when it arrives on your phone; Sideloader's blocked `readln` consumes it whenever it's ready.
No timing heuristics. If the account has no 2FA, the field is simply unused. See
`SideloaderClient.RunAsync` (twoFaTask) and `AppleIdLoginWindow` (`TwoFaPanel` / `PromptTwoFactorAsync`).

**What to verify in the morning:** run Sign in & install with a real Apple ID — the 2FA box
should appear right after login begins; enter the phoned code, press Submit. Watch
`%APPDATA%\LibrePlay\sideloader-last.log` (look for `login reached — 2FA code field available`
then `submitting 2FA code`). If the code is accepted, Backend B is basically done; if Sideloader
loops/rejects, capture the transcript.

## The (previous) blocker: 2FA prompt never shows (Backend B)

**Symptom:** In the Apple ID sign-in (Sideloader), login succeeds — Apple sends the 2FA code
to the user's phone — but the app never shows a field to enter it. The user must currently run
Sideloader manually to see `A code has been sent to your devices, please type it here…`.

**Root cause established:** Sideloader prints its prompts (`Apple ID:`, `Password:`, the 2FA
line) with a bare `write()` and **no newline**. On a redirected (non-TTY) stdout these are
**block-buffered and never flush**, so we can't see them to respond. Fixes so far:
- **Login/password:** solved by writing credentials to stdin **up-front** (Sideloader's
  `readln`/`readPasswordLine` consume them when it reaches the login step). Proven to work —
  login now succeeds and triggers 2FA.
- **2FA:** has **no preceding flushed log line** (confirmed in Sideloader source
  `frontends/cli/source/cli_frontend.d`), so it can only be inferred. Current approach:
  after the flushed "Please enter your account informations" / "Logging in" marker arms it,
  if stdout is idle >6s and the process is alive, assume it's blocked on 2FA and reveal an
  **inline** 2FA field (`AppleIdLoginWindow`, `PromptTwoFactorAsync`). This inline field
  **still isn't appearing** for the user.

**Next diagnostic (do this first):** check `%APPDATA%\LibrePlay\sideloader-last.log` (the full
Sideloader transcript, flushed live) for the line:
`[sideloader] login idle 6s after prompt — assuming it wants a 2FA code`
- If present → detection fired but the inline field didn't reveal → UI bug in
  `AppleIdLoginWindow.PromptTwoFactorAsync` / `TwoFaPanel`.
- If absent → the stall isn't being detected: either `armed2fa` never set (the marker line
  went to a stream/format we didn't match) or `idle` keeps resetting (unexpected periodic
  stdout). Add logging of `armed2fa` and `idle.Elapsed` per tick to see which.

**Recommended real fix: pseudo-console (ConPTY).** Run Sideloader attached to a Windows
pseudo-console so it believes it's on a TTY. Then C stdio line-buffers and **flushes stdout on
stdin read**, so every prompt (including 2FA) appears exactly, and the original
`SideloaderPromptDriver` prompt-detection works — no idle heuristics. This is the robust
solution; deferred only because it's a sizable interop change that can't be fully tested
without a live Apple account. The `SideloaderPromptDriver` class + its tests are still in place
for that path.

Key files: `src/LibrePlay.IosControl/AppleId/SideloaderClient.cs` (driver + up-front creds +
idle-2FA), `src/LibrePlay.App/IosControl/AppleIdLoginWindow.xaml{,.cs}` (inline 2FA field),
`docs/ios-control-backend-b.md` (design + license/anisette assessment).

## Other open items

- **Apple device service dependency**: go-ios needs Apple Mobile Device Service (usbmux on
  127.0.0.1:27015) — the Apple Devices app or iTunes. Not a bug (every tool in this space needs
  it). TODO: a one-click **Apple Devices** install button (`winget install 9NP83LWLPZ9K`). The
  setup wizard already detects its absence and explains it.
- **Phase 2** (task #8): polish the Apple ID path into the wizard (device pick, trust-developer
  prompt after install).
- **Phase 3** (task #9): 7-day auto-renew from the stored (DPAPI) Apple session — reuses the
  persisted anisette identity so it shouldn't re-prompt 2FA. Blocked on Backend B working first.
- On-device **trust step**: after a free-account install, the user must trust the developer in
  Settings › General › VPN & Device Management before WDA launches. Not yet surfaced in-UI.

## Verified sources / pins

- go-ios v1.3.2 `go-ios-win.zip`, zsign v1.1.2, WDA v16.8.0 `WebDriverAgentRunner-Runner.zip`
  (dSYM stripped, dir entries added — see `third_party/ios-control/README.md`).
- Sideloader 1.0-pre4 `sideloader-cli-x86_64-windows-msvc.zip`
  (SHA256 c60b7d92…); native libs from imobiledevice-net v1.3.17.
- fdk-aac from MSYS2 `mingw-w64-x86_64-fdk-aac-2.0.3-1` (SHA256 c537fa3e…).
