# Fury

An unofficial preservation project for **Auran's Fury**, targeting client build **35256**. We are porting the arena protocol to Rust and testing a way to run the original client on Arch Linux and Omarchy without a Windows VM.

**What works today:** an offline two-peer demonstration, a Rust protocol library, and media-free tests for the Linux launcher. **What we have not verified:** installing the original client and walking around Mortem under Wine. This repository does not contain or download the game.

[Work to date and open questions](docs/progress.md) · [How to contribute](CONTRIBUTING.md)

## Try it without game files

From the repository root on Linux with Python 3.11 or newer:

```sh
python3 -I -S -B tools/offline/demo.py
```

Peer A sees B at `[44, 55, 66]`. B leaves and rejoins, and A sees B at `[42, 0, 9]` without reconnecting. The Python probe checks 11 synthetic frames over pipes. It does not start the Rust library, the C# server, a game client or a network session.

To inspect the corresponding behavior in Rust, start with the [shared arena tests](server-rust/tests/shared_arena.rs) and [implementation](server-rust/src/shared_arena.rs). The Rust tests exercise the library itself, separately from the Python demonstration.

## Where to start

| Area | What to look at |
| --- | --- |
| [Rust port](server-rust/README.md) | `fury-wire` handles packet framing, reliable delivery, package negotiation and per-peer state. It is a library, not a replacement game server executable. The README lists differences from the C# reference. |
| [Linux launcher](linux/README.md) | `./fury.sh doctor` checks host prerequisites. The experimental target is one player moving in `EL1_Mortem` with Wine and the **C#** arena in rootless Podman. No combat, accounts, matchmaking or LAN play is promised. |
| [Reference server](vendor/fury-server-re/README.md) | Selected sources from [James (Jamerlybob)’s project](https://github.com/Jamerlybob/fury-server-re), pinned for comparison and the Linux build. This repository is independent of that project. |
| [Devlog guide](docs/fury-devlog.md) | What James observed on Windows, which posts explain each milestone, and what still needs testing on Linux. |

For the launcher tests, install the [test prerequisites](linux/README.md#developer-checks), then run `python3 -I -S -B linux/test_fury.py -q`. They use temporary fixtures, not a display or a real installer.

## Can you help identify build 35256?

We are looking for a verifiable, authorized source for the complete client. The best catalogue lead is `FuryClientSetup35256.zip`. The updates from **32878** and **34974** are alternatives, each requiring its own matching base. We have not verified either path. A lone `setup.exe` is not enough.

- `./fury.sh identify` prints the [archive reference](docs/fury-35256-identification.md) without searching your machine.
- `./fury.sh checksums` prints a [14-file checklist](linux/README.md#help-identify-a-copy-without-installing-anything) for someone who already has an installation. Matching that list alone does not establish authenticity or playability.
- A filename, byte count, checksum comparison, confirmed patch order or public rights-holder contact would help. If you know the original team, an introduction would also help us ask about preservation permission.

Please open an issue with **metadata only**. Do not upload game files, private contact details, local paths or unedited logs. We also welcome small synthetic test cases where the Rust and C# implementations disagree.

## Credits and license

James’s [Fury devlog](https://jamerlybob.github.io/fury-devlog/posts/) and server code made this work possible. Our code and original documentation are [MIT licensed](LICENSE). See [third-party notices](NOTICES.md) for the server and UELib. These licenses do not grant rights to the game, its assets or trademarks. This project is not affiliated with or endorsed by the rights holders.
