use fury_wire::package_map::{CHANNEL_INDEX_LIMIT, NET_INDEX_LIMIT, ObjectRef};
use fury_wire::{BitReader, BitWriter, WireError};

// Ports of the codec checks in the stock C# SelfTests.PackageMapSelfTest
// (ecfe82a6). Its shipped-package index pin needs the client's script
// packages and is not ported here.

fn encode(reference: ObjectRef) -> (usize, Vec<u8>) {
    let mut bits = BitWriter::new();
    reference.write(&mut bits);
    (bits.bit_len(), bits.into_bytes())
}

fn round_trip(reference: ObjectRef) -> (ObjectRef, usize) {
    let (_, bytes) = encode(reference);
    let mut bits = BitReader::new(&bytes);
    let back = ObjectRef::read(&mut bits).expect("complete reference");
    (back, bits.pos())
}

#[test]
fn null_is_the_eleven_bit_channel_zero_form() {
    // Stock check 1: bit 1, then Int(0, 1023) as ten zero bits.
    assert_eq!(encode(ObjectRef::NULL), (11, vec![0x01, 0x00]));
    let (back, read) = round_trip(ObjectRef::NULL);
    assert!(back.is_null() && back.is_channel_ref());
    assert_eq!(read, 11);
    assert_eq!(back.to_string(), "NULL");
}

#[test]
fn channel_two_sets_the_third_bit() {
    // Stock check 2.
    let two = ObjectRef::from_channel(2).expect("in range");
    assert_eq!(encode(two), (11, vec![0x05, 0x00]));
    assert_eq!(two.to_string(), "channel #2");
}

#[test]
fn channel_refs_round_trip_across_the_range() {
    // Stock check 3. Int(1023) stops after nine bits at 511 and uses ten
    // bits for 512, so the encoded length varies.
    for (index, bits) in [(0, 11), (1, 11), (2, 11), (511, 10), (512, 11), (1_022, 11)] {
        let reference = ObjectRef::from_channel(index).expect("in range");
        assert_eq!(encode(reference).0, bits, "channel #{index}");
        let (back, read) = round_trip(reference);
        assert_eq!((back, read), (reference, bits));
        assert_eq!(
            (back.channel_index(), back.net_index()),
            (Some(index), None)
        );
        assert_eq!(back.is_null(), index == 0);
    }
}

#[test]
fn net_index_refs_take_thirty_two_bits() {
    // Stock check 4: bit 0, then Int(x, 2^31) as 31 bits.
    assert_eq!(
        encode(ObjectRef::from_net_index(0).expect("in range")).0,
        32
    );
    for index in [0, 1, 42, 1_234_567, 0x3fff_ffff, 0x7fff_ffff] {
        let reference = ObjectRef::from_net_index(index).expect("in range");
        let (back, read) = round_trip(reference);
        assert_eq!(
            (
                back.net_index(),
                back.channel_index(),
                back.is_channel_ref(),
                read
            ),
            (Some(index), None, false, 32),
        );
    }
    let top = ObjectRef::from_net_index(0x7fff_ffff).expect("in range");
    assert_eq!(encode(top).1, [0xfe, 0xff, 0xff, 0xff]);
    assert_eq!(top.to_string(), "net index 2147483647");
}

#[test]
fn out_of_range_and_truncated_refs_are_refused() {
    // Stock check 5, plus a reference cut short.
    assert_eq!(
        ObjectRef::from_channel(CHANNEL_INDEX_LIMIT),
        Err(WireError::ChannelOutOfRange),
    );
    assert_eq!(
        ObjectRef::from_net_index(NET_INDEX_LIMIT),
        Err(WireError::NetIndexOutOfRange),
    );
    let (_, bytes) = encode(ObjectRef::from_net_index(42).expect("in range"));
    let mut short = BitReader::new(&bytes[..3]);
    assert_eq!(ObjectRef::read(&mut short), Err(WireError::UnexpectedEnd));
    assert_eq!(
        ObjectRef::read(&mut BitReader::new(&[])),
        Err(WireError::UnexpectedEnd),
    );
}

#[test]
fn bit_io_round_trips_ranged_ints_and_appends() {
    // Synthetic: the public reader and writer behind the reference codec.
    let mut bits = BitWriter::new();
    bits.write_int(16_383, 16_384);
    bits.write_bits(0xa5, 8);
    bits.write_int(0, 1);
    let mut tail = BitWriter::new();
    tail.write_bit(true);
    tail.write_int(5, 8);
    bits.append(&tail);
    // 14 + 8 bits, nothing for Int(0, 1), then 1 + 3 appended bits.
    assert_eq!(bits.bit_len(), 26);
    let bytes = bits.clone().into_bytes();
    assert_eq!(bytes.as_slice(), bits.as_bytes());
    let mut reader = BitReader::new(&bytes);
    assert_eq!(reader.read_int(16_384), Ok(16_383));
    assert_eq!(reader.read_bits(8), Ok(0xa5));
    assert_eq!(reader.read_int(1), Ok(0));
    assert_eq!((reader.read_bit(), reader.read_int(8)), (Ok(true), Ok(5)));
    assert_eq!((reader.pos(), reader.remaining()), (26, 6));
}
