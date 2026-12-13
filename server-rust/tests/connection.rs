use fury_wire::connection::{Connection, ResendReason, lift_packet_id};
use fury_wire::{
    Bunch, BunchBody, OutBunch, Packet, Record, WireError, decode_packet, encode_ack, encode_bunch,
    encode_keepalive,
};

// Captured client packet pinned in the stock C# SelfTests.SelfTest (ecfe82a6).
const HELLO_TEXT: &str = "HELLO P=1 REVISION=0 MINVER=2327 VER=2797";
const HELLO_HEX: &str = concat!(
    "0080052080c0850a000000521113d31308544f0c88549155d254d293530f0c485",
    "392935591548fcc8ccc0d885591548fcc4dce0d40",
);

fn hex(s: &str) -> Vec<u8> {
    assert_eq!(s.len() % 2, 0);
    (0..s.len())
        .step_by(2)
        .map(|i| u8::from_str_radix(&s[i..i + 2], 16).expect("literal hex byte"))
        .collect()
}

fn control(text: &str, open: bool) -> OutBunch {
    OutBunch::control(text, open, false).expect("valid control text")
}

fn control_record(text: &str, open: bool, sequence: u16) -> Record {
    Record::Bunch(Bunch {
        channel: 0,
        open,
        close: false,
        sequence: Some(sequence),
        channel_type: Some(1),
        payload_bits: u16::try_from((text.len() + 5) * 8).expect("short control line"),
        body: BunchBody::Control(vec![text.to_owned()]),
    })
}

fn unacked(connection: &Connection, channel: u16) -> Option<usize> {
    connection
        .channel(channel)
        .map(|state| state.unacked_count())
}

#[test]
fn connection_send_path_reproduces_captured_hello() {
    // Stock ReliableSelfTest check 1: the retained send path stays byte-exact.
    let mut connection = Connection::new();
    let sent = connection.send_bunch(control(HELLO_TEXT, true), 0);
    assert_eq!((sent.packet_id, sent.bytes), (0, hex(HELLO_HEX)));
    let channel = connection.channel(0).expect("control channel");
    assert_eq!(
        (
            channel.out_reliable(),
            channel.unacked_count(),
            channel.open_packet_id()
        ),
        (1, 1, Some(0)),
    );
}

#[test]
fn lift_packet_id_matches_stock_make_relative_cases() {
    // Stock check 2, plus the initial reference of -1.
    assert_eq!(lift_packet_id(1, 16_383), 16_385);
    assert_eq!(lift_packet_id(16_383, 16_384), 16_383);
    assert_eq!(lift_packet_id(5, 5), 5);
    assert_eq!(lift_packet_id(0, -1), 0);
}

#[test]
fn gap_ack_resends_under_a_new_id_and_releases_in_order() {
    // The sequence and expectations of stock ReliableSelfTest check 3.
    let mut connection = Connection::new();
    let ids: Vec<i64> = (0..3)
        .map(|i| {
            connection
                .send_bunch(control(&format!("LINE {i}"), i == 0), 0)
                .packet_id
        })
        .collect();
    assert_eq!(ids, [0, 1, 2]);
    assert_eq!(unacked(&connection, 0), Some(3));

    assert!(connection.on_ack(0, 0).is_empty());
    let channel = connection.channel(0).expect("control channel");
    assert_eq!((channel.unacked_count(), channel.open_acked()), (2, true));

    let resent = connection.on_ack(2, 0);
    assert_eq!(connection.out_packets_lost(), 1);
    let summary: Vec<_> = resent
        .iter()
        .map(|r| (r.channel, r.sequence, r.reason, r.sent.packet_id))
        .collect();
    assert_eq!(summary, [(0, 2, ResendReason::Nak, 3)]);
    assert_eq!(
        decode_packet(&resent[0].sent.bytes),
        Ok(Packet {
            id: 3,
            records: vec![control_record("LINE 1", false, 2)],
        }),
    );
    assert_eq!(unacked(&connection, 0), Some(2));

    assert!(connection.on_ack(3, 0).is_empty());
    assert_eq!(unacked(&connection, 0), Some(0));
    assert_eq!(connection.out_ack_packet_id(), 3);
}

#[test]
fn nak_resends_across_the_packet_id_wrap() {
    // Synthetic: walk the ACK reference up to the 14-bit wrap with keepalives.
    let mut connection = Connection::new();
    for _ in 0..16_383 {
        let sent = connection.build_keepalive();
        assert!(
            connection
                .on_ack((sent.packet_id & 0x3fff) as u16, 0)
                .is_empty()
        );
    }
    assert_eq!(
        (connection.next_packet_id(), connection.out_ack_packet_id()),
        (16_383, 16_382),
    );
    let ids: Vec<i64> = (1..=3)
        .map(|i| {
            connection
                .send_bunch(control(&format!("WRAP {i}"), false), 0)
                .packet_id
        })
        .collect();
    assert_eq!(ids, [16_383, 16_384, 16_385]);

    // The peer saw only wire ID 1, which lifts to 16_385.
    let resent = connection.on_ack(1, 0);
    assert_eq!(connection.out_packets_lost(), 2);
    let summary: Vec<_> = resent
        .iter()
        .map(|r| (r.sequence, r.sent.packet_id))
        .collect();
    assert_eq!(summary, [(1, 16_386), (2, 16_387)]);
    assert_eq!(
        decode_packet(&resent[1].sent.bytes),
        Ok(Packet {
            id: 3,
            records: vec![control_record("WRAP 2", false, 2)],
        }),
    );
    assert_eq!(unacked(&connection, 0), Some(3));
    assert!(connection.on_ack(2, 0).is_empty());
    assert_eq!(unacked(&connection, 0), Some(2));
    assert!(connection.on_ack(3, 0).is_empty());
    assert_eq!(unacked(&connection, 0), Some(0));
}

#[test]
fn timed_resend_waits_skips_acked_and_caps_attempts() {
    let mut connection = Connection::new();
    connection.send_bunch(control("ONE", true), 100);
    connection.send_bunch(control("TWO", false), 100);
    assert!(connection.resend_timed_out(50, 0, 8).is_empty()); // clock behind the send
    assert!(connection.on_ack(0, 150).is_empty());
    assert!(connection.resend_timed_out(1_099, 1_000, 2).is_empty());
    let first: Vec<_> = connection
        .resend_timed_out(1_100, 1_000, 2)
        .iter()
        .map(|r| (r.sequence, r.reason, r.sent.packet_id))
        .collect();
    assert_eq!(first, [(2, ResendReason::Timeout, 2)]);
    assert!(connection.resend_timed_out(1_500, 1_000, 2).is_empty());
    assert_eq!(connection.resend_timed_out(2_100, 1_000, 2).len(), 1);
    assert!(connection.resend_timed_out(9_999, 1_000, 2).is_empty());

    // An ACK for the latest copy releases it; the superseded IDs count as lost.
    assert!(connection.on_ack(3, 9_999).is_empty());
    assert_eq!(
        (connection.out_packets_lost(), unacked(&connection, 0)),
        (2, Some(0)),
    );
}

#[test]
fn unreliable_bunch_is_neither_sequenced_nor_retained() {
    let bunch = OutBunch::new(512, 2, false, false, false, vec![22], 5).expect("valid data bunch");
    // The synthetic fixture the wire tests decode: packet 513 on channel 512.
    assert_eq!(encode_bunch(513, None, &bunch), Ok(hex("0102002c001b")));
    let mut connection = Connection::new();
    let sent = connection.send_bunch(bunch, 0);
    assert_eq!(
        decode_packet(&sent.bytes),
        Ok(Packet {
            id: 0,
            records: vec![Record::Bunch(Bunch {
                channel: 512,
                open: false,
                close: false,
                sequence: None,
                channel_type: None,
                payload_bits: 5,
                body: BunchBody::Data(vec![22]),
            })],
        }),
    );
    let channel = connection.channel(512).expect("data channel");
    assert_eq!((channel.out_reliable(), channel.unacked_count()), (0, 0));
    assert_eq!(
        connection.build_ack(2).bytes,
        encode_ack(1, 2).expect("valid ACK")
    );
    assert_eq!(
        connection.build_keepalive().bytes,
        encode_keepalive(2).expect("valid keepalive"),
    );
}

#[test]
fn invalid_bunches_are_refused_at_construction_and_encoding() {
    let refused = [
        (
            OutBunch::new(1_023, 2, true, false, true, vec![], 0),
            WireError::ChannelOutOfRange,
        ),
        (
            OutBunch::new(1, 8, true, false, true, vec![], 0),
            WireError::ChannelTypeOutOfRange,
        ),
        (
            OutBunch::new(1, 2, false, false, false, vec![0; 502], 4_016),
            WireError::PayloadTooLong,
        ),
        (
            OutBunch::new(1, 2, false, false, false, vec![0x20], 5),
            WireError::InvalidPayload,
        ),
        (
            OutBunch::new(1, 2, false, false, false, vec![0, 0], 5),
            WireError::InvalidPayload,
        ),
    ];
    for (result, error) in refused {
        assert_eq!(result, Err(error));
    }
    let unreliable = OutBunch::new(1, 2, false, false, false, vec![0x16], 5).expect("valid");
    let reliable = OutBunch::new(1, 2, true, false, true, vec![], 0).expect("valid");
    assert_eq!(
        encode_bunch(0, Some(1), &unreliable),
        Err(WireError::SequenceMismatch),
    );
    assert_eq!(
        encode_bunch(0, None, &reliable),
        Err(WireError::SequenceMismatch)
    );
    assert_eq!(
        encode_bunch(0, Some(1_024), &reliable),
        Err(WireError::SequenceOutOfRange),
    );
    assert_eq!(
        encode_bunch(16_384, Some(1), &reliable),
        Err(WireError::PacketIdOutOfRange),
    );
}
