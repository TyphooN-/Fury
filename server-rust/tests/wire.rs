use fury_wire::{
    Bunch, BunchBody, MAX_DATAGRAM_BYTES, Packet, Record, WireError, decode_packet, encode_ack,
    encode_control, encode_keepalive,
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

fn hello_bunch() -> Record {
    Record::Bunch(Bunch {
        channel: 0,
        open: true,
        close: false,
        sequence: Some(1),
        channel_type: Some(1),
        payload_bits: 368,
        body: BunchBody::Control(vec![HELLO_TEXT.to_owned()]),
    })
}

#[test]
fn opening_control_bunch_matches_captured_hello() {
    assert_eq!(
        encode_control(0, 1, HELLO_TEXT, true, false).unwrap(),
        hex(HELLO_HEX),
    );
}

#[test]
fn captured_hello_decodes_to_exact_record() {
    assert_eq!(
        decode_packet(&hex(HELLO_HEX)).unwrap(),
        Packet {
            id: 0,
            records: vec![hello_bunch()],
        },
    );
}

#[test]
fn keepalive_matches_captured_recordless_packet() {
    // wire-format.md §5: captured client keepalive with packet ID 231.
    let bytes = [0xe7, 0x40];
    assert_eq!(encode_keepalive(231).unwrap(), bytes);
    assert_eq!(
        decode_packet(&bytes).unwrap(),
        Packet {
            id: 231,
            records: vec![],
        },
    );
}

#[test]
fn ack_has_no_tail_besides_terminator_and_padding() {
    // Synthetic fixture: 14-bit 7, 1-bit ACK, 14-bit 2, 1-bit terminator.
    let bytes = [0x07, 0x40, 0x01, 0x20];
    assert_eq!(encode_ack(7, 2).unwrap(), bytes);
    assert_eq!(
        decode_packet(&bytes).unwrap(),
        Packet {
            id: 7,
            records: vec![Record::Ack(2)],
        },
    );
}

#[test]
fn mixed_packet_retains_ack_then_bunch_wire_order() {
    // Synthetic: same HELLO bits with a 15-bit ACK record inserted after PacketId.
    let bytes = hex(concat!(
        "004001c0021040e04205000000a98889e90904aa270644aac82a692ae9c9a9070",
        "6a429c9c9aa48aa476646e606c4aa48aa47e626e70620",
    ));
    assert_eq!(
        decode_packet(&bytes).unwrap(),
        Packet {
            id: 0,
            records: vec![Record::Ack(2), hello_bunch()],
        },
    );
}

#[test]
fn decodes_ansi_and_utf16_as_distinct_wire_forms() {
    // Synthetic: signed FString length + NUL, under the same bunch header as HELLO.
    let ansi = hex("0080052080c080000000403a40");
    let utf16 = hex("00800520804041ffffff7f0f3680370040");
    for (bytes, text, payload_bits) in [(ansi, "é", 48), (utf16, "😀", 80)] {
        assert_eq!(
            decode_packet(&bytes).unwrap(),
            Packet {
                id: 0,
                records: vec![Record::Bunch(Bunch {
                    channel: 0,
                    open: true,
                    close: false,
                    sequence: Some(1),
                    channel_type: Some(1),
                    payload_bits,
                    body: BunchBody::Control(vec![text.to_owned()]),
                })],
            },
        );
    }
}

#[test]
fn encoder_enforces_text_and_header_bounds() {
    let fits = "x".repeat(496);
    let packet = encode_control(16383, 1023, &fits, false, true).unwrap();
    assert_eq!(
        decode_packet(&packet).unwrap(),
        Packet {
            id: 16383,
            records: vec![Record::Bunch(Bunch {
                channel: 0,
                open: false,
                close: true,
                sequence: Some(1023),
                channel_type: Some(1),
                payload_bits: 4008,
                body: BunchBody::Control(vec![fits]),
            })],
        },
    );
    assert_eq!(
        encode_control(0, 1, &"x".repeat(497), true, false),
        Err(WireError::ControlTooLong),
    );
    for text in ["é", "a\0b"] {
        assert_eq!(
            encode_control(0, 1, text, true, false),
            Err(WireError::InvalidControlText),
        );
    }
    assert_eq!(
        encode_control(0, 1024, "a", true, false),
        Err(WireError::SequenceOutOfRange)
    );
    assert_eq!(encode_ack(0, 16384), Err(WireError::PacketIdOutOfRange));
    assert_eq!(encode_keepalive(16384), Err(WireError::PacketIdOutOfRange));
}

#[test]
fn channel_ceiling_selects_nine_or_ten_bits() {
    // Synthetic packets with the same five-bit opaque payload. Int(1023)
    // stops after nine bits at 511 but consumes a tenth bit for 512.
    for (channel, bytes) in [(511, "0102fe17800d"), (512, "0102002c001b")] {
        assert_eq!(
            decode_packet(&hex(bytes)).unwrap(),
            Packet {
                id: 513,
                records: vec![Record::Bunch(Bunch {
                    channel,
                    open: false,
                    close: false,
                    sequence: None,
                    channel_type: None,
                    payload_bits: 5,
                    body: BunchBody::Data(vec![22]),
                })],
            },
        );
    }
}

#[test]
fn incomplete_framing_returns_no_partial_records() {
    assert_eq!(decode_packet(&[]), Err(WireError::MissingTerminator));
    assert_eq!(
        decode_packet(&[0xe7, 0x40, 0]),
        Err(WireError::MissingTerminator)
    );
    assert_eq!(decode_packet(&[0, 0xc0]), Err(WireError::UnexpectedEnd));
    let hello = hex(HELLO_HEX);
    assert_eq!(decode_packet(&hello[..20]), Err(WireError::UnexpectedEnd));
    assert_eq!(
        decode_packet(&[0; MAX_DATAGRAM_BYTES + 1]),
        Err(WireError::DatagramTooLong),
    );
}
