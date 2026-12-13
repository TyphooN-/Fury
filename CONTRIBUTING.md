# Contributing to Auran's Fury preservation

[Work to date](docs/progress.md) explains what we've checked, what James
reported on Windows and what still needs proof on Linux. You don't need a
copy of Fury to help.

## Have a lead on build 35256?

Compare your notes with the [archive catalogue](docs/fury-35256-identification.md).
[Search existing issues](https://github.com/TyphooN-/Fury/issues) first. If
you don't find the same lead, [open an issue](https://github.com/TyphooN-/Fury/issues/new)
with whatever fields you know:

```text
Title: 35256 lead — <archive, disc, update or installed copy>
Source: <public catalogue citation or general description>
Observed directly or reported by someone else:
Filename or disc label, exact bytes and checksum algorithm/value:
For an update: starting build, ending build and how you know:
For an installation: number of checklist matches and any differing entries:
What remains uncertain:
```

A partial answer is useful. Please distinguish a checksum of an archive from a
checksum of an installed file. If you know an appropriate public contact for
preservation permission, a link to that channel is enough.

**Keep game files and private information out of GitHub.** No installer uploads,
patches from the game, mirrors, extracted assets, packet captures, raw logs,
account details, personal contact information or local paths. Don't run an old
installer to identify it. The [offline comparison guide](linux/README.md#identify-a-file-before-installing)
explains how to check a file without executing it.

## Try the media-free checks

From the repository root on Linux, as a regular user, with Python 3.11+ at
`/usr/bin/python3`:

```sh
python3 -I -S -B tools/offline/demo.py
./fury.sh identify
./fury.sh checksums
```

Expect an 11-frame Python demo, a list of archive leads and 14 checksum lines,
respectively. With no file argument, `identify` prints guidance. `checksums`
prints expected values. Neither command checks your installation by itself.

For the launcher suite, also install `md5sum` and `bsdtar` (`coreutils` and
`libarchive` on Arch). No Wine, Podman, display or game files are needed:

```sh
/usr/bin/python3 -I -S -B linux/test_fury.py -q
```

For Rust, use a toolchain supporting the 2024 edition with rustfmt installed.
Run the tests in an isolated environment without networking. Cargo's `--offline`
flag controls dependency access; it doesn't sandbox a test executable.

```sh
cargo fmt --manifest-path server-rust/Cargo.toml --all -- --check
cargo test --manifest-path server-rust/Cargo.toml --offline --locked
```

The [Rust notes](server-rust/README.md) explain reference differences and
compile-only checks. The Python demo is not a substitute for the Rust suite.

## Good first contributions

| Area | A useful result |
| --- | --- |
| Preservation | Find an independent catalogue entry and explain whether its size or digest matches the [known entries](docs/fury-35256-identification.md). Don't infer equivalence from a similar filename. |
| Documentation | Compare a claim in the [devlog guide](docs/fury-devlog.md) to the linked post. Cite the passage and distinguish the original platform from the Linux target. |
| Linux | Reproduce a confusing error with a temporary, invented fixture in [the launcher tests](linux/test_fury.py). Check that the error is helpful and the existing installation stays untouched. |
| Rust | Pick one behavior in the [reference comparison](server-rust/README.md). Show expected and observed results for the same small, synthetic input. For example, can one peer's delayed acknowledgement affect another peer's view? |

For a bug report, include the revision (`git rev-parse --short HEAD`), platform,
relevant tool versions, minimal steps, expected result and actual result in your
own words. Say whether it came from a fixture, source inspection or a real run.
For a skipped check, report the skip rather than calling it a pass.

## Sending a pull request

1. Branch from `main` and target **[TyphooN-/Fury](https://github.com/TyphooN-/Fury)**.
   The [vendored C# reference](vendor/fury-server-re/README.md) is pinned for
   comparison. Keep Rust and launcher changes outside that snapshot.
2. Keep the change focused. Add a regression test for a behavior change, and
   update [the progress record](docs/progress.md) when the evidence changes a
   milestone. State what you ran, what passed and what you couldn't test.
3. New files are ignored by default. Add only the exact reviewed path to
   [`.gitignore`](.gitignore), not a blanket directory exception. Review
   `git diff --cached --name-only` and `git diff --cached --check` before committing.
4. Submit only work you can share under the [project license](LICENSE). Keep
   [James's and UELib's notices](NOTICES.md) with derived work. The license
   doesn't cover the game or grant permission to redistribute it.
