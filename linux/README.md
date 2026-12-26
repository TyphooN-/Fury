# Fury on Arch Linux / Omarchy

**Experimental.** The goal is to install the original client and verify player
movement under Wine. The [devlog](../docs/fury-devlog.md) documents movement
on Windows, not Wine.
The Linux launcher has media-free tests, **not** a verified end-to-end game run.
It does not provide accounts, matchmaking, combat, persistence or LAN play.

## Start here

From the repository root, as your normal desktop user:

```sh
./fury.sh doctor
```

This only reports host tools and the detected desktop. It does not open a game
folder, start a container or prove that the runtime works. From another directory
use the script's path, for example `~/git/Fury/fury.sh doctor`.

You need x86-64 Linux, Python 3.11+ at `/usr/bin/python3`, local **rootless**
Podman with user namespaces and overlay volume support, and a Wayland or X11
desktop with Weston for play. On an up-to-date Arch or Omarchy installation,
the host packages are `python`, `podman` and `weston`:

```sh
sudo pacman -S --needed python podman weston
```

Only package management needs administrator privileges. Never run `fury.sh`
with sudo. No Windows VM, host Wine prefix or host .NET SDK is required.
Other distributions need equivalent tools and have not been tested.

## What to supply

Use trusted media you are entitled to use. **The launcher does not supply or
download the game.** Pick one source:

- A complete **35256** installation. Select the directory containing `Binaries/`
  and `GOGame/`, not an executable, Wine prefix or a parent with unrelated files.
  The launcher copies the entire tree. Use the original path casing, regular
  files and directories only, with no links or case collisions.
- The known 35256 Inno installer: `setup.exe`, `setup-1a.bin` and `setup-1b.bin`
  together in one directory. Select `setup.exe` or that directory.
- An ISO with those same three files at its root. No mounting is required.
- **Experimental ZIP import:** the [catalogued full client](../docs/fury-35256-identification.md)
  `FuryClientSetup35256.zip` if it contains exactly those three files at its
  root, stored or deflated. Only the catalogue metadata has been verified;
  the real ZIP layout is unknown. No other ZIP is supported.

An older retail DVD, a patch archive or `setup.exe` alone is not sufficient.
No verified earlier-disc-to-35256 update chain is included. Without a matching
source, use `identify`, `doctor` or `checksums` instead. Never change the
version marker or mix releases.
Allow space for the runtime image and a separate full client copy. ISO and ZIP import
also stage the installer volumes temporarily on the same filesystem.

## Identify a file before installing

No installation yet? Run `./fury.sh identify` for the archived filenames and
byte counts. With no argument it does not open game files or search your disk.
To compare one trusted, local **copy** with a catalogue entry, use an absolute
path (including quotes when needed). The file may have been renamed:

```sh
./fury.sh identify "/absolute/path/to/a/candidate.zip"
```

This reads one regular file only. It uses exact size to select a reference,
then compares both listed digests for the ZIP or patches, or SHA-256 for the
installer stub. It prints a catalogue name on success, not your file path.
It does not unpack, run, fetch, upload or install anything. No Podman, Wine,
Weston or existing installation is required.

- **0:** guide printed without a file, or a file matched its reference. A match
  is not proof of authenticity, patch applicability or a working installation.
- **1:** size not listed, or at least one digest differed. Raw `.bin` parts,
  ISOs and installed files are not covered by this one-file check.
- **2:** check refused, e.g. missing, linked, unreadable or changing file.

For patch names, alternate spellings and source links see the
[archive identification guide](../docs/fury-35256-identification.md).

## Help identify a copy without installing anything

From this checkout, `./fury.sh checksums` prints a plain GNU `md5sum` list. It
reads only the bundled reference, not a game directory. No Wine, Podman,
Weston or network is needed. To produce a list for someone who already has a
copy, redirect the output to a **new** file outside the game directory:

```sh
(set -C; ./fury.sh checksums > "$HOME/Fury-35256.md5")
```

The holder need not run our launcher. After reviewing the list for the 14
expected relative paths, they can use GNU coreutils in a trusted local copy of
the installed game, not on a disc, a patch or the installer volumes:

```sh
(cd -- "/path/to/Fury" && md5sum --check --strict --status "$HOME/Fury-35256.md5") && echo 'Selected files match'
```

Only the printed success line means all 14 matched. A missing file, different
capitalization, unreadable file or different contents prevents a match. The
holder can report just the result. MD5 here is historical installer metadata,
not proof of authenticity, completeness, or playability. This does not replace
`check` or test the map table.

## Import and launch

For a machine cleared to run the experimental runtime, `./fury.sh` in a terminal
prompts for the source on first use. Paste a plain path without shell quotes.
The first run installs only; subsequent invocations start the arena. To control
each step explicitly, use the commands below. Replace the path with your own.

```sh
./fury.sh install "/path/to/setup.exe"
./fury.sh check
./fury.sh play
```

- **Install:** builds a local image if needed. Building uses the internet to
  fetch an Arch base, packages, NuGet dependencies and the same pinned UELib
  revision as [upstream CI](../vendor/fury-server-re/README.md). The Arch packages and base image are rolling, not pinned.
  Only the selected project sources, patch and runtime files go into the build
  context. The client is mounted separately **after** the build. Installer
  import stages ISO or ZIP members in the offline container. ZIP size is
  checked before building; both historical package digests and the three
  root names are checked in the container before staging. `innoextract`
  tests checksums before extraction. Neither Windows setup nor the bundled
  redistributable installers run.
- **Check:** compares the build marker, `Fury.exe`, the `EL1_Mortem.fmap` map
  and eleven script packages to [installer metadata](v35256.tsv) by size and
  historical MD5. The map table `GOGame/Content/Export/Client/CMN_GameMaps.bin`
  must also be present and nonempty (see devlog post 8). These checks don't
  prove authenticity or completeness. The installer path also checks the setup
  executable's SHA-256.

  `./fury.sh check` does **not** run the [C# package-index self-test](../vendor/fury-server-re/server/src/Fury.ArenaServer/SelfTests.cs).
  That separate test can print `PACKAGEMAP SELFTEST PASS` for the codec even
  when it reports `skipping the shipped-package index pin`. If you see that
  skip, the package indices are still unverified.
- **Play:** repeats the client checks. The [C# arena server](../vendor/fury-server-re/server/src/Fury.ArenaServer/)
  must report the local listener, eleven packages, all four player-related
  actors and script readiness before Wine starts the client. The goal is a
  visible, animated character. Pull the camera back and try WASD. A ready
  message or a loading screen alone does not establish movement.

The client lives in `${XDG_DATA_HOME:-$HOME/.local/share}/fury-arena/client`.
Installation uses a private staging directory and refuses to overwrite an
existing client. Keep the source outside the launcher's data tree. Neither
`check` nor `play` pulls an image. If the image was removed or the runtime
sources changed, use `./fury.sh build` to rebuild online without reinstalling.

## Isolation and limits

The runtime requests no external networking, no published ports and a read-only
container root. Wine and the server share only local loopback for the game
connection. A nested Weston window supplies a private display socket to
Xwayland. Rendering is software-only, with no host GPU device or sound socket
passed through. Expect reduced performance. The Wine prefix is temporary;
changes to the game overlay are discarded when the container is removed.
No updater, realm service, account or password is needed for this experiment.

If rootless Podman, the overlay or Weston fails, stop and check the reported
prerequisite. Do not substitute a privileged container or the desktop's own
socket. A container is not a VM; only use sources you trust. Wine compatibility,
extraction of real volumes, the nested display and gameplay still need live
verification. No fallback to a synthetic demo is used.

## Developer checks

```sh
/usr/bin/python3 -I -S -B linux/test_fury.py -v
```

Uses temporary fixtures and stand-in processes, not the game, display or
network. Tests use `md5sum` (Arch: `coreutils`) and `bsdtar` (Arch: `libarchive`).
The ZIP tests use small synthetic archives, not the catalogued ZIP.
`innoextract` calls are mocked.
