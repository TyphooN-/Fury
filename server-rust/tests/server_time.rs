use std::net::SocketAddr;
use std::sync::Arc;

use fury_wire::actor_replicator::{ReplicatedActor, Spawn};
use fury_wire::arena_session::{ArenaPlan, SessionActor};
use fury_wire::class_net_cache::{ClassNetCache, NetFieldEntry, NetFieldKind};
use fury_wire::host::{Host, HostConfig, HostEvent, LeaveReason, Step};
use fury_wire::package_map::ObjectRef;
use fury_wire::rep_value::{NetRole, read_double, read_float, read_int};
use fury_wire::replication_conditions::RepContext;
use fury_wire::{
    BitReader, BunchBody, OutBunch, Record, decode_packet, encode_ack, encode_bunch,
    encode_control, encode_keepalive,
};

// Synthetic channel/handles, with the time schedule and parameter order from
// the pinned C# Program.cs (SendServerTimeIfDue).
fn fixture(has_time_function: bool) -> Host {
    let names = if has_time_function {
        &["ClientAckGoodMove", "ClientSetServerTime"][..]
    } else {
        &["ClientAckGoodMove"][..]
    };
    let fields = names
        .iter()
        .enumerate()
        .map(|(i, &name)| NetFieldEntry {
            handle: i as u32,
            name: name.into(),
            owner_class: "GODynamicPlayerController".into(),
            kind: NetFieldKind::Function,
            type_name: "function".into(),
            array_dim: 1,
            reliable: false, // Synthetic: clock traffic is distinct from reliable resends.
            is_dynamic_array: false,
        })
        .collect();
    let cache = Arc::new(ClassNetCache::new("GODynamicPlayerController", None, fields).unwrap());
    let pc = SessionActor::new(
        "PC",
        cache,
        ReplicatedActor::new(ObjectRef::from_net_index(100).unwrap(), Spawn::Static),
        RepContext::new(NetRole::Authority, NetRole::AutonomousProxy),
    );
    let plan = Arc::new(ArenaPlan::new(vec![pc], 3).unwrap());
    let config = HostConfig {
        retransmit_ms: u64::MAX,
        keepalive_ms: u64::MAX,
        peer_timeout_ms: u64::MAX,
        ..HostConfig::default()
    };
    Host::with_arena(&config, plan).unwrap()
}

fn endpoint(host: u8) -> SocketAddr {
    ([192, 168, 1, host], 7778).into()
}

fn join_at(host: &mut Host, peer: SocketAddr, now_ms: u64) {
    // Place JOIN exactly at now_ms, opening the synthetic PC in packet 5.
    for (id, line) in [(0, "HELLO"), (1, "LOGIN"), (2, "JOIN")] {
        let packet = encode_control(id, id + 1, line, id == 0, false).unwrap();
        let result = host.receive(peer, &packet, now_ms - 2 + u64::from(id));
        assert_eq!(result.datagrams.len(), 2);
        assert_eq!(result.datagrams[1].packet_id, i64::from(id) * 2 + 1);
    }
    assert!(host.peer(peer).unwrap().arena().is_some());
}

fn ack_opens(host: &mut Host, peer: SocketAddr, now_ms: u64) {
    for (client, server) in [(3, 1), (4, 3), (5, 5)] {
        let packet = encode_ack(client, server).unwrap();
        assert!(host.receive(peer, &packet, now_ms).datagrams.is_empty());
    }
    assert!(
        host.peer(peer)
            .unwrap()
            .connection()
            .channel(3)
            .unwrap()
            .open_acked()
    );
}

fn expect_server_time(step: &Step, peer: SocketAddr, generation: u64, seconds: f64) {
    assert!(step.events.is_empty());
    assert_eq!(
        step.datagrams.len(),
        1,
        "expected one scheduled ClientSetServerTime"
    );
    let d = &step.datagrams[0];
    assert_eq!((d.to, d.generation), (peer, generation));
    let packet = decode_packet(&d.bytes).unwrap();
    let [Record::Bunch(b)] = packet.records.as_slice() else {
        panic!("expected clock RPC, not a keepalive or ACK");
    };
    assert_eq!(
        (b.channel, b.open, b.close, b.sequence),
        (3, false, false, None)
    );
    let BunchBody::Data(payload) = &b.body else {
        panic!("expected clock RPC payload");
    };
    let mut bits = BitReader::with_bit_len(payload, usize::from(b.payload_bits)).unwrap();
    assert_eq!(bits.read_int(2), Ok(1));
    assert_eq!(bits.read_bit(), Ok(true));
    assert_eq!(read_double(&mut bits), Ok(seconds));
    assert_eq!(bits.read_bit(), Ok(true));
    assert_eq!(read_int(&mut bits), Ok(0));
    assert_eq!(bits.read_bit(), Ok(true));
    assert_eq!(read_float(&mut bits), Ok(0.0));
    assert_eq!(bits.remaining(), 0);
}

#[test]
fn clock_retries_on_unacked_pc_then_rearms_from_the_actual_send() {
    let mut host = fixture(true);
    let a = endpoint(10);
    assert!(host.tick(0).datagrams.is_empty());
    join_at(&mut host, a, 100);
    assert!(host.tick(1099).datagrams.is_empty());
    assert!(host.tick(1100).datagrams.is_empty()); // PC is not open-ACKed.
    ack_opens(&mut host, a, 1500);
    assert!(host.tick(2099).datagrams.is_empty());
    expect_server_time(&host.tick(2100), a, 1, 2.1);
    assert!(host.tick(17_099).datagrams.is_empty());
    let inbound = encode_keepalive(6).unwrap();
    expect_server_time(&host.receive(a, &inbound, 17_100), a, 1, 17.1);
    // A long caller gap emits one time stamp and does not replay elapsed slots.
    expect_server_time(&host.tick(50_000), a, 1, 50.0);
    assert!(host.tick(50_000).datagrams.is_empty());
}

#[test]
fn each_generation_has_its_own_clock_deadline_and_rejoin_does_not_reset_a() {
    let mut host = fixture(true);
    let (a, b) = (endpoint(10), endpoint(11));
    assert!(host.tick(0).datagrams.is_empty());
    join_at(&mut host, a, 100);
    ack_opens(&mut host, a, 110);
    join_at(&mut host, b, 200);
    ack_opens(&mut host, b, 210);
    expect_server_time(&host.tick(1100), a, 1, 1.1);
    expect_server_time(&host.tick(1200), b, 2, 1.2);
    let close = OutBunch::new(0, 1, false, true, true, Vec::new(), 0).unwrap();
    let step = host.receive(b, &encode_bunch(6, Some(4), &close).unwrap(), 2000);
    assert_eq!(
        step.events,
        [HostEvent::Left {
            peer: b,
            generation: 2,
            reason: LeaveReason::Closed
        }]
    );
    expect_server_time(&host.tick(16_100), a, 1, 16.1);
    join_at(&mut host, b, 17_000);
    ack_opens(&mut host, b, 17_025);
    assert!(host.tick(17_999).datagrams.is_empty());
    expect_server_time(&host.tick(18_000), b, 3, 18.0);
    expect_server_time(&host.tick(31_100), a, 1, 31.1);
    assert!(host.peer(a).unwrap().in_arena());
}

#[test]
fn absent_metadata_does_not_guess_a_clock_handle_or_fail_the_session() {
    let mut host = fixture(false);
    let a = endpoint(10);
    assert!(host.tick(0).datagrams.is_empty());
    join_at(&mut host, a, 100);
    ack_opens(&mut host, a, 200);
    let step = host.tick(1100);
    assert!(step.datagrams.is_empty() && step.events.is_empty());
    assert!(host.peer(a).unwrap().arena_error().is_none());
}
