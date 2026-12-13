# Fury server port to Rust

The goal is a standalone Rust server compatible with the **build 35256** client, not a rewrite of the client or its reverse-engineering tools. Keep the C# server intact as the behavioral reference at `ecfe82a601aaca7c8fd5bd0268f12d02c2da653e`. A Rust build is not a parity or launch milestone.

## The `fury-wire` crate

The crate has no application binary, dependencies, build script, sockets, filesystem access, media or .NET runtime. It forbids `unsafe` and returns typed `WireError` results. Callers supply the clock and own any socket.

| Module | C# reference | What it does |
| --- | --- | --- |
| crate root | `Fury.Net` packet and bunch codecs | Decodes bounded packets into ordered ACK and bunch records. Encodes validated outgoing bunches (`OutBunch`), the ASCII control form, ACKs and recordless keepalives. Actor payloads stay opaque bits. |
| `connection` | `NetConnection`, `NetChannel` | Reliable delivery for one peer: unbounded packet IDs masked to 14 bits, per-channel sequences, `MakeRelative`, gap-derived NAK resends under new packet IDs, contiguous release, open-ACK tracking and capped timed resends. |
| `host` | `Program.cs` receive loop | One `Connection` and control handshake per endpoint. `JOIN` marks entry and starts a per-peer arena bootstrap if configured. ACKs, keepalives, retries and `ClientSetServerTime` stay local to the peer. Closing channel 0 or timing out retires only that generation. |
| `package_map` | `PackageMap` | Object references: one form bit, then `Int(1023)` for an actor channel (0 is NULL) or `Int(2^31)` for a flat net index. Resolving them to objects needs the package index space, which is not ported yet. |
| `class_net_cache` | `ClassNetCache` | A class's replication handle range on top of its parent's, root first, with `GetFromIndex` lookup. Callers supply the fields until script-package loading is ported. |
| `rep_value` | `ValueSerializer`, `RepValue` | Property values without handles: bool, byte, enum-backed byte (`appCeilLogTwo(n - 1)` bits), int, float, double, `FString`, object references, compressed vectors and rotators, flat structs, static-array parameters and the dynamic-array stub. |
| `actor_replicator`, `replication_conditions` | `ActorReplicator`, `ReplicationConditions`, `RepContext` | Build actor-channel opens, property-only updates and outbound function calls from supplied class metadata and per-recipient values. Use the reference's predicates and split only between whole properties. |
| `arena_session` | `ArenaSession`, `SessionActor` | Assign actor channels in caller-supplied order. Defer dynamic references until the target channel's open ACK on this connection. Schedule startup RPCs after their dependencies; gate repeating RPCs on the actor's own open ACK. Share immutable templates, not session state. |
| `movement_rpc` | `MovementRpcDecoder` | Decode confirmed `ServerMove` and `DualServerMove` calls on the peer's PlayerController channel. The host echoes the last finite timestamp as `ClientAckGoodMove` once that channel is open-ACKed. It does not simulate movement. |
| `package_negotiation` | `PackageNegotiation` | Format ordered `USES` from supplied headers and parse each peer's `HAVE`. The operative version ID is the FGuid followed by its post-GUID dword. No package loading or confirmation of installed bytes. |
| `shared_arena` | No multi-peer C# equivalent | With explicit pawn metadata, expose each other joined generation on a recipient-local actor channel. Send the host's latest `Actor.Location` only to an observer whose view is open-ACKed, with one reliable update in flight. Close retired views without recycling channels. |

The crate root also exports `BitReader` and `BitWriter`: LSB-first bit I/O with UE3's ranged `Int(max)`, shared by the packet codec and the replication modules.

Sources are [`Fury.Net`](../vendor/fury-server-re/server/src/Fury.Net/), [`Fury.Packages`](../vendor/fury-server-re/server/src/Fury.Packages/), [`Program.cs`](../vendor/fury-server-re/server/src/Fury.ArenaServer/Program.cs) and [wire-format §§1–6](https://github.com/Jamerlybob/fury-server-re/blob/ecfe82a601aaca7c8fd5bd0268f12d02c2da653e/research/phase3/re/wire-format.md). The HELLO fixture and the reliable-delivery cases come from the stock [`SelfTests.cs`](../vendor/fury-server-re/server/src/Fury.ArenaServer/SelfTests.cs); the keepalive is the literal reported in the wire-format notes. Other vectors are synthetic and labeled as such.

Deliberate differences from the reference, not claims about its behavior on bad input:

- Incomplete framing is rejected instead of returning usable partial records. Each string is bounded by its bunch before allocation.
- Outgoing control text must be ASCII without NUL; bunches are validated when built rather than when written.
- The reference serves one connection and never retires it. This host admits `max_peers` endpoints, admits a new endpoint only on a well-formed packet that opens channel 0, and retires a peer when it closes channel 0 (assumed from UE3's `UChannel::CleanUp`, which closes the connection with its control channel; the 35256 client's close is unobserved) or stays silent for `peer_timeout_ms` (default 45 s, the client's `ConnectionTimeout`; the retail server value is unobserved).
- An endpoint that restarts without closing stays bound to its old generation until that generation times out. A local generation cannot identify delayed datagrams reused on the same UDP tuple.
- `Host::new` still accepts control-only joins. `Host::with_arena` bootstraps supplied actor definitions separately per generation. `ArenaPlan::with_shared_pawn` opts into shared pawn positions supplied by the caller through `Host::set_pawn_position`. This synthetic seam does not apply client movement, resolve real package metadata, or implement appearance or possession.
- Server time starts at the first caller receive or tick, not at the host constructor. A peer with `ClientSetServerTime` in its PlayerController cache first tries 1 s after `JOIN` and at 1 s intervals until its PC open is ACKed; once sent it repeats after 15 s. No schedule is inferred if the function metadata is absent.
- Replication handles are unsigned, and each class's handles must continue its parent's range. The C# reference documents that rule but does not enforce it.
- An actor bunch cannot use control channel 0. Static-array property indexes must fit the declared dimension and the wire's one-byte index; the C# property writer checks the dimension but does not separately check the byte width.
- Arena plans reject duplicate actor names, duplicate scheduled calls per actor, and conflicting cross-reference definitions. Each pump stages all bunches before allocating packet IDs, so an encoding error cannot consume earlier outputs from that pump.
- Movement reads stop at the declared bit boundary, not the last storage byte. Only function entries are eligible, and non-finite timestamps do not get a logical movement ACK.
- The typed package formatter omits the reference's refuted diagnostic formats; it does not emit `BASEPKG` or a prefixed or bare version ID. `HAVE` requires one hex identity (32 or 40 digits) and one numeric generation. It remains observational: it does not delay `WELCOME` or establish package identity parity.

## Build and test

From the repository root, check formatting and compile without running tests:

```sh
cargo fmt --manifest-path server-rust/Cargo.toml --all -- --check
cargo build --manifest-path server-rust/Cargo.toml --offline --locked --lib
cargo clippy --manifest-path server-rust/Cargo.toml --offline --locked --all-targets -- -D warnings
cargo test --manifest-path server-rust/Cargo.toml --offline --locked --no-run
```

To run the suite, use `cargo test --manifest-path server-rust/Cargo.toml --offline --locked` in a private, network-isolated runner. Compare the [test inventory and earlier results](../docs/progress.md#rust-port-and-two-peer-experiments) with the actual output for your revision. Passing the fixtures does not establish compatibility with the original client.

## Coverage and remaining work

| Area | What the tests cover | What remains open |
| --- | --- | --- |
| Reliable connection | [Wire](tests/wire.rs) and [connection](tests/connection.rs) cases cover the captured HELLO, packet wrap, gap recovery, ordered release and timed resends. | Compare more reference cases before generalizing beyond those fixtures. |
| Two-peer lifecycle | [Host](tests/host.rs) and [shared arena](tests/shared_arena.rs) cases exercise departure and rejoin while another peer stays connected. | The C# reference is single-peer. The simulated cases do not establish what two original clients see. |
| Package loading and replication | The [arena](tests/arena_session.rs) and [negotiation](tests/package_negotiation.rs) tests use supplied metadata. | Verify the actual 35256 package indices and per-peer replication sequence. Metadata alone cannot validate a package loader. |
| Transport | The caller supplies input and drains output. The crate has no socket or realm service. | A private UDP host and any separate realm reply need their own tests. The Linux launcher targets the C# arena directly. |

Rust Anything is useful as a recording/diff workflow for suitable **C# static units**, but its local C# adapter does not bridge the stateful instance codecs or `ReadOnlySpan<byte>` in `IncomingPacket.Parse`. Its whole-app server recorder uses HTTP, not the arena's UDP protocol. Start with the captures and a manual port; consider its C# recording lane later for a compatible static adapter or the HTTP realm reply. Do not install wrappers, insert a C# fallback, or run the old host to populate fixtures without separate approval.

The Rust code is a derivative of James (Jamerlybob)'s MIT-licensed reference. The [upstream MIT license and notice](../vendor/fury-server-re/LICENSE) apply to the reference code and notes, not Fury assets.
