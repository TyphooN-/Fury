use std::net::SocketAddr;

use fury_wire::host::{
    DEFAULT_CHALLENGE, DEFAULT_WELCOME, Datagram, DropReason, Host, HostConfig, HostEvent,
    LeaveReason, Step,
};
use fury_wire::{
    BunchBody, OutBunch, Record, WireError, decode_packet, encode_ack, encode_bunch,
    encode_control, encode_keepalive,
};

// HELLO is the captured client line; LOGIN is a synthetic stand-in.
const HELLO: &str = "HELLO P=1 REVISION=0 MINVER=2327 VER=2797";
const LOGIN: &str = "LOGIN RESPONSE=0 URL=EL1_Mortem?Name=Player";

fn addr(last: u8) -> SocketAddr {
    SocketAddr::from(([192, 168, 1, last], 7778))
}

fn host() -> Host {
    Host::new(&HostConfig::default()).expect("default replies are valid control text")
}

/// A scripted client connection: packet IDs from 0, channel-0 sequences from 1.
struct Client {
    addr: SocketAddr,
    next_id: u16,
    next_sequence: u16,
}

impl Client {
    fn new(last: u8) -> Self {
        Self {
            addr: addr(last),
            next_id: 0,
            next_sequence: 1,
        }
    }

    fn send(&mut self, host: &mut Host, bytes: &[u8], now_ms: u64) -> Step {
        self.next_id += 1;
        host.receive(self.addr, bytes, now_ms)
    }

    fn line(&mut self, host: &mut Host, text: &str, now_ms: u64) -> Step {
        let open = self.next_sequence == 1;
        let bytes = encode_control(self.next_id, self.next_sequence, text, open, false)
            .expect("valid client line");
        self.next_sequence += 1;
        self.send(host, &bytes, now_ms)
    }

    fn close(&mut self, host: &mut Host, now_ms: u64) -> Step {
        let close = OutBunch::new(0, 1, false, true, true, Vec::new(), 0).expect("valid close");
        let bytes = encode_bunch(self.next_id, Some(self.next_sequence), &close)
            .expect("valid close packet");
        self.next_sequence += 1;
        self.send(host, &bytes, now_ms)
    }

    fn ack(&mut self, host: &mut Host, server_id: u16, now_ms: u64) -> Step {
        let bytes = encode_ack(self.next_id, server_id).expect("valid ACK");
        self.send(host, &bytes, now_ms)
    }

    fn keepalive(&mut self, host: &mut Host, now_ms: u64) -> Step {
        let bytes = encode_keepalive(self.next_id).expect("valid keepalive");
        self.send(host, &bytes, now_ms)
    }
}

fn bytes(step: &Step) -> Vec<Vec<u8>> {
    step.datagrams.iter().map(|d| d.bytes.clone()).collect()
}

fn events(steps: &[Step]) -> Vec<HostEvent> {
    steps
        .iter()
        .flat_map(|step| step.events.iter().copied())
        .collect()
}

fn all_to(step: &Step, peer: SocketAddr, generation: u64) -> bool {
    step.datagrams
        .iter()
        .all(|d| d.to == peer && d.generation == generation)
}

fn control_lines(datagram: &Datagram) -> Vec<String> {
    let packet = decode_packet(&datagram.bytes).expect("host datagrams decode");
    packet
        .records
        .into_iter()
        .flat_map(|record| match record {
            Record::Bunch(bunch) => match bunch.body {
                BunchBody::Control(lines) => lines,
                BunchBody::Data(_) => Vec::new(),
            },
            Record::Ack(_) => Vec::new(),
        })
        .collect()
}

fn welcomes(steps: &[Step], peer: SocketAddr) -> usize {
    steps
        .iter()
        .flat_map(|step| &step.datagrams)
        .filter(|d| d.to == peer)
        .flat_map(control_lines)
        .filter(|line| line.starts_with("WELCOME"))
        .count()
}

#[test]
fn handshake_replies_follow_the_reference_order() {
    // Program.cs: ACK a reliable channel-0 packet first, then answer its lines.
    let mut host = host();
    let mut a = Client::new(10);

    let hello = a.line(&mut host, HELLO, 0);
    assert_eq!(
        hello.events,
        [HostEvent::Joined {
            peer: a.addr,
            generation: 1
        }],
    );
    assert!(all_to(&hello, a.addr, 1));
    assert_eq!(
        bytes(&hello),
        [
            encode_ack(0, 0).unwrap(),
            encode_control(1, 1, DEFAULT_CHALLENGE, true, false).unwrap(),
        ],
    );

    // Another HELLO gets another CHALLENGE, which no longer opens channel 0.
    let again = a.line(&mut host, HELLO, 5);
    assert!(again.events.is_empty());
    assert_eq!(
        bytes(&again),
        [
            encode_ack(2, 1).unwrap(),
            encode_control(3, 2, DEFAULT_CHALLENGE, false, false).unwrap(),
        ],
    );

    let login = a.line(&mut host, LOGIN, 10);
    assert_eq!(
        login.events,
        [HostEvent::Welcomed {
            peer: a.addr,
            generation: 1
        }],
    );
    assert_eq!(
        bytes(&login),
        [
            encode_ack(4, 2).unwrap(),
            encode_control(5, 3, DEFAULT_WELCOME, false, false).unwrap(),
        ],
    );

    // A second LOGIN is ACKed but not answered.
    let relogin = a.line(&mut host, LOGIN, 15);
    assert!(relogin.events.is_empty());
    assert_eq!(bytes(&relogin), [encode_ack(6, 3).unwrap()]);

    let join = a.line(&mut host, "JOIN", 20);
    assert_eq!(
        join.events,
        [HostEvent::EnteredArena {
            peer: a.addr,
            generation: 1
        }],
    );
    assert_eq!(bytes(&join), [encode_ack(7, 4).unwrap()]);

    let peer = host.peer(a.addr).expect("A stays admitted");
    assert_eq!(
        (peer.hello_replies(), peer.welcome_sent(), peer.in_arena()),
        (2, true, true),
    );
}

#[test]
fn b_leaves_and_rejoins_as_a_new_generation_while_a_stays_joined() {
    let mut host = host();
    let mut a = Client::new(10);
    let mut b = Client::new(11);
    let mut steps_a = vec![
        a.line(&mut host, HELLO, 0),
        a.line(&mut host, LOGIN, 5),
        a.line(&mut host, "JOIN", 10),
    ];
    let first_b = [
        b.line(&mut host, HELLO, 20),
        b.line(&mut host, LOGIN, 25),
        b.line(&mut host, "JOIN", 30),
    ];
    assert_eq!(
        events(&steps_a),
        [
            HostEvent::Joined {
                peer: a.addr,
                generation: 1
            },
            HostEvent::Welcomed {
                peer: a.addr,
                generation: 1
            },
            HostEvent::EnteredArena {
                peer: a.addr,
                generation: 1
            },
        ],
    );
    assert_eq!(
        events(&first_b),
        [
            HostEvent::Joined {
                peer: b.addr,
                generation: 2
            },
            HostEvent::Welcomed {
                peer: b.addr,
                generation: 2
            },
            HostEvent::EnteredArena {
                peer: b.addr,
                generation: 2
            },
        ],
    );
    assert!(steps_a.iter().all(|step| all_to(step, a.addr, 1)));
    assert!(first_b.iter().all(|step| all_to(step, b.addr, 2)));
    let a_next = host
        .peer(a.addr)
        .map(|peer| peer.connection().next_packet_id());
    assert_eq!(a_next, Some(5));

    // B closes channel 0: the close is ACKed, then B's generation retires.
    let leave = b.close(&mut host, 40);
    assert_eq!(
        leave.events,
        [HostEvent::Left {
            peer: b.addr,
            generation: 2,
            reason: LeaveReason::Closed
        }],
    );
    assert_eq!(bytes(&leave), [encode_ack(5, 3).unwrap()]);
    assert!(all_to(&leave, b.addr, 2));
    assert!(host.peer(b.addr).is_none());
    assert!(!host.is_current(b.addr, 2));

    // B returns from the same endpoint on a fresh generation and connection,
    // so its first replies repeat byte for byte.
    let mut b_again = Client::new(11);
    let second_b = [
        b_again.line(&mut host, HELLO, 50),
        b_again.line(&mut host, LOGIN, 55),
    ];
    assert_eq!(
        events(&second_b),
        [
            HostEvent::Joined {
                peer: b.addr,
                generation: 3
            },
            HostEvent::Welcomed {
                peer: b.addr,
                generation: 3
            },
        ],
    );
    assert!(second_b.iter().all(|step| all_to(step, b.addr, 3)));
    assert_eq!(
        second_b.iter().map(bytes).collect::<Vec<_>>(),
        first_b[..2].iter().map(bytes).collect::<Vec<_>>(),
    );
    assert!(host.is_current(b.addr, 3) && !host.is_current(b.addr, 2));
    let control = host
        .peer(b.addr)
        .and_then(|peer| peer.connection().channel(0))
        .expect("B's new control channel");
    assert_eq!(
        (control.open_packet_id(), control.open_acked()),
        (Some(1), false)
    );

    // A was never addressed meanwhile and kept its state.
    let a_peer = host.peer(a.addr).expect("A stays joined");
    assert_eq!(
        (
            a_peer.generation(),
            a_peer.welcome_sent(),
            a_peer.in_arena()
        ),
        (1, true, true),
    );
    assert_eq!(Some(a_peer.connection().next_packet_id()), a_next);

    // A then acknowledges everything it was sent: nothing is lost or resent.
    for id in 0..5 {
        let step = a.ack(&mut host, id, 60);
        assert!(step.datagrams.is_empty() && step.events.is_empty());
        steps_a.push(step);
    }
    let a_peer = host.peer(a.addr).expect("A stays joined");
    let control = a_peer.connection().channel(0).expect("A's control channel");
    assert_eq!(
        (
            a_peer.connection().out_packets_lost(),
            control.unacked_count(),
            control.open_acked()
        ),
        (0, 0, true),
    );
    assert_eq!(welcomes(&steps_a, a.addr), 1);
    assert_eq!(welcomes(&first_b, b.addr) + welcomes(&second_b, b.addr), 2);
    let admitted: Vec<_> = host
        .peers()
        .iter()
        .map(|peer| (peer.addr(), peer.generation()))
        .collect();
    assert_eq!(admitted, [(a.addr, 1), (b.addr, 3)]);
}

#[test]
fn a_silent_peer_times_out_while_a_talking_peer_stays() {
    let mut host = host();
    let mut a = Client::new(10);
    let mut b = Client::new(11);
    a.line(&mut host, HELLO, 0);
    a.line(&mut host, LOGIN, 0);
    b.line(&mut host, HELLO, 0);
    b.line(&mut host, LOGIN, 0);

    assert!(a.keepalive(&mut host, 30_000).events.is_empty());
    assert!(host.tick(44_999).events.is_empty());
    let expiry = host.tick(45_000);
    assert_eq!(
        expiry.events,
        [HostEvent::Left {
            peer: b.addr,
            generation: 2,
            reason: LeaveReason::TimedOut
        }],
    );
    assert!(all_to(&expiry, a.addr, 1));
    assert!(host.peer(b.addr).is_none());
    assert_eq!(host.peer(a.addr).map(|peer| peer.generation()), Some(1));
}

#[test]
fn a_third_peer_is_dropped_until_a_slot_frees() {
    let mut host = host();
    let mut a = Client::new(10);
    let mut b = Client::new(11);
    a.line(&mut host, HELLO, 0);
    b.line(&mut host, HELLO, 0);

    let mut c = Client::new(12);
    assert_eq!(
        c.line(&mut host, HELLO, 10),
        Step {
            datagrams: Vec::new(),
            events: vec![HostEvent::Dropped {
                peer: c.addr,
                reason: DropReason::Full
            }],
        },
    );
    b.close(&mut host, 20);
    let joined = Client::new(12).line(&mut host, HELLO, 30);
    assert_eq!(
        joined.events,
        [HostEvent::Joined {
            peer: c.addr,
            generation: 3
        }],
    );
    assert!(all_to(&joined, c.addr, 3));
    assert_eq!(host.peers().len(), 2);
}

#[test]
fn stray_and_malformed_datagrams_admit_no_peer() {
    let mut host = host();
    let d = addr(13);
    let not_opening = [
        encode_keepalive(7).unwrap(),
        encode_ack(8, 0).unwrap(),
        encode_control(9, 2, LOGIN, false, false).unwrap(),
    ];
    for datagram in &not_opening {
        assert_eq!(
            host.receive(d, datagram, 0),
            Step {
                datagrams: Vec::new(),
                events: vec![HostEvent::Dropped {
                    peer: d,
                    reason: DropReason::NotOpening
                }],
            },
        );
    }
    assert_eq!(
        host.receive(d, &[], 0).events,
        [HostEvent::Dropped {
            peer: d,
            reason: DropReason::Malformed(WireError::MissingTerminator)
        }],
    );
    assert!(host.peers().is_empty());

    let invalid = HostConfig {
        welcome: "WELCOME \u{e9}".to_owned(),
        ..HostConfig::default()
    };
    assert_eq!(
        Host::new(&invalid).err(),
        Some(WireError::InvalidControlText)
    );
}

#[test]
fn ack_gaps_resend_only_to_their_own_peer() {
    let mut host = host();
    let mut a = Client::new(10);
    let mut b = Client::new(11);
    a.line(&mut host, HELLO, 0);
    b.line(&mut host, HELLO, 0);
    a.line(&mut host, LOGIN, 5);

    // A ACKs the WELCOME packet (3) but never the CHALLENGE packet (1).
    let gap = a.ack(&mut host, 3, 10);
    assert!(gap.events.is_empty());
    assert_eq!(
        gap.datagrams,
        [Datagram {
            to: a.addr,
            generation: 1,
            packet_id: 4,
            bytes: encode_control(4, 1, DEFAULT_CHALLENGE, true, false).unwrap(),
        }],
    );
    assert_eq!(
        host.peer(a.addr)
            .map(|peer| peer.connection().out_packets_lost()),
        Some(3),
    );
    assert_eq!(
        host.peer(b.addr)
            .map(|peer| peer.connection().next_packet_id()),
        Some(2),
    );
}
