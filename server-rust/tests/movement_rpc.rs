use std::sync::Arc;

use fury_wire::actor_replicator::{ReplicatedActor, Spawn, build_function_call_bunch};
use fury_wire::arena_session::{ArenaPlan, SessionActor};
use fury_wire::class_net_cache::{ClassNetCache, NetFieldEntry, NetFieldKind};
use fury_wire::host::{Host, HostConfig};
use fury_wire::movement_rpc::{MovementKind, decode_movement};
use fury_wire::package_map::ObjectRef;
use fury_wire::rep_value::{NetRole, RepValue, read_float};
use fury_wire::replication_conditions::RepContext;
use fury_wire::{
    BitReader, BitWriter, Bunch, BunchBody, OutBunch, Record, WireError, decode_packet, encode_ack,
    encode_bunch, encode_control,
};

// All packets here are synthetic. The cache and parameter values are from
// the pinned C# MovementRpcSelfTest, not inferred package indexes.
fn cache() -> ClassNetCache {
    let fields = ["ServerMove", "DualServerMove", "ClientAckGoodMove"]
        .into_iter()
        .enumerate()
        .map(|(handle, name)| NetFieldEntry {
            handle: handle as u32,
            name: name.into(),
            owner_class: "PlayerController".into(),
            kind: NetFieldKind::Function,
            type_name: "function".into(),
            array_dim: 1,
            reliable: false,
            is_dynamic_array: false,
        })
        .collect();
    ClassNetCache::new("PlayerController", None, fields).unwrap()
}

fn vector(x: f32, y: f32, z: f32) -> RepValue {
    RepValue::Vector { x, y, z }
}

fn server_move(cache: &ClassNetCache) -> OutBunch {
    build_function_call_bunch(
        "ServerMove",
        &[
            RepValue::Float(12.5),
            vector(10.0, -20.0, 30.0),
            vector(-6470.0, 3197.0, 4311.0),
            RepValue::Byte(3),
            RepValue::Byte(4),
            RepValue::Int(0x89ab_cdefu32 as i32),
        ],
        cache,
        3,
    )
    .unwrap()
}

fn append_packet_bits(w: &mut BitWriter, bunch: &OutBunch) {
    let mut r = BitReader::new(bunch.payload());
    for _ in 0..bunch.payload_bits() {
        w.write_bit(r.read_bit().unwrap());
    }
}

fn incoming(w: BitWriter) -> Bunch {
    Bunch {
        channel: 3,
        open: false,
        close: false,
        sequence: None,
        channel_type: None,
        payload_bits: w.bit_len() as u16,
        body: BunchBody::Data(w.into_bytes()),
    }
}

#[test]
fn stock_dual_then_single_move_consumes_the_complete_stream() {
    let cache = cache();
    let dual = build_function_call_bunch(
        "DualServerMove",
        &[
            RepValue::Float(11.5),
            vector(1.0, 2.0, 3.0),
            RepValue::Byte(5),
            RepValue::Int(6),
            RepValue::Float(12.5),
            vector(10.0, -20.0, 30.0),
            vector(-6470.0, 3197.0, 4311.0),
            RepValue::Byte(7),
            RepValue::Byte(8),
            RepValue::Int(9),
        ],
        &cache,
        3,
    )
    .unwrap();
    let mut w = BitWriter::new();
    append_packet_bits(&mut w, &dual);
    append_packet_bits(&mut w, &server_move(&cache));
    let report = decode_movement(&incoming(w), &cache).unwrap().unwrap();
    assert_eq!(report.unsupported_tail, None);
    let [dual, single] = report.calls.as_slice() else {
        panic!("expected exactly two calls");
    };
    assert_eq!(dual.kind, MovementKind::DualServerMove);
    assert_eq!(
        (
            dual.timestamp0,
            dual.latest_timestamp(),
            dual.client_location
        ),
        (Some(11.5), Some(12.5), Some((-6470.0, 3197.0, 4311.0)))
    );
    assert_eq!(
        (
            dual.accel0,
            dual.pending_flags,
            dual.view0,
            dual.accel,
            dual.new_flags,
            dual.client_roll,
            dual.view
        ),
        (
            Some((1.0, 2.0, 3.0)),
            Some(5),
            Some(6),
            Some((10.0, -20.0, 30.0)),
            Some(7),
            Some(8),
            Some(9)
        )
    );
    assert_eq!(single.kind, MovementKind::ServerMove);
    assert_eq!(
        (
            single.timestamp0,
            single.latest_timestamp(),
            single.new_flags,
            single.view
        ),
        (None, Some(12.5), Some(3), Some(0x89ab_cdefu32 as i32))
    );
}

#[test]
fn absent_parameters_take_no_value_bits_and_first_timestamp_is_the_fallback() {
    // DualServerMove with only the earlier timestamp present.
    let mut w = BitWriter::new();
    w.write_int(1, 3);
    w.write_bit(true);
    RepValue::Float(11.5).write(&mut w);
    for _ in 0..9 {
        w.write_bit(false);
    }
    let result = decode_movement(&incoming(w), &cache()).unwrap().unwrap();
    let [movement] = result.calls.as_slice() else {
        panic!("one move expected");
    };
    assert_eq!(movement.latest_timestamp(), Some(11.5));
    assert_eq!(
        (
            movement.timestamp,
            movement.accel0,
            movement.client_location,
            movement.view
        ),
        (None, None, None, None)
    );
}

#[test]
fn truncated_move_cannot_consume_padding_or_return_a_partial_known_stream() {
    let cache = cache();
    let bunch = server_move(&cache);
    let mut w = BitWriter::new();
    append_packet_bits(&mut w, &bunch);
    append_packet_bits(&mut w, &bunch);
    let mut stream = incoming(w);
    stream.payload_bits -= 1;
    assert_eq!(
        decode_movement(&stream, &cache),
        Err(WireError::UnexpectedEnd)
    );
}

#[test]
fn unsupported_first_handle_is_ignored_and_a_known_prefix_is_reported() {
    let cache = cache();
    let mut w = BitWriter::new();
    w.write_int(2, 3); // ClientAckGoodMove is not an inbound move.
    assert_eq!(decode_movement(&incoming(w), &cache), Ok(None));
    let mut w = BitWriter::new();
    let move_bunch = server_move(&cache);
    append_packet_bits(&mut w, &move_bunch);
    w.write_int(2, 3);
    let mut stream = incoming(w);
    let decoded = decode_movement(&stream, &cache).unwrap().unwrap();
    assert_eq!(decoded.calls.len(), 1);
    assert_eq!(decoded.unsupported_tail, Some(2));
    stream.open = true;
    assert_eq!(decode_movement(&stream, &cache), Ok(None));
    stream.open = false;
    stream.close = true;
    assert_eq!(decode_movement(&stream, &cache), Ok(None));
}

#[test]
fn host_good_move_ack_uses_only_the_senders_open_player_controller() {
    let cache = Arc::new(cache());
    let pc = SessionActor::new(
        "PC",
        Arc::clone(&cache),
        ReplicatedActor::new(ObjectRef::from_net_index(100).unwrap(), Spawn::Static),
        RepContext::new(NetRole::Authority, NetRole::AutonomousProxy),
    );
    let plan = Arc::new(ArenaPlan::new(vec![pc], 3).unwrap());
    let mut host = Host::with_arena(&HostConfig::default(), plan).unwrap();
    let a = ([192, 168, 1, 10], 7778).into();
    let b = ([192, 168, 1, 11], 7778).into();
    for (who, time) in [(a, 0), (b, 4)] {
        for (id, line) in [(0, "HELLO"), (1, "LOGIN"), (2, "JOIN")] {
            let step = host.receive(
                who,
                &encode_control(id, id + 1, line, id == 0, false).unwrap(),
                time + u64::from(id),
            );
            assert_eq!(step.datagrams.len(), 2);
        }
    }
    let mov = server_move(&cache);
    let early = host.receive(a, &encode_bunch(3, None, &mov).unwrap(), 8);
    assert_eq!(early.datagrams.len(), 1); // packet-level ACK only
    assert_eq!(
        decode_packet(&early.datagrams[0].bytes).unwrap().records,
        [Record::Ack(3)]
    );
    for (id, server_id) in [(4, 1), (5, 3), (6, 5)] {
        assert!(
            host.receive(a, &encode_ack(id, server_id).unwrap(), 9 + u64::from(id))
                .datagrams
                .is_empty()
        );
    }
    let wrong_ch = OutBunch::new(
        2,
        2,
        false,
        false,
        false,
        mov.payload().to_vec(),
        mov.payload_bits(),
    )
    .unwrap();
    assert_eq!(
        host.receive(a, &encode_bunch(7, None, &wrong_ch).unwrap(), 16)
            .datagrams
            .len(),
        1
    );
    let step = host.receive(a, &encode_bunch(8, None, &mov).unwrap(), 17);
    assert_eq!(step.datagrams.len(), 2);
    assert!(step.events.is_empty());
    assert!(
        step.datagrams
            .iter()
            .all(|d| (d.to, d.generation) == (a, 1))
    );
    assert_eq!(
        decode_packet(&step.datagrams[0].bytes).unwrap().records,
        [Record::Ack(8)]
    );
    let records = decode_packet(&step.datagrams[1].bytes).unwrap().records;
    let [Record::Bunch(reply)] = records.as_slice() else {
        panic!("expected exactly one RPC bunch");
    };
    let BunchBody::Data(bytes) = &reply.body else {
        panic!("expected actor bits");
    };
    let mut bits = BitReader::new(bytes);
    assert_eq!((reply.channel, reply.sequence), (3, None));
    assert_eq!(bits.read_int(cache.max_index()), Ok(2));
    assert_eq!(bits.read_bit(), Ok(true));
    assert_eq!(read_float(&mut bits), Ok(12.5));
    assert_eq!(bits.pos(), usize::from(reply.payload_bits));
    assert!(
        !host
            .peer(b)
            .unwrap()
            .connection()
            .channel(3)
            .unwrap()
            .open_acked()
    );
}
