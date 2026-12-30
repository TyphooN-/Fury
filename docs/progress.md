# Auran's Fury: work to date

**Updated 30 December 2026 · [13 December source snapshot](https://github.com/TyphooN-/Fury/tree/9e74bfa449e4ffb2b4f2dbccd56ea24eb09b6575) · [How to contribute](../CONTRIBUTING.md)**

Our first Linux milestone is to **install the original client and verify player
movement under Wine**. James (Jamerlybob) reported player movement on Windows.
Our Linux tests use simulated peers, not the original client.

## What would unblock us

The missing link is a verified **build 35256** client. A few questions for
James, former players and anyone who preserved an installer:

1. Which installer or update produced the working Windows client? A filename,
   exact byte count, checksum or confirmed starting build would narrow the search.
2. Is there a public channel for asking the original developer or rights holder
   about preservation and access? An introduction with their consent is welcome.
   Please don't post anyone's private details.
3. For anyone with a known working installation, does the
   [14-file checklist](../linux/README.md#help-identify-a-copy-without-installing-anything)
   match? If not, which entry differs? A match count or a discrepancy is useful
   even without a way to share the installation.

[Open an issue](https://github.com/TyphooN-/Fury/issues/new) with **metadata only**.
Please keep the game files where they are.

## Preservation and build identification

On 30 December we found [Auran's patch notes for 1 May 2008](https://web.archive.org/web/20080518105646id_/http://www.unleashthefury.com/index.php/fury/news/patch_notes_1_may_2008/).
They confirm both starting builds and name both patches. Wayback's index
returned no captures for the two exact patch URLs in those notes. We also
checked public mirror catalogues, player reports and Australian cover disc
listings. None led to a verified copy of 35256. We couldn't inspect the
restricted FilePlanet and GameFront collections at the Internet Archive.

We checked the integrity of a 2007 disc image and recovered a damaged installer
labelled **32878** using its archive recovery record on a separate copy. Its
inner installer passed a payload test. That result establishes neither the
publisher's original bytes nor a route from the disc to 35256. The disc's
exact build remains unconfirmed.

| Lead | What we established | What's missing |
| --- | --- | --- |
| Full client | Historical listings identify `FuryClientSetup35256.zip` by size and digests. The installer stub describes two data volumes, `setup-1a.bin` and `setup-1b.bin`. | A verified complete set. The stub by itself has no playable client. We haven't confirmed the ZIP layout. |
| Earlier updates | We located updates from 34864 to 34918 and from 34918 to 34974. | A matching starting installation and the update into 35256. Finding the update files doesn't mean we applied them. |
| Updates **to** 35256 | Auran listed `offline_32878_to_35256.exe` and `offline_34974_to_35256.exe` as separate ways to reach 35256. | Either patch and a verified copy of its starting build. We haven't tested either route. |
| Later updates | We located an update from 35256 to 35416 and a historical reference to 35616. | The former already requires 35256. Neither supplies the missing base. |

The [archive guide](fury-35256-identification.md) lists whole-file checksums
and explains why a mirror's `2.41 GB` label can refer to two different builds.
The [installed-file list](../linux/v35256.tsv) instead describes the
build marker, executable, map and eleven script packages from installer metadata.
Neither list is a publisher signature. A matching map size alone is ambiguous:
`EL1_Mortem` and `EL2_Mortem` have the same declared size.

**Why not use the earlier files?** The disc set lacked one of the eleven scripts;
all ten available scripts differed from the target MD5s. In the 32878 set, nine
of eleven already differed in size. Even where names and order agreed, the
actor definitions and object positions needed at startup did not. Renaming a
file or editing a version marker wouldn't resolve those differences.

## From the original client to a reference server

Early static research followed the client's developer and listen-server
messages, pre-login checks and player setup. The messages did not establish a
working LAN mode. Some paths depended on server or database state we couldn't
verify. We found no working standalone server in the recovered material.

Our [guide to James's 21 devlog posts](fury-devlog.md) follows his work from
identifying the client through loading a map, displaying a character and moving.
We pinned [selected C# sources and the UELib patch](../vendor/fury-server-re/README.md)
so the launcher and Rust comparisons use the same reference. His Windows result
is the benchmark, not a Linux test result.

### Earlier lab results

These are summaries of prior experiments. The original media, local test
harnesses and raw records are not part of a clone.

- **Package reading.** We checked how the UELib patch selects this build, reads
  the extra export data and defers loading. We modelled the table reader and
  replayed separate metadata summaries from both earlier script sets. A managed
  reader consumed both summaries. We compared the default `USES` announcements
  offline and compiled the actor and negotiation adapters. Both sets failed the
  combined startup checks. This did not run the full loader on 35256.
- **Build and test isolation.** We isolated three `Fury.Net` checks for framing,
  reliable delivery and value serialization. All passed, and a deliberately
  failed control made the harness return failure. We also tested a local feed
  of ten dependency archives and isolated a restore failure in a smaller SDK
  test before the later successful restore and builds.
- **7 December:** UELib and the upstream server built. The arena and realm stub
  self-tests passed, but the [arena self-test](../vendor/fury-server-re/server/src/Fury.ArenaServer/SelfTests.cs)
  **skipped the shipped-package index check** because the scripts were absent.
  That check is still open. The realm stub is not part of our Linux launch path.

## Rust port and two-peer experiments

[`fury-wire`](../server-rust/README.md) is a library. It takes data and time
from its caller. It doesn't open sockets, load game packages or start a server.
The linked suites below contain **78 tests** in the source snapshot.

| Tests | What they check |
| --- | --- |
| [Wire](../server-rust/tests/wire.rs), [connection](../server-rust/tests/connection.rs), [host](../server-rust/tests/host.rs) · 22 | Packet framing, reliable delivery, retries, join order and retiring one peer without disconnecting another. |
| [Package map](../server-rust/tests/package_map.rs), [class cache](../server-rust/tests/class_net_cache.rs), [values](../server-rust/tests/rep_value.rs) · 20 | Object references, inherited field numbering and property encoding. |
| [Actor replication](../server-rust/tests/actor_replicator.rs), [arena session](../server-rust/tests/arena_session.rs) · 17 | Per-recipient updates and holding references until the receiving peer acknowledges the target. |
| [Movement](../server-rust/tests/movement_rpc.rs), [negotiation](../server-rust/tests/package_negotiation.rs) · 11 | Acknowledging movement timestamps and exchanging package information from supplied metadata. Neither simulates walking nor verifies installed packages. |
| [Server time](../server-rust/tests/server_time.rs), [shared arena](../server-rust/tests/shared_arena.rs) · 8 | Independent clocks and views, pending position updates, departure, timeout and rejoin. |

On **8–9 December**, the offline suite grew from the wire and connection tests
to 70 passing cases through package negotiation, 73 with server time and 78
with shared views. Tests caught failures in clock scheduling and peer views
before those suites passed. The 78 passing case names match this snapshot;
the results are historical, not a CI run on this commit.

A separate lab build added a trace test and a two-way pipe test (80 passing
cases in total). We also replayed the trace and observed one isolated synthetic
UDP loopback test pass. Those extra tests are **not** in the public Rust suite.
Loopback says nothing about two original clients on a LAN.

The [Python demo](../tools/offline/demo.py) makes one scenario easy to see:
A stays connected while B leaves and returns. A sees B's position change from
`[44, 55, 66]` to `[42, 0, 9]`. It checks 11 synthetic frames over pipes; it
doesn't call Rust or C#. The Rust tests separately check how each observer gets
a fresh view of the returning peer. Positions are supplied by the test.

## Linux launcher and next milestones

The [Arch Linux and Omarchy launcher](../linux/README.md) targets Wine and the
**C# arena**, not the Rust library. It stages a user-supplied installation or
installer, checks the build and waits for the arena to report readiness. Its
runtime design uses rootless Podman, local loopback and a nested Weston display.
The [33 launcher tests](../linux/test_fury.py) cover identification, import and
failure handling with fixtures and stand-ins. They don't prove that extraction,
display or gameplay works with the real client.

| Next milestone | Evidence we'd need |
| --- | --- |
| Verify 35256 | Establish a complete authorized source, compare the installation and see the shipped-package index check run and pass without a skip. |
| Validate the package model | Independently confirm the unresolved table entry interpretation. Compare the real package indices and startup sequence with the reference before claiming Rust compatibility. |
| Reproduce one player on Linux | Verify isolation first. Record server readiness, map, HUD, visible character, walking and animation separately. A loading screen is not a pass. |
| Evaluate multiplayer | Only after isolated runtime checks, demonstrate two original clients seeing each other, then one leaving and returning without disrupting the other. No LAN play is verified. |

If you don't have media, [start with a small synthetic test or a documentation correction](../CONTRIBUTING.md).
