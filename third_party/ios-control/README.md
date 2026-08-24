# Bundled iOS-control tools (pinned)

These three binaries power the iOS remote-control feature. They are committed so a
clone-and-build just works and nothing is fetched at runtime. All are permissively licensed
(MIT). The app copies them to `ios-control/` next to `LibrePlay.exe` on build.

| File | Upstream | Pinned version | License | SHA256 (of the release asset it came from) |
|------|----------|----------------|---------|--------------------------------------------|
| `ios.exe` | [danielpaulus/go-ios](https://github.com/danielpaulus/go-ios) | **v1.3.2** | MIT | asset `go-ios-win.zip` = `939c6bcaafed183a92afb9f79cc11b1f935fa6389bfc94d3902e3f52c4dff3fe` |
| `zsign.exe` | [zhlynn/zsign](https://github.com/zhlynn/zsign) | **v1.1.2** | MIT | asset `zsign-windows-x64.zip` = `96b5bf7029a52c67cdb78b68b3666d8ff1e31e5c435535964be2a482afc09e5c` |
| `WebDriverAgentRunner.ipa` | [appium/WebDriverAgent](https://github.com/appium/WebDriverAgent) | **v16.8.0** | Apache-2.0 | asset `WebDriverAgentRunner-Runner.zip` = `38ec705d6fa2c7825513adbc9406d4fda5d6a084a8d3980ceff9a265e62f9623` |

## How each was produced

- **`ios.exe`** — extracted verbatim from `go-ios-win.zip`.
- **`zsign.exe`** — extracted verbatim from `zsign-windows-x64.zip`.
- **`WebDriverAgentRunner.ipa`** — the release ships `WebDriverAgentRunner-Runner.zip`
  containing an **unsigned** real-device `WebDriverAgentRunner-Runner.app` (the release build
  strips the XCTest frameworks so it runs on iOS 17+). We wrapped that `.app` into the standard
  IPA layout — `Payload/WebDriverAgentRunner-Runner.app/…` with **forward-slash** zip paths.
  **Two things matter when rebuilding it:**
  1. **Strip the `.dSYM`.** The Appium runner ships `PlugIns/WebDriverAgentRunner.xctest.dSYM`
     (debug symbols). Sideloader (the free-Apple-ID path) treats every nested bundle as
     signable and looks for `Info.plist` at its root, but a `.dSYM` keeps it under `Contents/`,
     so it throws `InvalidBundleException: No Info.plist here … .dSYM/Info.plist`. dSYM is not
     needed to install or run WDA — delete all `*.dSYM` dirs from `Payload/` before zipping.
  2. **Include explicit directory entries** (`Payload/`, `…app/`, …) — a plain macOS/Linux
     `zip -r WebDriverAgentRunner.ipa Payload` does both correctly; Python's `zipfile` omits
     directory entries unless you `writestr` each one.

  zsign is happy either way; these constraints are Sideloader's. Intentionally unsigned — both
  signing paths re-sign per user. Runner bundle id `com.facebook.WebDriverAgentRunner.xctrunner`,
  xctest config `WebDriverAgentRunner.xctest`.

## Updating

Bump the version, download the new asset, verify its SHA256 against the release's published
digest, re-extract / re-wrap, and update this table. Keep go-ios and the WDA IPA roughly in
step with a WDA the installed go-ios can launch.
