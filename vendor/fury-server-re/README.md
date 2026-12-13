# Arena server reference

These are unmodified files from [James (Jamerlybob)’s `fury-server-re` at `ecfe82a601aaca7c8fd5bd0268f12d02c2da653e`](https://github.com/Jamerlybob/fury-server-re/tree/ecfe82a601aaca7c8fd5bd0268f12d02c2da653e). See the [original MIT notice](LICENSE). It covers upstream code and notes, not Fury game assets or trademarks.

The [Linux launcher](../../linux/README.md) uses `Fury.ArenaServer`, `Fury.Net`, `Fury.Packages` and `research/phase2/uelib-fury-build35256.patch`. Its container recipe pins UELib to `dab9a3be1875d09450c021f8ecc06f5f65a56242`, as in [upstream CI](https://github.com/Jamerlybob/fury-server-re/blob/ecfe82a601aaca7c8fd5bd0268f12d02c2da653e/.github/workflows/ci.yml). Only the selected sources and patch are used from this directory. No sibling checkout, Git submodule, or upstream workflow is required.

The [Rust port](../../server-rust/README.md) is developed separately in this project. It uses the C# code as a behavioral reference, not as a Rust build dependency. This directory is a snapshot; changes to the separate fork do not update it.
