//! The operative `USES`/`HAVE` forms from `Fury.Packages/PackageNegotiation.cs`.
//! Input metadata is supplied by the caller in package-map order. Neither an
//! announcement nor a syntactically valid HAVE proves an installed package.

use std::fmt;

/// Header data needed by the control exchange, without package-loader state.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct PackageAdvertisement {
    pub name: String,
    /// The four FGuid dwords in the header's wire order.
    pub guid: [u32; 4],
    pub post_guid: u32,
    pub package_flags: u32,
    pub file_size: u64,
    pub generations: u32,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PackageLineError {
    PackageName,
    PackageSize,
    Generation,
    Identity,
    MissingIdentity,
    MissingGeneration,
    DuplicateIdentity,
    DuplicateGeneration,
}

impl fmt::Display for PackageLineError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Self::PackageName => "package name is not a single ASCII package token",
            Self::PackageSize => "package size does not fit the signed SIZE field",
            Self::Generation => "GEN must be a nonnegative signed-32-bit decimal",
            Self::Identity => "HAVE identity must be 32 or 40 hexadecimal digits",
            Self::MissingIdentity => "HAVE is missing GUID or VERSIONID",
            Self::MissingGeneration => "HAVE is missing GEN",
            Self::DuplicateIdentity => "HAVE contains more than one identity",
            Self::DuplicateGeneration => "HAVE contains more than one GEN field",
        })
    }
}

impl std::error::Error for PackageLineError {}

/// The five-dword Fury version ID: FGuid, then the header's post-GUID dword.
pub fn format_version_id(pkg: &PackageAdvertisement) -> String {
    let [a, b, c, d] = pkg.guid;
    format!("{a:08X}{b:08X}{c:08X}{d:08X}{:08X}", pkg.post_guid)
}

/// Emit the operative form. The C# command-line options for refuted prefix,
/// bare GUID and BASEPKG probes intentionally have no production equivalent.
pub fn format_uses_line(pkg: &PackageAdvertisement) -> Result<String, PackageLineError> {
    if pkg.name.is_empty()
        || !pkg
            .name
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'-' | b'.'))
    {
        return Err(PackageLineError::PackageName);
    }
    let size = i32::try_from(pkg.file_size).map_err(|_| PackageLineError::PackageSize)?;
    let generations = i32::try_from(pkg.generations).map_err(|_| PackageLineError::Generation)?;
    let flags = pkg.package_flags as i32;
    Ok(format!(
        "USES VERSIONID={} PKG={} FLAGS={flags} SIZE={size} GEN={generations}",
        format_version_id(pkg),
        pkg.name
    ))
}

/// Keep the supplied order. Reordering changes the flat object index space.
pub fn build_uses_lines(
    packages: &[PackageAdvertisement],
) -> Result<Vec<String>, PackageLineError> {
    packages.iter().map(format_uses_line).collect()
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum HaveKey {
    VersionId,
    Guid,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct HaveReply {
    pub key: HaveKey,
    /// The literal hex text from the client, with no case or width rewrite.
    pub id: String,
    pub generation: i32,
}

/// `Ok(None)` is not a HAVE line. For HAVE, validate the identity's literal
/// hex shape and require exactly one `GEN`. Unknown fields are ignored, as
/// in the reference, but duplicate recognized fields are refused here.
pub fn parse_have(line: &str) -> Result<Option<HaveReply>, PackageLineError> {
    let mut words = line.split_ascii_whitespace();
    if words.next() != Some("HAVE") {
        return Ok(None);
    }
    let mut identity = None;
    let mut generation = None;
    for word in words {
        let Some((key, value)) = word.split_once('=') else {
            continue;
        };
        let recognized = if key.eq_ignore_ascii_case("VERSIONID") {
            Some(HaveKey::VersionId)
        } else if key.eq_ignore_ascii_case("GUID") {
            Some(HaveKey::Guid)
        } else {
            None
        };
        if let Some(key) = recognized {
            if identity.is_some() {
                return Err(PackageLineError::DuplicateIdentity);
            }
            if !matches!(value.len(), 32 | 40) || !value.bytes().all(|b| b.is_ascii_hexdigit()) {
                return Err(PackageLineError::Identity);
            }
            identity = Some((key, value));
        } else if key.eq_ignore_ascii_case("GEN") {
            if generation.is_some() {
                return Err(PackageLineError::DuplicateGeneration);
            }
            if value.is_empty() || !value.bytes().all(|b| b.is_ascii_digit()) {
                return Err(PackageLineError::Generation);
            }
            generation = Some(
                value
                    .parse::<i32>()
                    .map_err(|_| PackageLineError::Generation)?,
            );
        }
    }
    let (key, id) = identity.ok_or(PackageLineError::MissingIdentity)?;
    let generation = generation.ok_or(PackageLineError::MissingGeneration)?;
    Ok(Some(HaveReply {
        key,
        id: id.into(),
        generation,
    }))
}
