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

## Audio is stripped, not stubbed

`AudioListener`, the `Decoders/*` (AAC/ALAC/PCM), `Models/Audio/*`,
`CodecLibrariesConfig`, `DumpConfig`, `LibraryLoader` and the `WriteWavHeader`
helper are gone. `AirTunesListener`'s audio SETUP branch (type 96), the audio
FLUSH path, and the audio-listener start are removed. `IRtspReceiver.OnPCMData`
and `IAirPlayReceiver.OnPCMDataReceived` are removed. The receiver negotiates
video (stream type 110) only.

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
