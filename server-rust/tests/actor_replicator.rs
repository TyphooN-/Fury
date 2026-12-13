use std::collections::BTreeMap;
use std::sync::Arc;

use fury_wire::actor_replicator::{
    ActorRepError, ReplicatedActor, Spawn, build_function_call_bunch, build_initial_bunches,
    build_items, build_open_record, build_update_bunches,
};
use fury_wire::class_net_cache::{ClassNetCache, NetFieldEntry, NetFieldKind};
use fury_wire::package_map::ObjectRef;
use fury_wire::rep_value::{NetRole, RepValue, read_enum, read_int, read_vector};
use fury_wire::replication_conditions::{RepContext, should_replicate};
use fury_wire::{BitReader, WireError};

// Synthetic actor/cache from stock ActorReplicatorSelfTest at ecfe82a6.
// Literal byte fixtures are derived from the reference layout and inputs,
// not from a readback of this implementation or a retail packet capture.
const OPEN_GRI: [u8; 8] = [0x3c, 0x34, 0, 0, 0x46, 0xee, 0xc4, 0x08];
const INITIAL_GRI: [u8; 29] = [
    0x3c, 0x34, 0, 0, 0x46, 0xee, 0xc4, 0x88, 0xf2, 0x92, 0x34, 0x01, 0, 0xa0, 0x2a, 0, 0, 0, 0x07,
    0xb0, 0, 0, 0, 0x78, 0, 0x0b, 0, 0, 0,
];

fn field(handle: u32, name: &str, owner: &str, type_name: &str, array_dim: u32) -> NetFieldEntry {
    NetFieldEntry {
        handle,
        name: name.to_owned(),
        owner_class: owner.to_owned(),
        kind: NetFieldKind::Property,
        type_name: type_name.to_owned(),
        array_dim,
        reliable: true,
        is_dynamic_array: type_name == "UArrayProperty",
    }
}

fn gri_cache() -> ClassNetCache {
    let actor = ClassNetCache::new(
        "Actor",
        None,
        vec![
            field(0, "RemoteRole", "Actor", "UByteProperty", 1),
            field(1, "Role", "Actor", "UByteProperty", 1),
            field(2, "Location", "Actor", "UStructProperty", 1),
            field(3, "bHidden", "Actor", "UBoolProperty", 1),
        ],
    )
    .unwrap();
    const GRI: &str = "GameReplicationInfo";
    ClassNetCache::new(
        GRI,
        Some(Arc::new(actor)),
        vec![
            field(4, "GameClass", GRI, "UClassProperty", 1),
            field(5, "MatchID", GRI, "UIntProperty", 1),
            field(6, "RemainingMinute", GRI, "UIntProperty", 1),
            field(7, "Teams", GRI, "UObjectProperty", 2),
        ],
    )
    .unwrap()
}

fn initial_context() -> RepContext {
    RepContext {
        net_initial: true,
        net_owner: true,
        net_dirty: true,
        skip_actor_property_replication: true,
        ..RepContext::new(NetRole::Authority, NetRole::SimulatedProxy)
    }
}

fn idx(value: u32) -> ObjectRef {
    ObjectRef::from_net_index(value).unwrap()
}

fn gri_actor() -> ReplicatedActor {
    let mut actor = ReplicatedActor::new(
        idx(6686),
        Spawn::Dynamic {
            location: (100.9, -50.1, 12.0),
            rotation: None,
        },
    );
    actor.values = BTreeMap::from([
        (
            "RemoteRole".into(),
            RepValue::net_role(NetRole::SimulatedProxy, 4),
        ),
        ("Role".into(), RepValue::net_role(NetRole::Authority, 4)),
        ("bHidden".into(), RepValue::Bool(true)),
        ("GameClass".into(), RepValue::Object(idx(1234))),
        ("MatchID".into(), RepValue::Int(42)),
        ("RemainingMinute".into(), RepValue::Int(9)),
    ]);
    actor.array_values.insert(
        "Teams".into(),
        BTreeMap::from([
            (1, RepValue::Object(idx(22))),
            (0, RepValue::Object(idx(11))),
        ]),
    );
    actor
}

#[test]
fn dynamic_open_record_has_archetype_and_compressed_location() {
    // Stock check 1.
    let actor = gri_actor();
    let bits = build_open_record(&actor);
    assert_eq!((bits.bit_len(), bits.as_bytes()), (60, OPEN_GRI.as_slice()));
    let mut r = BitReader::new(bits.as_bytes());
    assert_eq!(ObjectRef::read(&mut r), Ok(idx(6686)));
    assert_eq!(read_vector(&mut r), Ok((100.0, -50.0, 12.0)));
    assert_eq!(r.pos(), bits.bit_len());
}

#[test]
fn initial_bunch_keeps_handle_order_and_has_no_terminator() {
    // Stock check 2, plus a byte-exact oracle for the full payload.
    let cache = gri_cache();
    let actor = gri_actor();
    let c = initial_context();
    assert_eq!(cache.max_index(), 8);
    let items = build_items(&actor, &cache, &c).unwrap();
    let expected = [
        (0, None),
        (1, None),
        (3, None),
        (4, None),
        (5, None),
        (7, Some(0)),
        (7, Some(1)),
    ];
    assert_eq!(
        items
            .iter()
            .map(|item| (item.handle, item.element))
            .collect::<Vec<_>>(),
        expected
    );
    let bunches = build_initial_bunches(&actor, &cache, &c, 3).unwrap();
    assert_eq!(bunches.len(), 1);
    let b = &bunches[0];
    assert_eq!(
        (
            b.channel(),
            b.channel_type(),
            b.open(),
            b.close(),
            b.reliable()
        ),
        (3, 2, true, false, true)
    );
    assert_eq!(
        (b.payload_bits(), b.payload()),
        (230, INITIAL_GRI.as_slice())
    );
    let mut r = BitReader::new(b.payload());
    assert_eq!(ObjectRef::read(&mut r), Ok(idx(6686)));
    assert_eq!(read_vector(&mut r), Ok((100.0, -50.0, 12.0)));
    for (h, element) in expected {
        assert_eq!(r.read_int(cache.max_index()), Ok(h));
        if let Some(e) = element {
            assert_eq!(r.read_bits(8), Ok(u32::from(e)));
        }
        match h {
            0 => assert_eq!(read_enum(&mut r, 4), Ok(1)),
            1 => assert_eq!(read_enum(&mut r, 4), Ok(3)),
            3 => assert_eq!(r.read_bit(), Ok(true)),
            4 => assert_eq!(ObjectRef::read(&mut r), Ok(idx(1234))),
            5 => assert_eq!(read_int(&mut r), Ok(42)),
            7 => assert_eq!(
                ObjectRef::read(&mut r),
                Ok(idx(if element == Some(0) { 11 } else { 22 }))
            ),
            _ => unreachable!("unexpected synthetic handle"),
        }
    }
    assert_eq!(r.pos(), usize::from(b.payload_bits()));
}

#[test]
fn update_uses_non_initial_conditions_and_no_spawn_record() {
    // Stock check 3.
    let cache = gri_cache();
    let actor = gri_actor();
    let mut c = RepContext {
        net_initial: false,
        ..initial_context()
    };
    let items = build_items(&actor, &cache, &c).unwrap();
    assert_eq!(
        items.iter().map(|item| item.name).collect::<Vec<_>>(),
        ["MatchID", "RemainingMinute", "Teams", "Teams"]
    );
    let updates = build_update_bunches(&actor, &cache, &c, 4).unwrap();
    assert_eq!(updates.len(), 1);
    assert!(!updates[0].open() && updates[0].reliable());
    let mut r = BitReader::new(updates[0].payload());
    assert_eq!(r.read_int(cache.max_index()), Ok(5));
    assert_eq!(read_int(&mut r), Ok(42));
    assert_eq!(r.read_int(cache.max_index()), Ok(6));
    assert_eq!(read_int(&mut r), Ok(9));
    c.net_dirty = false;
    assert!(
        build_update_bunches(&actor, &cache, &c, 4)
            .unwrap()
            .is_empty()
    );
}

#[test]
fn static_array_has_one_index_byte_before_its_value() {
    // Stock check 4.
    let cache = gri_cache();
    let mut actor = ReplicatedActor::new(idx(1), Spawn::Static);
    actor.array_values.insert(
        "Teams".into(),
        BTreeMap::from([(1, RepValue::Object(idx(9)))]),
    );
    let items = build_items(&actor, &cache, &initial_context()).unwrap();
    assert_eq!(items.len(), 1);
    let item = &items[0];
    assert_eq!(
        (item.handle, item.element, item.bits.bit_len()),
        (7, Some(1), 43)
    );
    assert_eq!(item.bits.as_bytes(), [0x0f, 0x90, 0, 0, 0, 0]);
    let mut r = BitReader::new(item.bits.as_bytes());
    assert_eq!(r.read_int(cache.max_index()), Ok(7));
    assert_eq!(r.read_bits(8), Ok(1));
    assert_eq!(ObjectRef::read(&mut r), Ok(idx(9)));
    assert_eq!(r.pos(), item.bits.bit_len());
}

#[test]
fn split_keeps_properties_whole_and_opens_only_the_first_bunch() {
    // Stock check 5. Decode both full items, not just the combined bit count.
    let cache = gri_cache();
    let big = RepValue::Struct((0..70).map(RepValue::Int).collect());
    let mut actor = ReplicatedActor::new(idx(1), Spawn::Static);
    actor.values = BTreeMap::from([
        ("GameClass".into(), big.clone()),
        ("MatchID".into(), big.clone()),
        ("RemainingMinute".into(), big),
    ]);
    let bunches = build_initial_bunches(&actor, &cache, &initial_context(), 5).unwrap();
    assert_eq!(bunches.len(), 2);
    for (i, (b, expected_bits)) in bunches.iter().zip([2275, 2243]).enumerate() {
        assert_eq!(
            (b.channel(), b.channel_type(), b.open(), b.reliable()),
            (5, 2, i == 0, true)
        );
        assert_eq!(b.payload_bits(), expected_bits);
        let mut r = BitReader::new(b.payload());
        if i == 0 {
            assert_eq!(ObjectRef::read(&mut r), Ok(idx(1)));
        }
        assert_eq!(r.read_int(cache.max_index()), Ok(4 + i as u32));
        for value in 0..70 {
            assert_eq!(read_int(&mut r), Ok(value));
        }
        assert_eq!(r.pos(), usize::from(expected_bits));
    }
}

#[test]
fn unknown_properties_and_untranscribed_conditions_are_refused() {
    // Stock check 6 (unknown property / untranscribed class), plus an unknown
    // field of a known owner. Only known controller-wide blocks are broad.
    let mut actor = ReplicatedActor::new(idx(1), Spawn::Static);
    actor.values.insert("Nope".into(), RepValue::Int(0));
    let err = build_items(&actor, &gri_cache(), &initial_context()).unwrap_err();
    assert!(matches!(err, ActorRepError::UnknownProperty(name) if name == "Nope"));
    for owner in ["UntranscribedTestClass", "Actor"] {
        let err = should_replicate(owner, "weaponType", &initial_context()).unwrap_err();
        assert_eq!(
            (err.owner.as_str(), err.field.as_str()),
            (owner, "weaponType")
        );
    }
}

#[test]
fn body_data_requires_completion_and_respects_the_opt_out() {
    // Stock check 6 (appearance). No owner-only condition was present.
    let mut c = initial_context();
    assert_eq!(
        should_replicate("GOStitchedPawn", "BodyData", &c),
        Ok(false)
    );
    c.body_data_complete = true;
    c.net_owner = false;
    assert_eq!(should_replicate("GOStitchedPawn", "BodyData", &c), Ok(true));
    c.replicate_body_data = false;
    assert_eq!(
        should_replicate("GOStitchedPawn", "BodyData", &c),
        Ok(false)
    );
    assert_eq!(should_replicate("GOStitchedPawn", "gender", &c), Ok(true));
}

#[test]
fn rpc_marks_non_bool_parameters_once_and_copies_function_reliability() {
    // Synthetic: calls to both kinds of function use the owning class field.
    let mut reliable = field(0, "ClientTest", "Synthetic", "function", 1);
    reliable.kind = NetFieldKind::Function;
    let mut unreliable = reliable.clone();
    unreliable.name = "ClientOther".into();
    unreliable.handle = 1;
    unreliable.reliable = false;
    let cache = ClassNetCache::new("Synthetic", None, vec![reliable, unreliable]).unwrap();
    let params = [
        RepValue::Bool(false),
        RepValue::StaticArray(vec![RepValue::Byte(0x12), RepValue::Byte(0x34)]),
        RepValue::Bool(true),
    ];
    let b = build_function_call_bunch("ClientTest", &params, &cache, 4).unwrap();
    assert!(b.reliable() && !b.open() && !b.close());
    assert_eq!(
        (b.channel(), b.channel_type(), b.payload_bits()),
        (4, 2, 20)
    );
    assert_eq!(b.payload(), [0x94, 0xa0, 0x09]);
    let b = build_function_call_bunch("ClientOther", &params, &cache, 4).unwrap();
    assert!(!b.reliable());
    assert_eq!(b.payload(), [0x95, 0xa0, 0x09]);
    assert!(
        matches!(build_function_call_bunch("Absent", &params, &cache, 4), Err(ActorRepError::UnknownFunction(name)) if name == "Absent")
    );
}

#[test]
fn oversized_property_is_refused_and_a_near_cap_item_is_not_split() {
    // Synthetic: 3 handle bits plus 125 or 126 Int values, and a 32-bit open.
    let cache = gri_cache();
    let mut actor = ReplicatedActor::new(idx(1), Spawn::Static);
    actor.values.insert(
        "MatchID".into(),
        RepValue::Struct(vec![RepValue::Int(0); 125]),
    );
    let c = initial_context();
    let bunches = build_initial_bunches(&actor, &cache, &c, 5).unwrap();
    assert_eq!(
        bunches
            .iter()
            .map(|b| (b.open(), b.payload_bits()))
            .collect::<Vec<_>>(),
        [(true, 32), (false, 4003)]
    );
    actor.values.insert(
        "MatchID".into(),
        RepValue::Struct(vec![RepValue::Int(0); 126]),
    );
    assert!(
        matches!(build_initial_bunches(&actor, &cache, &c, 5), Err(ActorRepError::FieldTooLarge { field, bits: 4035 }) if field == "MatchID")
    );
}

#[test]
fn invalid_array_values_and_control_channel_actor_open_are_refused() {
    // Synthetic: element is in dimension 257 but cannot fit one byte.
    let cache = ClassNetCache::new(
        "GameReplicationInfo",
        None,
        vec![
            field(0, "Teams", "GameReplicationInfo", "UObjectProperty", 257),
            field(1, "MatchID", "GameReplicationInfo", "UArrayProperty", 1),
        ],
    )
    .unwrap();
    let mut actor = ReplicatedActor::new(idx(1), Spawn::Static);
    let c = initial_context();
    actor.array_values.insert(
        "Teams".into(),
        BTreeMap::from([(256, RepValue::Object(idx(11)))]),
    );
    assert!(matches!(
        build_items(&actor, &cache, &c),
        Err(ActorRepError::ArrayElementOutOfRange { element: 256, .. })
    ));
    actor.array_values.clear();
    actor.values.insert("MatchID".into(), RepValue::Int(42));
    assert!(
        matches!(build_items(&actor, &cache, &c), Err(ActorRepError::ExpectedDynamicArrayMarker(name)) if name == "MatchID")
    );
    actor.values.insert("MatchID".into(), RepValue::DynArray);
    let items = build_items(&actor, &cache, &c).unwrap();
    assert_eq!(
        (
            items.len(),
            items[0].bits.bit_len(),
            items[0].bits.as_bytes()
        ),
        (1, 1, [1].as_slice())
    );
    assert!(matches!(
        build_initial_bunches(&actor, &cache, &c, 0),
        Err(ActorRepError::Wire(WireError::ChannelOutOfRange))
    ));
}
