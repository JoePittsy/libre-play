# UNKNOWNS — what could not be verified without a real iPhone

Ranked by how likely each is to be the thing that breaks on first contact with
real hardware. (Expanded as later milestones land.)

1. **Apple wire-format fidelity of pairing / SETUP.** The synthetic sender is
   written against *this receiver's* contract, not a captured iOS trace. The
   crypto and state machine are proven internally consistent, but if real iOS
   sends a field, order, or plist shape SteeBono did not anticipate, only a real
   device will reveal it. This is the most likely first-contact failure.

2. **The advertised `pk` does not match the receiver's real Ed25519 key.** The
   mDNS TXT `pk` is a hard-coded constant inherited from SteeBono, while the
   actual pair-setup key is derived from the fixed seed `0x00..0x1F`. Transient
   pairing appears not to check this, but a stricter iOS build might.

3. **FairPlay accept by a live device.** OmgHax key *unwrap* is proven against 20
   reference vectors, but the full `fp-setup` handshake acceptance by a real
   iPhone (reply-message bytes, mode selection) is only exercised structurally.

Further items (decode/render, firewall, network-profile detection) are added as
those milestones are implemented.
