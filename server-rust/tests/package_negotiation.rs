use fury_wire::host::{DEFAULT_WELCOME, Host, HostConfig, HostEvent};
use fury_wire::package_negotiation::{
    HaveKey, HaveReply, PackageAdvertisement, PackageLineError, format_uses_line,
    format_version_id, parse_have,
};
use fury_wire::{BunchBody, Record, decode_packet, encode_control};

// Pinned C# PackageNegotiationSelfTest: synthetic metadata, no packages.
const GUID32: &str = "78605B61AABBCCDD0011223344556677";
const VERSION40: &str = "78605B61AABBCCDD00112233445566770BADF00D";
const USES: &str = "USES VERSIONID=78605B61AABBCCDD00112233445566770BADF00D PKG=GOGame FLAGS=9 SIZE=15734924 GEN=2";

fn package() -> PackageAdvertisement {
    PackageAdvertisement {
        name: "GOGame".into(),
        guid: [0x7860_5b61, 0xaabb_ccdd, 0x0011_2233, 0x4455_6677],
        post_guid: 0x0bad_f00d,
        package_flags: 9,
        file_size: 15_734_924,
        generations: 2,
    }
}

#[test]
fn default_version_id_appends_the_fifth_dword() {
    // Stock default 7l format. Refuted probe formats are deliberately omitted.
    let version = format_version_id(&package());
    assert_eq!(version, VERSION40);
    assert_eq!(version.len(), 40);
    assert_eq!(&version[..32], GUID32);
}

#[test]
fn uses_matches_the_stock_default_and_flags_are_signed() {
    let mut p = package();
    assert_eq!(format_uses_line(&p).unwrap(), USES);
    p.package_flags = 0x8000_0001;
    let high = format_uses_line(&p).unwrap();
    assert!(high.contains(" FLAGS=-2147483647 "));
    assert!(!high.contains("BASEPKG="));
}

#[test]
fn invalid_package_metadata_is_not_turned_into_control_tokens() {
    let mut p = package();
    p.name = "Synthetic Extra=2".into();
    assert_eq!(format_uses_line(&p), Err(PackageLineError::PackageName));
    p.name = "Synthetic_2".into();
    p.file_size = i32::MAX as u64 + 1;
    assert_eq!(format_uses_line(&p), Err(PackageLineError::PackageSize));
    p.file_size = 10;
    p.generations = u32::MAX;
    assert_eq!(format_uses_line(&p), Err(PackageLineError::Generation));
}

#[test]
fn both_have_keys_preserve_the_literal_id_and_generation() {
    // Stock parser accepts 32-byte text for VERSIONID too; it is not treated
    // as a match for a 40-digit offer.
    for (line, key, id, generation) in [
        (
            "HAVE VERSIONID=78605B61AABBCCDD0011223344556677 GEN=2",
            HaveKey::VersionId,
            GUID32,
            2,
        ),
        (
            "HAVE VERSIONID=78605B61AABBCCDD00112233445566770BADF00D GEN=2",
            HaveKey::VersionId,
            VERSION40,
            2,
        ),
        (
            "HAVE GUID=DEADBEEF00000000DEADBEEF00000000 GEN=1",
            HaveKey::Guid,
            "DEADBEEF00000000DEADBEEF00000000",
            1,
        ),
        (
            "HAVE  guid=deadBeef00000000DEADbeef00000000 gen=3",
            HaveKey::Guid,
            "deadBeef00000000DEADbeef00000000",
            3,
        ),
    ] {
        assert_eq!(
            parse_have(line).unwrap(),
            Some(HaveReply {
                key,
                id: id.into(),
                generation
            })
        );
    }
}

#[test]
fn malformed_and_ambiguous_have_lines_are_refused() {
    assert_eq!(parse_have("WELCOME LEVEL=EL1_Mortem"), Ok(None));
    assert_eq!(
        parse_have("HAVE GEN=3"),
        Err(PackageLineError::MissingIdentity)
    );
    for id in ["0000", "Z8605B61AABBCCDD0011223344556677", ""] {
        assert_eq!(
            parse_have(&format!("HAVE VERSIONID={id} GEN=2")),
            Err(PackageLineError::Identity)
        );
    }
    assert_eq!(
        parse_have(&format!("HAVE GUID={GUID32} VERSIONID={VERSION40} GEN=2")),
        Err(PackageLineError::DuplicateIdentity)
    );
    assert_eq!(
        parse_have(&format!("HAVE GUID={GUID32}")),
        Err(PackageLineError::MissingGeneration)
    );
    assert_eq!(
        parse_have(&format!("HAVE GUID={GUID32} GEN=NaN")),
        Err(PackageLineError::Generation)
    );
    assert_eq!(
        parse_have(&format!("HAVE GUID={GUID32} GEN=2 GEN=3")),
        Err(PackageLineError::DuplicateGeneration)
    );
}

#[test]
fn host_keeps_uses_order_and_have_observations_per_generation() {
    let mut second = package();
    second.name = "Synthetic_2".into();
    let second_line = format_uses_line(&second).unwrap();
    let config = HostConfig::default()
        .with_packages(&[package(), second])
        .unwrap();
    let mut host = Host::new(&config).unwrap();
    let a = ([192, 168, 1, 10], 7778).into();
    let b = ([192, 168, 1, 11], 7778).into();
    for who in [a, b] {
        host.receive(who, &encode_control(0, 1, "HELLO", true, false).unwrap(), 0);
        let login = host.receive(
            who,
            &encode_control(1, 2, "LOGIN", false, false).unwrap(),
            1,
        );
        let lines: Vec<_> = login
            .datagrams
            .iter()
            .flat_map(|d| decode_packet(&d.bytes).unwrap().records)
            .flat_map(|r| {
                if let Record::Bunch(bunch) = r
                    && let BunchBody::Control(lines) = bunch.body
                {
                    return lines;
                }
                Vec::new()
            })
            .collect();
        assert_eq!(lines, [USES, second_line.as_str(), DEFAULT_WELCOME]);
    }
    let received = host.receive(
        a,
        &encode_control(
            2,
            3,
            &format!("HAVE VERSIONID={VERSION40} GEN=2"),
            false,
            false,
        )
        .unwrap(),
        2,
    );
    assert_eq!(
        received.events,
        [HostEvent::PackageHave {
            peer: a,
            generation: 1,
            result: Ok(())
        }]
    );
    let rejected = host.receive(
        a,
        &encode_control(3, 4, "HAVE VERSIONID=broken GEN=2", false, false).unwrap(),
        3,
    );
    assert_eq!(
        rejected.events,
        [HostEvent::PackageHave {
            peer: a,
            generation: 1,
            result: Err(PackageLineError::Identity)
        }]
    );
    let history = host.peer(a).unwrap().package_replies();
    assert_eq!((history.valid, history.malformed), (1, 1));
    assert_eq!(history.last_valid.as_ref().unwrap().id, VERSION40);
    assert_eq!(host.peer(b).unwrap().package_replies().valid, 0);
    host.receive(a, &encode_control(4, 5, "", false, true).unwrap(), 4);
    assert!(host.peer(a).is_none());
    host.receive(a, &encode_control(0, 1, "HELLO", true, false).unwrap(), 5);
    let rejoined = host.peer(a).unwrap();
    assert_eq!(rejoined.generation(), 3);
    assert_eq!(rejoined.package_replies().valid, 0);
    assert!(rejoined.package_replies().last_valid.is_none());
}
