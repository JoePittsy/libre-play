# LibrePlay

A Windows 11 desktop app that receives **AirPlay screen mirroring** from an
iPhone over Wi-Fi. It advertises itself over mDNS/Bonjour, appears in the
iPhone's *Screen Mirroring* list, and displays the phone's screen in a window.
Video only — audio is out of scope by design.

- **WPF on .NET 10** (`net10.0-windows10.0.26100.0`), single-file self-contained
  `win-x64` exe.
- Protocol layer lifted from the MIT-licensed
  [SteeBono/airplayreceiver](https://github.com/SteeBono/airplayreceiver);
  audio/codec code removed, crypto ported to BouncyCastle. MIT-clean (no GPL).
- Managed mDNS via Makaretu.Dns — no Apple Bonjour, no native dependency.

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
dotnet test                     # xunit: FairPlay KATs, RFC crypto, full chain, mDNS
```

## What's verified vs. not

- **Verified** (headless, no hardware): FairPlay AES-key decryption against 20
  reference known-answer vectors; Ed25519 (RFC 8032) and X25519 (RFC 7748)
  vectors; a live pair-setup → pair-verify → fp-setup → RTSP SETUP →
  AES-CTR-encrypted-H.264 → decrypt/reframe round trip driven by a synthetic
  sender; mDNS advertise + self-check; D3D11 + MediaStreamSource pipeline init.
- **Not verified** (no iPhone/encoder): Apple wire-format fidelity, pixel decode
  and on-screen render, decode latency. See **[UNKNOWNS.md](UNKNOWNS.md)**.

## Layout

```
src/LibrePlay.Protocol   net10.0 library: listeners, pairing, FairPlay, plist,
                         mDNS, and the self-test harness (synthetic sender).
src/LibrePlay.App        WPF app: shell, video decode/render, diagnostics,
                         firewall, --selftest.
tests/LibrePlay.Tests    xunit: KATs + full-chain regression.
```

See **[DECISIONS.md](DECISIONS.md)** for every judgement call and
**[NOTES.md](NOTES.md)** for how AirPlay mirroring works here.

## License

MIT — see [LICENSE](LICENSE).
