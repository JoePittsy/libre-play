# Backend B — in-app Apple ID signing (feasibility & design)

**Status: NOT implemented.** `AppleIdSigner` is a stub that fails with an actionable
message; the `IWdaSigner` interface and the whole orchestrator/wizard are already shaped so
that a working Backend B drops in without touching anything downstream. This document is the
honest assessment the brief asked for — no part of the Apple protocol below is exercised by
code today, and none of it is hallucinated: every claim is grounded in the named open-source
implementations, which is where a real port must come from.

## What Backend A gives you (recap)

The shipping backend (`ZsignWdaSigner`) re-signs the bundled WebDriverAgent IPA with a
user-supplied `.p12` + `.mobileprovision`. That identity is obtained **out of band** from the
Apple Developer portal:

- **Paid account ($99/yr):** the certificate/profile last a year → sign once, forget for a year.
- **Free account:** Apple issues a **7-day** development certificate and limits you to **3
  sideloaded apps** and a small device count. The `.mobileprovision` must list the target
  phone's UDID.

Backend A already surfaces the 7-day expiry as a countdown + "Re-sign now" in the hub, so a
free-account user *can* run it — they just have to re-export and re-import every week. Backend
B's entire reason to exist is to automate that weekly touch.

## What Backend B would do

Log in with an Apple ID **inside the app** (AltServer / SideStore model) and programmatically:

1. Authenticate to Apple's developer services (GrandSlam) — SRP-based, with 2FA.
2. Produce/attach **anisette** data (a device-fingerprint + one-time-token blob Apple's auth
   requires).
3. Create a development certificate for the account (or reuse an existing one).
4. Register the target device UDID.
5. Create/update an App ID and a provisioning profile that includes that UDID.
6. Hand the resulting cert + profile to the **existing** `ZsignWdaSigner` path (this part is
   already done — Backend B only needs to *produce* the identity, not sign).
7. Schedule an unattended re-sign+reinstall before the 7-day expiry.

## Why it's not "just do it" on Windows

The blocker is **anisette provisioning**, not the SRP/2FA dance.

- **GrandSlam SRP + 2FA** is well-mapped by open source (see below) and portable.
- **Anisette** historically depends on Apple's own libraries. On macOS/iOS they're present; on
  Windows the classic route is the `AOSKit`/`ADI` libraries that ship with **iTunes / Apple
  Application Support**, invoked over a private ABI. The community's portable answer is an
  **anisette server** (e.g. an external "anisette-v3" service, or SideStore's provisioning),
  which the app would have to bundle, embed, or point the user at. Each option is a real
  dependency with its own failure modes and, in some deployments, rate limits or ToS questions.
- **Apple actively changes these endpoints.** AltServer/SideStore track them continuously; a
  from-scratch reimplementation would rot fast. A real Backend B must **wrap or port** a
  maintained implementation, not reinvent it.

## The implementations to build from (do NOT hand-roll the protocol)

> **Correction (verified 2026-08):** an earlier draft of this doc said SideStore's
> `apple-private-apis` contains the developer-services client. **It does not** — that crate
> (`apple-dev-apis`) is an empty `todo!()` stub, and the repo has been dormant ~15 months. The
> crate has real, working `omnisette` (anisette) and `icloud-auth` (GrandSlam SRP + 2FA), but
> **no cert/App-ID/device/profile logic at all.** The free-account developer-services flow lives
> elsewhere; wrapping apple-private-apis alone would leave the hard 80% unbuilt.

- **AltSign** (Objective-C / C++, **MIT**) — the reference implementation of free-account
  developer services. `ALTAppleAPI` has the real `registerDevice…`, `addCertificate…`,
  `fetchCertificates…`, `addAppID…`, `fetchProvisioningProfile…`, `fetchTeams…` calls, plus
  GrandSlam auth. **Library only — no CLI/`main`** (consumed by the GUI AltServer). License-clean
  for LibrePlay, so it's the porting reference if we go fully in-tree.
- **Dadoum/Sideloader** (D, **GPL-3.0**) — the only actively-developed, cross-platform tool with
  a real **CLI** (`cert`, `app-id`, `device`, `sign`, `install`, `team`) that does the whole free
  flow *and* generates anisette **locally** (bundled ADI from Apple's Android APK — no Apple
  Windows software, no external server). Self-contained, but GPL-3.0 (see the license note below)
  and pre-release (no tagged builds — pin a commit).
- **SideStore `apple-private-apis`** (Rust, MPL-2.0) — useful only for `omnisette` (anisette) and
  `icloud-auth` (login + 2FA). Not for signing.

## The license fork (this is the real decision, not anisette)

LibrePlay is deliberately **MIT / GPL-clean** (see the main README). The most painless,
self-contained free-signing tool — **Sideloader** — is **GPL-3.0**. Shelling out to it as a
separate pinned process (the same pattern used for go-ios/zsign) is the standard isolation
argument, but it sits against the project's explicit no-GPL stance and needs a real decision
before bundling. The license-clean alternative is porting **AltSign (MIT)** to C#, which keeps
everything in-tree but makes *us* the ones tracking Apple's endpoint churn — a multi-week effort
and the piece most likely to break when Apple moves.

## Anisette — what actually works on Windows

- **Do NOT** depend on Apple's own Windows ADI libraries. They ship **only** in the legacy
  apple.com iTunes + iCloud-for-Windows installers (32-bit `AOSKit.dll` / `iCloud_main.dll`);
  the Microsoft Store "Apple Devices" / iTunes / iCloud apps **do not include them**. Requiring
  users to install and keep legacy Apple software running is user-hostile and contradicts
  LibrePlay's "no native Apple install" ethos.
- **Local ADI without Apple's Windows software** — the Sideloader/Dadoum-Provision route ships
  ADI libs extracted from Apple's Android Apple Music APK and generates anisette in-process.
  Self-contained. (Redistributing those extracted libs is itself a legal grey area — note it.)
- **Remote anisette v3 server** — offload the ADI math while the per-client identity
  (`adi_pb` blob + 16-byte keychain identifier) stays local (persist it with DPAPI, like
  `P12Protector` does for the p12 password). No Apple credentials ever leave the machine.
  Public v3 servers exist (SideStore curates `anisette-servers/servers.json`, e.g.
  `ani.sidestore.io`); self-hosting `anisette-v3-server` is a Docker one-liner but still needs
  the ADI libs server-side. **Use v3, never v1** — v1 shares one machine identity across clients
  and gets Apple IDs flagged/locked.

## Real risks to state plainly in the UI

- **This can get the Apple ID flagged or locked** if anisette is stale/misconfigured — the risk
  is to the user's actual Apple account. v3 anisette mitigates but doesn't eliminate it.
- **It violates Apple's ToS** (reverse-engineered GrandSlam/anisette endpoints).
- **Free-account limits:** 7-day cert/profile, 10 App IDs per 7 days, 3 devices per platform per
  7 days, ~3 active sideloaded apps. No wildcard App ID (hence `ZsignWdaSigner`'s `-b` rewrite).
- After the **first** 2FA login, weekly re-signs do **not** re-prompt — the persisted anisette
  identity is what Apple recognizes, so it must be stored durably (DPAPI) and kept v3-fresh.

## Recommended shape if/when implemented

```
AppleIdSigner : IWdaSigner
  ├─ AppleAuthClient      → GrandSlam SRP login + 2FA prompt (UI callback for the code)
  ├─ IAnisetteProvider    → { bundled sidecar | external anisette server URL | local ADI }
  ├─ DeveloperPortalClient→ cert / App ID / device / profile CRUD
  └─ produces (p12 bytes, mobileprovision bytes) → feeds the existing ZsignWdaSigner
```

Two viable engineering routes (ranked by rot-resistance):

1. **Shell out to Sideloader (GPL-3.0)** — call its `cert`/`app-id`/`device` subcommands to
   *mint* the `.p12` + `.mobileprovision`, then feed them to the existing `ZsignWdaSigner`
   (which already handles free-account single-App-ID `-b` rewriting and the 7-day countdown).
   Mirrors the go-ios/zsign pin-a-sidecar pattern exactly; the sidecar's maintainers absorb
   Apple's endpoint churn. Self-contained anisette, no server, no Apple Windows software.
   **Blocked on the GPL decision.** Least effort by far.
2. **Port AltSign (MIT) to C#** — GrandSlam/SRP (reuse the repo's BouncyCastle), `ALTAppleAPI`
   dev-services, and an anisette provider (v3 server or bundled ADI). License-clean and fully
   in-tree, but we own the rot; multi-week.

(FFI-wrapping `apple-private-apis` is **not** a complete route — it lacks the dev-services
client, so it would only cover login + anisette and leave the hard part unbuilt.)

Either way, mark it clearly **experimental / untested** in the UI until validated against a real
Apple ID, and keep Backend A as the default. The scheduled auto-refresh hangs off the same timer
infrastructure the control session already uses, calling `SignAndInstallAsync` before the
`SignatureExpiresUtc` countdown reaches zero, reusing the persisted (DPAPI) anisette identity so
it never re-prompts for 2FA.

## Bottom line

Backend B is **feasible** — Sideloader proves the whole flow works self-contained on Windows —
but the decision is now a **license fork**, not a technical unknown: shell out to a GPL-3.0
sidecar (fast, against the project's no-GPL stance) or port AltSign/MIT to C# (clean, multi-week,
higher maintenance). Anisette is solved either way (bundled local ADI, or a v3 server). Backend A
stays the default; the `IWdaSigner`/`AppleIdSigner` scaffolding already lets whichever route we
choose drop in without touching the orchestrator, wizard, or auto-relaunch.
