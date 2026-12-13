use std::net::SocketAddr;
use std::sync::Arc;

use fury_wire::actor_replicator::{ReplicatedActor, Spawn};
use fury_wire::arena_session::{ArenaPlan, SessionActor};
use fury_wire::class_net_cache::{ClassNetCache, NetFieldEntry, NetFieldKind};
use fury_wire::host::{Datagram, Host, HostConfig, HostEvent, LeaveReason, Step};
use fury_wire::package_map::ObjectRef;
use fury_wire::rep_value::{NetRole, read_vector};
use fury_wire::replication_conditions::RepContext;
use fury_wire::shared_arena::{SharedPawnError, SharedPawnPlan};
use fury_wire::{
    BitReader, Bunch, BunchBody, OutBunch, Record, decode_packet, encode_ack, encode_bunch,
    encode_control,
};

// These handles, archetypes and positions are synthetic. The bootstrap PC
// reserves channel 3; each recipient must allocate its own remote view.
fn host() -> Host {
    let pc_cache = Arc::new(ClassNetCache::new("PC", None, vec![]).unwrap());
    let pc = SessionActor::new(
        "PC",
        pc_cache,
        ReplicatedActor::new(ObjectRef::from_net_index(100).unwrap(), Spawn::Static),
        RepContext::new(NetRole::Authority, NetRole::AutonomousProxy),
    );
    let avatar = Arc::new(
        ClassNetCache::new(
            "Actor",
            None,
            vec![
                NetFieldEntry {
                    handle: 0,
                    name: "bHidden".into(),
                    owner_class: "Actor".into(),
                    kind: NetFieldKind::Property,
                    type_name: "UBoolProperty".into(),
                    array_dim: 1,
                    reliable: true,
                    is_dynamic_array: false,
                },
                NetFieldEntry {
                    handle: 1,
                    name: "Location".into(),
                    owner_class: "Actor".into(),
                    kind: NetFieldKind::Property,
                    type_name: "UStructProperty".into(),
                    array_dim: 1,
                    reliable: true,
                    is_dynamic_array: false,
                },
            ],
        )
        .unwrap(),
    );
    let remote = SharedPawnPlan::new(
        avatar,
        ObjectRef::from_net_index(200).unwrap(),
        [10, -20, 30],
    )
    .unwrap();
    let plan = ArenaPlan::new(vec![pc], 3)
        .unwrap()
        .with_shared_pawn(remote)
        .unwrap();
    let config = HostConfig {
        retransmit_ms: u64::MAX,
        keepalive_ms: u64::MAX,
        peer_timeout_ms: 100,
        ..HostConfig::default()
    };
    Host::with_arena(&config, Arc::new(plan)).unwrap()
}

fn addr(n: u8) -> SocketAddr {
    ([192, 168, 1, n], 7778).into()
}

fn join(host: &mut Host, addr: SocketAddr, at: u64) -> Step {
    for (id, line) in [(0, "HELLO"), (1, "LOGIN")] {
        let packet = encode_control(id, id + 1, line, id == 0, false).unwrap();
        let result = host.receive(addr, &packet, at + u64::from(id));
        assert_eq!(result.datagrams.len(), 2);
    }
    host.receive(
        addr,
        &encode_control(2, 3, "JOIN", false, false).unwrap(),
        at + 2,
    )
}

fn remote_bunch(d: &Datagram) -> Option<Bunch> {
    let records = decode_packet(&d.bytes).unwrap().records;
    let [Record::Bunch(b)]: [Record; 1] = records.try_into().ok()? else {
        return None;
    };
    (b.channel > 3).then_some(b)
}

fn remote_outputs(step: &Step) -> Vec<(&Datagram, Bunch)> {
    step.datagrams
        .iter()
        .filter_map(|d| remote_bunch(d).map(|b| (d, b)))
        .collect()
}

fn expect_spawn(b: &Bunch, channel: u16) {
    assert_eq!(
        (b.channel, b.channel_type, b.open, b.close, b.sequence),
        (channel, Some(2), true, false, Some(1))
    );
    assert_eq!(spawn_position(b), (10.0, -20.0, 30.0));
}

fn spawn_position(b: &Bunch) -> (f32, f32, f32) {
    let BunchBody::Data(data) = &b.body else {
        panic!("expected remote spawn payload");
    };
    let mut bits = BitReader::with_bit_len(data, usize::from(b.payload_bits)).unwrap();
    assert_eq!(ObjectRef::read(&mut bits).unwrap().net_index(), Some(200));
    let position = read_vector(&mut bits).unwrap();
    assert_eq!(bits.remaining(), 0);
    position
}

fn ack(host: &mut Host, peer: SocketAddr, id: u16, sent: u16, at: u64) -> Step {
    host.receive(peer, &encode_ack(id, sent).unwrap(), at)
}

#[test]
fn two_peers_receive_distinct_remote_opens_instead_of_a_second_local_bootstrap() {
    let mut h = host();
    let (a, b) = (addr(10), addr(11));
    let a_first = join(&mut h, a, 0);
    assert!(remote_outputs(&a_first).is_empty()); // No self-view.
    let both = join(&mut h, b, 10);
    let remotes = remote_outputs(&both);
    assert_eq!(
        remotes.len(),
        2,
        "each recipient needs one remote pawn open"
    );
    for ((d, bunch), (peer, generation)) in remotes.into_iter().zip([(a, 1), (b, 2)]) {
        assert_eq!((d.to, d.generation), (peer, generation));
        expect_spawn(&bunch, 4);
    }
    assert!(h.tick(13).datagrams.is_empty());
    let repeat = h.receive(b, &encode_control(3, 4, "JOIN", false, false).unwrap(), 14);
    assert!(repeat.events.is_empty() && remote_outputs(&repeat).is_empty());
}

#[test]
fn leave_closes_only_the_observers_old_view_and_rejoin_uses_a_fresh_channel() {
    let mut h = host();
    let (a, b) = (addr(10), addr(11));
    join(&mut h, a, 0);
    let both = join(&mut h, b, 10);
    let remotes = remote_outputs(&both);
    assert_eq!(
        remotes.len(),
        2,
        "each recipient needs one remote pawn open"
    );
    let a_open_id = u16::try_from(remotes[0].0.packet_id).unwrap();
    assert_eq!(remotes[0].0.to, a);
    for (id, sent) in [(3, 1), (4, 3), (5, 5)] {
        assert!(ack(&mut h, a, id, sent, 15).datagrams.is_empty());
    }
    let close = OutBunch::new(0, 1, false, true, true, Vec::new(), 0).unwrap();
    let b_left = h.receive(b, &encode_bunch(3, Some(4), &close).unwrap(), 16);
    assert_eq!(
        b_left.events,
        [HostEvent::Left {
            peer: b,
            generation: 2,
            reason: LeaveReason::Closed
        }]
    );
    assert!(
        remote_outputs(&b_left).is_empty(),
        "must not close a view before its open is ACKed"
    );
    let released = ack(&mut h, a, 6, a_open_id, 17);
    let closed = remote_outputs(&released);
    let [(d, bunch)] = closed.as_slice() else {
        panic!("expected one close for the admitted observer");
    };
    assert_eq!(
        (
            d.to,
            d.generation,
            bunch.channel,
            bunch.open,
            bunch.close,
            bunch.sequence,
            bunch.payload_bits
        ),
        (a, 1, 4, false, true, Some(2), 0)
    );
    assert!(h.is_current(a, 1) && !h.is_current(b, 2));

    let rejoined = join(&mut h, b, 20);
    let remotes = remote_outputs(&rejoined);
    assert_eq!(remotes.len(), 2);
    for ((d, bunch), (peer, generation, channel)) in remotes.into_iter().zip([(a, 1, 5), (b, 3, 4)])
    {
        assert_eq!((d.to, d.generation), (peer, generation));
        expect_spawn(&bunch, channel);
    }
    assert!(
        h.peer(a)
            .unwrap()
            .connection()
            .channel(3)
            .unwrap()
            .open_acked()
    );
    assert_eq!(h.peer(a).unwrap().hello_replies(), 1);
    assert!(h.tick(23).datagrams.is_empty());
}

fn ack_before_views(h: &mut Host, peer: SocketAddr, at: u64) {
    for (id, packet) in [(3, 1), (4, 3), (5, 5)] {
        assert!(ack(h, peer, id, packet, at).datagrams.is_empty());
    }
}

fn location_update(step: &Step, who: SocketAddr, sequence: u16, position: (f32, f32, f32)) -> u16 {
    let outputs = remote_outputs(step);
    assert_eq!(
        outputs.len(),
        1,
        "expected one Location update on the ready observer's view"
    );
    assert_eq!(step.datagrams.len(), 1);
    let (datagram, b) = &outputs[0];
    assert_eq!(datagram.to, who);
    assert_eq!(
        (b.channel, b.open, b.close, b.sequence),
        (4, false, false, Some(sequence))
    );
    let BunchBody::Data(data) = &b.body else {
        panic!("expected payload");
    };
    let mut bits = BitReader::with_bit_len(data, usize::from(b.payload_bits)).unwrap();
    assert_eq!(bits.read_int(2), Ok(1)); // Location, not bHidden.
    assert_eq!(read_vector(&mut bits), Ok(position));
    assert_eq!(bits.remaining(), 0);
    u16::try_from(datagram.packet_id).unwrap()
}

#[test]
fn shared_locations_wait_for_each_view_and_coalesce_while_delivery_is_pending() {
    let mut h = host();
    let (a, b) = (addr(10), addr(11));
    join(&mut h, a, 0);
    join(&mut h, b, 10);
    ack_before_views(&mut h, a, 14);
    ack_before_views(&mut h, b, 14);
    assert!(ack(&mut h, b, 6, 6, 15).datagrams.is_empty());
    h.set_pawn_position(b, 2, [40, 0, 0]).unwrap();
    assert!(h.tick(16).datagrams.is_empty()); // B's ACK is not A's ACK.
    h.set_pawn_position(b, 2, [41, -7, 21]).unwrap();
    let first = location_update(&ack(&mut h, a, 6, 6, 17), a, 2, (41.0, -7.0, 21.0));
    h.set_pawn_position(b, 2, [42, 0, 0]).unwrap();
    h.set_pawn_position(b, 2, [43, 1, 2]).unwrap();
    assert!(h.tick(18).datagrams.is_empty()); // Only one update in flight.
    location_update(&ack(&mut h, a, 7, first, 19), a, 3, (43.0, 1.0, 2.0));
    h.set_pawn_position(a, 1, [91, 2, 3]).unwrap();
    location_update(&h.tick(20), b, 2, (91.0, 2.0, 3.0));
    assert!(h.tick(21).datagrams.is_empty());
}

#[test]
fn rejoin_sees_the_stayers_updated_location_and_not_the_departed_generation() {
    let mut h = host();
    let (a, b) = (addr(10), addr(11));
    join(&mut h, a, 0);
    join(&mut h, b, 10);
    h.set_pawn_position(b, 2, [44, 55, 66]).unwrap();
    ack_before_views(&mut h, a, 16);
    location_update(&ack(&mut h, a, 6, 6, 17), a, 2, (44.0, 55.0, 66.0));
    let close = OutBunch::new(0, 1, false, true, true, Vec::new(), 0).unwrap();
    let departed = h.receive(b, &encode_bunch(3, Some(4), &close).unwrap(), 20);
    let closed = remote_outputs(&departed);
    assert_eq!(closed.len(), 1);
    assert_eq!(
        (closed[0].0.to, closed[0].1.channel, closed[0].1.sequence),
        (a, 4, Some(3))
    );
    assert!(closed[0].1.close);
    assert_eq!(
        h.set_pawn_position(b, 2, [9, 9, 9]),
        Err(SharedPawnError::StaleGeneration)
    );
    assert_eq!(
        h.set_pawn_position(a, 1, [i32::MAX, 0, 0]),
        Err(SharedPawnError::PositionOutOfRange)
    );
    h.set_pawn_position(a, 1, [71, 72, 73]).unwrap();
    assert!(h.tick(24).datagrams.is_empty());

    let returned = join(&mut h, b, 25);
    let views = remote_outputs(&returned);
    let [(to_a, a_view), (to_b, b_view)] = views.as_slice() else {
        panic!("expected two fresh observer views");
    };
    assert_eq!((to_a.to, to_a.generation, a_view.channel), (a, 1, 5));
    assert_eq!((to_b.to, to_b.generation, b_view.channel), (b, 3, 4));
    assert!(a_view.open && b_view.open);
    expect_spawn(a_view, 5);
    assert_eq!(spawn_position(b_view), (71.0, 72.0, 73.0));
    assert_eq!(
        h.set_pawn_position(b, 2, [9, 9, 9]),
        Err(SharedPawnError::StaleGeneration)
    );
    assert!(
        h.peer(a)
            .unwrap()
            .connection()
            .channel(3)
            .unwrap()
            .open_acked()
    );
}

#[test]
fn expiry_retires_the_observers_view_without_repeating_the_close() {
    let mut h = host();
    let (a, b) = (addr(10), addr(11));
    join(&mut h, a, 0);
    join(&mut h, b, 10);
    ack_before_views(&mut h, a, 50);
    assert!(ack(&mut h, a, 6, 6, 60).datagrams.is_empty());
    assert!(h.tick(111).datagrams.is_empty());
    let expired = h.tick(112);
    assert_eq!(
        expired.events,
        [HostEvent::Left {
            peer: b,
            generation: 2,
            reason: LeaveReason::TimedOut
        }]
    );
    let out = remote_outputs(&expired);
    assert_eq!(out.len(), 1);
    assert_eq!(
        (
            out[0].0.to,
            out[0].0.generation,
            out[0].1.channel,
            out[0].1.close
        ),
        (a, 1, 4, true)
    );
    assert_eq!(
        h.set_pawn_position(b, 2, [9, 9, 9]),
        Err(SharedPawnError::StaleGeneration)
    );
    assert!(h.tick(113).datagrams.is_empty());
}
