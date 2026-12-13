# Identifying build 35256 of Auran's Fury

The best lead is the **full client**, `FuryClientSetup35256.zip`. It does not
require a specific older disc. James [reports the client build][build] as April
2008. The May dates below are catalogue dates. These are archived descriptions,
not verified downloads, permission to redistribute, or findings about the
contents of anyone's copy.

## What to look for in a catalogue or backup

| Name | Bytes | Listed MD5 | Listed SHA-1 | Record |
| --- | ---: | --- | --- | --- |
| `FuryClientSetup35256.zip` | 2,583,059,827 | `11959bbfa67c486780558b7bc519f870` | `ce604c8908667c6a93989cc855d4f69839a960b2` | [AusGamers][full] |
| `offline_32878_to_35256.exe` | 181,420,550 | `ef741930640f29eeb05692edb440eb56` | `a9bfbba0085e6c122a21b373d6bb869ce9a8e0c5` | [AusGamers][p1] |
| `offline_34974_to_35256.exe` | 22,097,599 | `fcef2d9364e42c3d6af5078bfcb418a1` | `e5f57676ef65dca633a7c2d2e54d9625bb8017c9` | [AusGamers][p2] |

AusGamers lists the full ZIP on 14 May 2008 and both patches on 2 May 2008.
The [FilePlanet listing][fp] uses `FuryClient_v35256.zip` and a rounded size.
Do not transfer the AusGamers digests to that file without comparing the bytes.
The digests above describe **whole files**, not their extracted contents.
They help identify historical records but do not establish publisher authenticity.

Both updates lead **to** 35256. They are alternatives, not a sequence. Each
requires its corresponding base; a label alone does not prove it matches.
An update **from** 35256 to 35416 does not solve this. The Linux launcher
does not run patches. No applicable patch chain has been verified here.

## If the archive has already been unpacked

Look for the three files together: `setup.exe`, `setup-1a.bin`, `setup-1b.bin`.
The recorded installer stub is 799,696 bytes, SHA-256
`a176ffe7712b584aea8fc5fc22676cdb8b8bef27f0b2549cf4535da8c8e32c9e`. The stub describes the client, marker and Mortem map on the first
volume and eleven required script packages on the second. Neither the stub
nor either volume on its own is a full installation. There are no measured
whole-volume hashes here. Do not open the installer to identify it.

For an installed copy, `Binaries/buildversion.txt` should contain `35256`
followed by CRLF. Check the standard executable and exact map name too:

| Relative path | Bytes | Installer MD5 |
| --- | ---: | --- |
| `Binaries/Fury.exe` | 14,774,272 | `93bd1b5a4f148b46dfeb121f199f11f8` |
| `GOGame/Content/Maps/EL1_Mortem.fmap` | 8,797,712 | `4dfa642391e1a7c04205d0f05d25e4f5` |
| `GOGame/ScriptFinalRelease/GOGame.u` | 9,594,088 | `7e592d9c6942bea04834d502904d6b6a` |

The [14-file reference](../linux/v35256.tsv) comes from installer metadata,
**not** a complete inventory or a check against a live client. See
[offline comparison](../linux/README.md#help-identify-a-copy-without-installing-anything)
for a text-only checklist. Matching just the size, or the marker, is insufficient.
`EL2_Mortem` is a different map even though its declared size is identical.

## What would help

A filename, exact byte count (not size on disk), patch order, disc label, or
contact for permission is enough for a first reply. A holder can simply report
whether the checklist matched. Please omit private paths, account details,
and game files from public issues. Preserve original media unchanged.

[build]: https://jamerlybob.github.io/fury-devlog/posts/the-client-runs-the-side-doors-dont/
[full]: https://web.archive.org/web/20241115063802id_/https://www.ausgamers.com/files/download/35769/fury-age-of-the-chosen-client-v35256
[p1]: https://web.archive.org/web/20241115234940id_/https://www.ausgamers.com/files/download/35566/fury-age-of-the-chosen-patch-v32878-to-v35256
[p2]: https://web.archive.org/web/20241115071949id_/https://www.ausgamers.com/files/download/35567/fury-age-of-the-chosen-patch-v34974-to-v35256
[fp]: https://web.archive.org/web/20080519021552/http://www.fileplanet.com:80/173995/170000/fileinfo/fury-game-client?
