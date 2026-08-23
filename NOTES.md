# NOTES — protocol findings, how the pieces fit, dead ends

## How AirPlay screen mirroring works here (as implemented)

1. **Discovery (mDNS).** The receiver advertises two Bonjour services:
   `_raop._tcp` on `AirTunesPort` (RTSP/pairing control) and `_airplay._tcp` on
   `AirPlayPort` (AirPlay HTTP + the mirroring data channel). The `_airplay._tcp`
   TXT record (`deviceid`, `features=0x5A7FFFF7,0x1E`, `flags`, `model=AppleTV5,3`,
   `pk`, `srcvers=220.68`, `vv`) is what makes the device appear in the iPhone's
   Screen Mirroring list.

2. **Pairing (transient).**
   - `POST /pair-setup` → receiver returns its 32-byte Ed25519 public key.
   - `POST /pair-verify` #1 (flag byte `0x01`): sender sends its X25519 public
     key + Ed25519 public key. Receiver does X25519 ECDH, derives an AES-CTR key
     (SHA-512 of `"Pair-Verify-AES-Key" || sharedSecret`), signs
     `ourEcdh || theirEcdh` with Ed25519, encrypts the signature, and returns
     `ourEcdh(32) || encryptedSig(64)`.
   - `POST /pair-verify` #2 (flag byte `0x00`): sender sends its own signature,
     encrypted with the **same AES-CTR keystream advanced by 64 bytes** (the
     receiver decrypts by processing 64 zero bytes first, then the signature).
     Receiver verifies it over `theirEcdh || ourEcdh`.

3. **FairPlay (`fp-setup`).** Two messages. Msg1 (16 bytes) → a 142-byte reply
   selected by `body[14]` (mode). Msg2 (164 bytes, the `FPLY` block) is stored;
   reply is a 32-byte header + 20 bytes echoed from the request. The real key
   unwrap happens later via **OmgHax**.

4. **RTSP `SETUP`.** Two requests (binary plists):
   - #1 carries `ekey` (72-byte encrypted AES key), `eiv`, and
     `isScreenMirroringSession=true`.
   - #2 carries a `streams` array with `type=110` (mirroring) and a 64-bit
     `streamConnectionID`. This starts the `MirroringListener` on `AirPlayPort`.

5. **Mirroring data channel.** Raw framed stream on `AirPlayPort`: a 128-byte
   header + payload. `payloadType==1` is the avcC (SPS/PPS) config, sent in the
   clear. `payloadType==0` is an AES-CTR-encrypted H.264 access unit in **AVCC**
   framing (4-byte big-endian NAL length prefixes). The receiver:
   - unwraps the AES key with `OmgHax.DecryptAesKey(keyMsg, ekey)` (FairPlay),
   - derives the stream key: `eaes = SHA512(decryptedAesKey || ecdhShared)`, then
     `key = SHA512("AirPlayStreamKey"+connId || eaes[0:16])[0:16]` and the IV
     likewise with `"AirPlayStreamIV"`,
   - AES-CTR-decrypts each frame, rewrites AVCC length prefixes to Annex-B start
     codes (`00 00 00 01`), and for IDR frames (`nal_type==5`) prepends SPS/PPS.
   - Result is raised as `OnH264DataReceived` for the renderer.

Note the stream key derivation ignores `eiv`/`AesIv`; the IV comes from the
`"AirPlayStreamIV"` hash. That surprised me and is worth remembering.

## How the pieces fit (projects)

- `LibrePlay.Protocol` (`net10.0`) — everything non-UI: listeners, pairing,
  FairPlay, plist, mDNS, and the self-test harness (synthetic sender + runner).
  Raises `OnH264DataReceived`. No Windows dependency, so tests run anywhere.
- `LibrePlay.App` (`net10.0-windows`, WPF) — subscribes to the receiver, decodes
  and renders H.264, hosts the diagnostics panel and firewall setup. `--selftest`
  short-circuits WPF and runs `SelfTestRunner`.
- `LibrePlay.Tests` (`net10.0`, xunit) — KATs + the full-chain regression.

## Dead ends / things that bit me

- **Abandoned crypto packages.** The original four crypto NuGets don't belong on
  .NET 10. Ported to BouncyCastle (see DECISIONS.md). Not a native dep — good.
- **`BinaryFormatter`** is a build error on modern .NET; the dead fallback branch
  was removed.
- **Makaretu version muddle.** `Makaretu.Dns.Multicast` 0.27.0 pins core
  `Makaretu.Dns` 2.0.1; the `ServiceProfile(string,string,ushort)` ctor exists in
  the netstandard2.0 build I compile against but not the net472 build, so API
  reflection can mislead. The high-level `ServiceDiscovery` query API is used for
  the self-check.
- **Binary plist integer typing.** The reader boxes integers as `short` (<4B),
  `int` (<8B) or `long` (8B), and the receiver hard-casts `streamConnectionID` to
  `Int64`. The synthetic sender therefore uses a value > `int.MaxValue` so it
  serialises to 8 bytes and round-trips as `long`.
- **No ffmpeg / no iPhone.** See UNKNOWNS.md for how "known H.264 stream" and
  decode latency are handled without them.
