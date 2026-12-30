# Fury

An unofficial preservation project for **Auran's Fury**, targeting client build **35256**. We are porting the arena protocol to Rust and testing a way to run the original client on Arch Linux and Omarchy without a Windows VM.

**What works today:** an offline two-peer demonstration, a Rust protocol library, and media-free tests for the Linux launcher.

**Still untested:** installing the original client and verifying player movement under Wine. This repository does not contain or download the game.

[Work to date and open questions](docs/progress.md) · [How to contribute](CONTRIBUTING.md)

## Can you help identify build 35256?

If you played Fury in 2008, check old downloads, backups and burned DVDs for `35256`. Even a filename and exact byte count would help us find a complete, authorized copy.

| What you have | What to look for |
| --- | --- |
| Full client | `FuryClientSetup35256.zip` or FilePlanet's `FuryClient_v35256.zip`. We haven't established that the two archives are identical. |
| Offline update | `offline_32878_to_35256.exe` **or** `offline_34974_to_35256.exe`. Each needs its own starting build. Don't apply them in sequence. |
| Unpacked installer | `setup.exe` together with `setup-1a.bin` and `setup-1b.bin` from the same installer. We have only the small `setup.exe` for this build. |
| Installed game | Open `Binaries/buildversion.txt` in a text editor. If it says `35256`, compare the [14-file checklist](linux/README.md#help-identify-a-copy-without-installing-anything). |

**[Report a lead](CONTRIBUTING.md#have-a-lead-on-build-35256) with metadata only.** Please don't run old installers or upload game files, private contact details, local paths or logs. A public contact for preservation requests or an introduction with permission would also help.

The [identification guide](docs/fury-35256-identification.md) lists exact sizes, checksums and historical sources. On Linux, `./fury.sh identify` prints the search list and `./fury.sh checksums` prints expected values. Neither command searches your machine.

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
| [Linux launcher](linux/README.md) | `./fury.sh doctor` checks host prerequisites. The launcher pairs the original client under Wine with the **C#** arena in rootless Podman. It does not provide combat, accounts, matchmaking or LAN play. |
| [Reference server](vendor/fury-server-re/README.md) | Selected sources from [James (Jamerlybob)’s project](https://github.com/Jamerlybob/fury-server-re), pinned for comparison and the Linux build. This repository is independent of that project. |
| [Devlog guide](docs/fury-devlog.md) | What James observed on Windows, which posts explain each milestone, and what still needs testing on Linux. |

For the launcher tests, install the [test prerequisites](linux/README.md#developer-checks), then run `python3 -I -S -B linux/test_fury.py -q`. They use temporary fixtures, not a display or a real installer.

We also welcome small [synthetic test cases](CONTRIBUTING.md#good-first-contributions) where the Rust and C# implementations disagree.

## Credits and license

James’s [Fury devlog](https://jamerlybob.github.io/fury-devlog/posts/) and server code made this work possible. Our code and original documentation are [MIT licensed](LICENSE). See [third-party notices](NOTICES.md) for the server and UELib. These licenses do not grant rights to the game, its assets or trademarks. This project is not affiliated with or endorsed by the rights holders.
