use std::net::SocketAddr;
use std::sync::Arc;

use fury_wire::actor_replicator::{ReplicatedActor, Spawn};
use fury_wire::arena_session::{ArenaError, ArenaPlan, ArenaSession, PendingRpc, SessionActor};
use fury_wire::class_net_cache::{ClassNetCache, NetFieldEntry, NetFieldKind};
use fury_wire::connection::{Connection, Sent};
use fury_wire::host::{Host, HostConfig, HostEvent, Step};
use fury_wire::package_map::ObjectRef;
use fury_wire::rep_value::{NetRole, RepValue, read_enum, read_int, read_vector};
use fury_wire::replication_conditions::RepContext;
use fury_wire::{
    BitReader, Bunch, BunchBody, OutBunch, Record, decode_packet, encode_ack, encode_bunch,
    encode_control,
};

// Synthetic, media-free fixture from the pinned C# ArenaSessionSelfTest.
fn field(handle: u32, name: &str, owner: &str, type_name: &str) -> NetFieldEntry {
    NetFieldEntry {
        handle,
        name: name.into(),
        owner_class: owner.into(),
        kind: NetFieldKind::Property,
        type_name: type_name.into(),
        array_dim: 1,
        reliable: true,
        is_dynamic_array: false,
    }
}

fn fixture(with_rpc: bool) -> Vec<SessionActor> {
    let actor = Arc::new(
        ClassNetCache::new(
            "Actor",
            None,
            vec![
                field(0, "RemoteRole", "Actor", "UByteProperty"),
                field(1, "Role", "Actor", "UByteProperty"),
            ],
        )
        .unwrap(),
    );
    let mut controller_fields = vec![
        field(2, "Pawn", "Controller", "UObjectProperty"),
        field(3, "PlayerReplicationInfo", "Controller", "UObjectProperty"),
    ];
    if with_rpc {
        let mut test_rpc = field(4, "TestUpdate", "Controller", "function");
        test_rpc.kind = NetFieldKind::Function;
        controller_fields.push(test_rpc);
    }
    let controller = Arc::new(
        ClassNetCache::new("Controller", Some(Arc::clone(&actor)), controller_fields).unwrap(),
    );
    let entry = |name: &str, cache: Arc<ClassNetCache>| {
        let mut state = ReplicatedActor::new(
            ObjectRef::from_net_index(100).unwrap(),
            Spawn::Dynamic {
                location: (0.0, 0.0, 0.0),
                rotation: None,
            },
        );
        state.values.insert(
            "RemoteRole".into(),
            RepValue::net_role(NetRole::SimulatedProxy, 4),
        );
        state
            .values
            .insert("Role".into(), RepValue::net_role(NetRole::Authority, 4));
        let context = RepContext {
            net_initial: true,
            net_owner: true,
            net_dirty: true,
            ..RepContext::new(NetRole::Authority, NetRole::SimulatedProxy)
        };
        SessionActor::new(name, cache, state, context)
    };
    let mut pc = entry("PC", controller);
    pc.cross_refs
        .insert("PlayerReplicationInfo".into(), "PRI".into());
    vec![entry("GRI", Arc::clone(&actor)), entry("PRI", actor), pc]
}

fn session() -> ArenaSession {
    ArenaSession::new(Arc::new(ArenaPlan::new(fixture(false), 1).unwrap()))
}

fn one_bunch(bytes: &[u8]) -> Bunch {
    let packet = decode_packet(bytes).unwrap();
    assert_eq!(packet.records.len(), 1);
    let Record::Bunch(bunch) = packet.records.into_iter().next().unwrap() else {
        panic!("expected a bunch packet");
    };
    bunch
}

fn payload(b: &Bunch) -> BitReader<'_> {
    let BunchBody::Data(bytes) = &b.body else {
        panic!("expected actor data");
    };
    BitReader::new(bytes)
}

fn ack(c: &mut Connection, server_id: u16) {
    assert!(
        c.on_ack(server_id, 1).is_empty(),
        "ACKs in this fixture are in order"
    );
}

#[test]
fn a_dangling_cross_ref_is_rejected_before_a_session_can_start() {
    // Stock check 1.
    let mut actors = fixture(false);
    actors[2].cross_refs.insert("Pawn".into(), "Ghost".into());
    assert!(
        matches!(ArenaPlan::new(actors, 1), Err(ArenaError::UnknownTarget { actor, member, target }) if (actor.as_str(), member.as_str(), target.as_str()) == ("PC", "Pawn", "Ghost"))
    );
}

#[test]
fn channels_follow_the_input_dependency_order() {
    // Stock check 2. The channel base is caller-configurable, not a client observation.
    let s = session();
    assert_eq!(
        s.channels().collect::<Vec<_>>(),
        [("GRI", 1), ("PRI", 2), ("PC", 3)]
    );
    assert!(matches!(
        ArenaPlan::new(fixture(false), 0),
        Err(ArenaError::ChannelRange { .. })
    ));
    let high = ArenaSession::new(Arc::new(ArenaPlan::new(fixture(false), 1020).unwrap()));
    assert_eq!(high.channels().last(), Some(("PC", 1022)));
    assert!(matches!(
        ArenaPlan::new(fixture(false), 1021),
        Err(ArenaError::ChannelRange { .. })
    ));
}

#[test]
fn first_pump_opens_three_channels_without_the_unacked_pri_reference() {
    // Stock check 3.
    let mut s = session();
    let mut c = Connection::new();
    let sent = s.pump(&mut c, 0).unwrap();
    assert_eq!(sent.len(), 3);
    for (id, packet) in sent.iter().enumerate() {
        let b = one_bunch(&packet.bytes);
        assert_eq!(packet.packet_id, id as i64);
        assert_eq!(
            (b.channel, b.channel_type, b.open, b.sequence),
            (id as u16 + 1, Some(2), true, Some(1))
        );
    }
    let b = one_bunch(&sent[2].bytes);
    let mut r = payload(&b);
    assert_eq!(ObjectRef::read(&mut r).unwrap().net_index(), Some(100));
    assert_eq!(read_vector(&mut r), Ok((0.0, 0.0, 0.0)));
    for (h, role) in [(0, 1), (1, 3)] {
        assert_eq!(r.read_int(4), Ok(h));
        assert_eq!(read_enum(&mut r, 4), Ok(role));
    }
    assert_eq!(r.pos(), usize::from(b.payload_bits));
    assert!(!s.complete());
}

fn assert_pri_update(packet: &Sent, max: u32) {
    let b = one_bunch(&packet.bytes);
    assert_eq!((b.channel, b.open, b.sequence), (3, false, Some(2)));
    let mut r = payload(&b);
    assert_eq!(r.read_int(max), Ok(3));
    assert_eq!(ObjectRef::read(&mut r).unwrap().channel_index(), Some(2));
    assert_eq!(r.pos(), usize::from(b.payload_bits));
}

#[test]
fn target_open_ack_releases_exactly_one_pc_reference_update() {
    // Stock checks 4–5.
    let mut s = session();
    let mut c = Connection::new();
    s.pump(&mut c, 0).unwrap();
    ack(&mut c, 0);
    assert!(s.pump(&mut c, 1).unwrap().is_empty());
    ack(&mut c, 1);
    let sent = s.pump(&mut c, 2).unwrap();
    assert_eq!(sent.len(), 1);
    assert_eq!(sent[0].packet_id, 3);
    assert_pri_update(&sent[0], 4);
    assert!(s.complete());
    assert!(s.pump(&mut c, 3).unwrap().is_empty());
}

#[test]
fn rpc_waits_for_its_references_and_all_targets() {
    // Synthetic: two actor parameters in declaration order, then a bool.
    let mut actors = fixture(true);
    actors[2].rpc_calls.push(PendingRpc {
        function: "TestUpdate".into(),
        targets: vec!["PRI".into(), "PC".into()],
        literals: vec![RepValue::Bool(false)],
    });
    let mut s = ArenaSession::new(Arc::new(ArenaPlan::new(actors, 1).unwrap()));
    let mut c = Connection::new();
    assert_eq!(s.pump(&mut c, 0).unwrap().len(), 3);
    ack(&mut c, 0);
    ack(&mut c, 1);
    let newly = s.pump(&mut c, 1).unwrap();
    assert_eq!(newly.len(), 1);
    assert_pri_update(&newly[0], 5);
    assert!(!s.complete());
    ack(&mut c, 2);
    let rpc = s.pump(&mut c, 2).unwrap();
    assert_eq!(rpc.len(), 1);
    let b = one_bunch(&rpc[0].bytes);
    assert_eq!((b.channel, b.sequence), (3, Some(3)));
    let mut r = payload(&b);
    assert_eq!(r.read_int(5), Ok(4));
    for channel in [2, 3] {
        assert_eq!(r.read_bit(), Ok(true));
        assert_eq!(
            ObjectRef::read(&mut r).unwrap().channel_index(),
            Some(channel)
        );
    }
    assert_eq!(r.read_bit(), Ok(false));
    assert_eq!(r.pos(), usize::from(b.payload_bits));
    assert!(s.complete());
    assert!(s.pump(&mut c, 3).unwrap().is_empty());
}

#[test]
fn bad_definition_cannot_partly_advance_the_connection() {
    // Synthetic: GRI and PRI are valid, but the PC's supplied property is not.
    let mut actors = fixture(false);
    actors[2]
        .actor
        .values
        .insert("NotAField".into(), RepValue::Int(4));
    let mut s = ArenaSession::new(Arc::new(ArenaPlan::new(actors, 1).unwrap()));
    let mut c = Connection::new();
    for _ in 0..2 {
        assert!(
            matches!(s.pump(&mut c, 0), Err(ArenaError::Replication { actor, .. }) if actor == "PC")
        );
        assert_eq!(c.next_packet_id(), 0);
        assert!(c.channel(1).is_none());
        assert!(!s.complete());
    }
}

fn handshake(host: &mut Host, who: SocketAddr, at: u64) -> Step {
    for (id, text) in [(0, "HELLO"), (1, "LOGIN"), (2, "JOIN")] {
        let b = encode_control(id, id + 1, text, id == 0, false).unwrap();
        let out = host.receive(who, &b, at + u64::from(id));
        assert!(out.datagrams.iter().all(|d| d.to == who));
        if id == 2 {
            return out;
        }
    }
    unreachable!()
}

fn host_ack(host: &mut Host, who: SocketAddr, packet_id: u16, server_id: u16, at: u64) -> Step {
    host.receive(who, &encode_ack(packet_id, server_id).unwrap(), at)
}

#[test]
fn each_host_generation_owns_its_arena_acks_and_rejoin_starts_fresh() {
    // Synthetic host-owned sessions with caller-supplied actor templates, no sockets.
    let plan = Arc::new(ArenaPlan::new(fixture(true), 1).unwrap());
    let mut host = Host::with_arena(&HostConfig::default(), plan).unwrap();
    let a = ([192, 168, 1, 10], 7778).into();
    let b = ([192, 168, 1, 11], 7778).into();
    let a_join = handshake(&mut host, a, 0);
    let b_join = handshake(&mut host, b, 10);
    for (step, who, generation) in [(&a_join, a, 1), (&b_join, b, 2)] {
        assert_eq!(
            step.events,
            [HostEvent::EnteredArena {
                peer: who,
                generation
            }]
        );
        assert_eq!(step.datagrams.len(), 4); // JOIN ACK followed by three opens.
        for (d, channel) in step.datagrams[1..].iter().zip(1..=3) {
            let bunch = one_bunch(&d.bytes);
            assert_eq!(
                (d.to, d.generation, bunch.channel, bunch.open),
                (who, generation, channel, true)
            );
        }
    }
    assert!(
        host.try_fire_arena_rpc(a, 1, "PC", "TestUpdate", &[RepValue::Int(1)], 13)
            .unwrap()
            .datagrams
            .is_empty()
    );
    for id in [1, 3, 5] {
        assert!(
            host_ack(&mut host, a, id + 4, id, 14 + u64::from(id))
                .datagrams
                .is_empty()
        );
    }
    let only_a = host_ack(&mut host, a, 10, 6, 21);
    assert_eq!(only_a.datagrams.len(), 1);
    let d = &only_a.datagrams[0];
    assert_eq!((d.to, d.generation), (a, 1));
    assert_pri_update(
        &Sent {
            packet_id: d.packet_id,
            bytes: d.bytes.clone(),
        },
        5,
    );
    assert!(host.peer(a).unwrap().arena().unwrap().complete());
    assert!(!host.peer(b).unwrap().arena().unwrap().complete());
    assert!(
        !host
            .peer(b)
            .unwrap()
            .connection()
            .channel(2)
            .unwrap()
            .open_acked()
    );
    assert!(host_ack(&mut host, a, 11, 7, 22).datagrams.is_empty());

    let close = OutBunch::new(0, 1, false, true, true, Vec::new(), 0).unwrap();
    host.receive(b, &encode_bunch(3, Some(4), &close).unwrap(), 23);
    assert!(host.peer(b).is_none());
    assert!(!host.is_current(b, 2));
    assert!(host.is_current(a, 1));
    let update = |host: &mut Host, value, at| {
        let out = host
            .try_fire_arena_rpc(a, 1, "PC", "TestUpdate", &[RepValue::Int(value)], at)
            .unwrap();
        assert_eq!(out.datagrams.len(), 1);
        let d = &out.datagrams[0];
        assert_eq!((d.to, d.generation), (a, 1));
        let bunch = one_bunch(&d.bytes);
        let mut r = payload(&bunch);
        assert_eq!((bunch.channel, bunch.open), (3, false));
        assert_eq!(r.read_int(5), Ok(4));
        assert_eq!(r.read_bit(), Ok(true));
        assert_eq!(read_int(&mut r), Ok(value));
        assert_eq!(r.pos(), usize::from(bunch.payload_bits));
        bunch.sequence.unwrap()
    };
    assert_eq!(update(&mut host, 42, 24), 3);
    let b_return = handshake(&mut host, b, 25);
    assert_eq!(
        b_return.events,
        [HostEvent::EnteredArena {
            peer: b,
            generation: 3
        }]
    );
    assert_eq!(b_return.datagrams.len(), b_join.datagrams.len());
    for (new, old) in b_return.datagrams.iter().zip(b_join.datagrams) {
        assert_eq!(new.bytes, old.bytes);
        assert_eq!((new.to, new.generation), (b, 3));
    }
    assert!(!host.peer(b).unwrap().arena().unwrap().complete());
    assert!(
        host.try_fire_arena_rpc(b, 2, "PC", "TestUpdate", &[RepValue::Int(9)], 28)
            .unwrap()
            .datagrams
            .is_empty()
    );
    assert!(host.peer(a).unwrap().in_arena());
    assert_eq!(update(&mut host, 43, 29), 4);
}
