//! Offline wire framing for Fury client build 35256. See the repository's
//! `research/phase3/re/wire-format.md` §§4–6 for the reference format.
#![forbid(unsafe_code)]

use std::fmt;

pub mod actor_replicator;
pub mod arena_session;
pub mod class_net_cache;
pub mod connection;
pub mod host;
pub mod movement_rpc;
pub mod package_map;
pub mod package_negotiation;
pub mod rep_value;
pub mod replication_conditions;
pub mod shared_arena;

pub const MAX_DATAGRAM_BYTES: usize = 512;
const PACKET_ID_LIMIT: u16 = 16_384;
const PACKET_ID_BITS: usize = 14;
const CHANNEL_LIMIT: u16 = 1_023;
const SEQUENCE_LIMIT: u16 = 1_024;
const CHANNEL_TYPE_LIMIT: u16 = 8;
const BUNCH_DATA_LIMIT: u16 = 4_096;
const OUTBOUND_PAYLOAD_BITS: usize = MAX_DATAGRAM_BYTES * 8 - 81;
const STRING_OVERHEAD: usize = 5; // four length bytes plus a NUL
const CONTROL_CHANNEL_TYPE: u8 = 1;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WireError {
    DatagramTooLong,
    MissingTerminator,
    UnexpectedEnd,
    InvalidControlText,
    ControlTooLong,
    PacketIdOutOfRange,
    SequenceOutOfRange,
    ChannelOutOfRange,
    ChannelTypeOutOfRange,
    PayloadTooLong,
    InvalidPayload,
    SequenceMismatch,
    NetIndexOutOfRange,
}

impl fmt::Display for WireError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Self::DatagramTooLong => "datagram exceeds the Fury packet limit",
            Self::MissingTerminator => "missing packet terminator after the packet ID",
            Self::UnexpectedEnd => "record or string exceeds its enclosing bit boundary",
            Self::InvalidControlText => "invalid control-string encoding",
            Self::ControlTooLong => "control string exceeds the outgoing bunch limit",
            Self::PacketIdOutOfRange => "packet ID does not fit the wire field",
            Self::SequenceOutOfRange => "reliable sequence does not fit the wire field",
            Self::ChannelOutOfRange => "channel index does not fit the wire field",
            Self::ChannelTypeOutOfRange => "channel type does not fit the wire field",
            Self::PayloadTooLong => "bunch payload exceeds the outgoing bunch limit",
            Self::InvalidPayload => "payload bytes do not match the declared bit length",
            Self::SequenceMismatch => "reliable flag and sequence disagree",
            Self::NetIndexOutOfRange => "net index does not fit the 31-bit wire field",
        })
    }
}

impl std::error::Error for WireError {}

#[derive(Debug, PartialEq, Eq)]
pub struct Packet {
    pub id: u16,
    pub records: Vec<Record>,
}

#[derive(Debug, PartialEq, Eq)]
pub enum Record {
    Ack(u16),
    Bunch(Bunch),
}

#[derive(Debug, PartialEq, Eq)]
pub struct Bunch {
    pub channel: u16,
    pub open: bool,
    pub close: bool,
    pub sequence: Option<u16>,
    pub channel_type: Option<u8>,
    pub payload_bits: u16,
    pub body: BunchBody,
}

#[derive(Debug, PartialEq, Eq)]
pub enum BunchBody {
    Control(Vec<String>),
    /// Opaque non-control payload, packed LSB first with zeroed unused high bits.
    Data(Vec<u8>),
}

/// Decode a complete datagram, keeping records in wire order. A malformed
/// packet returns no partial records. The last byte may have bit padding, but
/// whole extra zero bytes after the terminator are not admitted.
pub fn decode_packet(datagram: &[u8]) -> Result<Packet, WireError> {
    if datagram.len() > MAX_DATAGRAM_BYTES {
        return Err(WireError::DatagramTooLong);
    }
    let (&last, prefix) = datagram
        .split_last()
        .filter(|(byte, _)| **byte != 0)
        .ok_or(WireError::MissingTerminator)?;
    let end = prefix.len() * 8 + (7 - last.leading_zeros() as usize);
    if end < PACKET_ID_BITS {
        return Err(WireError::MissingTerminator);
    }

    let mut bits = BitReader {
        datagram,
        pos: 0,
        end,
    };
    let id = bits.ranged(PACKET_ID_LIMIT)?;
    let mut records = Vec::new();
    while bits.remaining() != 0 {
        records.push(if bits.read_bit()? {
            Record::Ack(bits.ranged(PACKET_ID_LIMIT)?)
        } else {
            Record::Bunch(decode_bunch(&mut bits)?)
        });
    }
    Ok(Packet { id, records })
}

fn decode_bunch(bits: &mut BitReader<'_>) -> Result<Bunch, WireError> {
    let (open, close) = if bits.read_bit()? {
        (bits.read_bit()?, bits.read_bit()?)
    } else {
        (false, false)
    };
    let reliable = bits.read_bit()?;
    let channel = bits.ranged(CHANNEL_LIMIT)?;
    let sequence = if reliable {
        Some(bits.ranged(SEQUENCE_LIMIT)?)
    } else {
        None
    };
    let channel_type = if reliable || open {
        Some(bits.ranged(CHANNEL_TYPE_LIMIT)? as u8)
    } else {
        None
    };
    let payload_bits = bits.ranged(BUNCH_DATA_LIMIT)?;
    let mut payload = bits.take(usize::from(payload_bits))?;
    let body = if channel == 0 {
        if payload_bits & 7 != 0 {
            return Err(WireError::InvalidControlText);
        }
        let mut lines = Vec::new();
        while payload.remaining() != 0 {
            lines.push(decode_fstring(&mut payload)?);
        }
        BunchBody::Control(lines)
    } else {
        let mut bytes = Vec::with_capacity(payload.remaining().div_ceil(8));
        while payload.remaining() != 0 {
            bytes.push(payload.read_bits(payload.remaining().min(8))? as u8);
        }
        BunchBody::Data(bytes)
    };
    Ok(Bunch {
        channel,
        open,
        close,
        sequence,
        channel_type,
        payload_bits,
        body,
    })
}

fn decode_fstring(bits: &mut BitReader<'_>) -> Result<String, WireError> {
    let len = bits.read_bits(32)? as i32;
    if len == 0 {
        return Ok(String::new());
    }
    let units = usize::try_from(len.unsigned_abs()).map_err(|_| WireError::UnexpectedEnd)?;
    let unit_bits = if len < 0 { 16 } else { 8 };
    if units > bits.remaining() / unit_bits {
        return Err(WireError::UnexpectedEnd);
    }

    if len < 0 {
        let mut wide = Vec::with_capacity(units);
        for _ in 0..units {
            wide.push(bits.read_bits(16)? as u16);
        }
        if wide.last() != Some(&0) {
            return Err(WireError::InvalidControlText);
        }
        while wide.last() == Some(&0) {
            wide.pop();
        }
        return String::from_utf16(&wide).map_err(|_| WireError::InvalidControlText);
    }

    let mut text = String::with_capacity(units);
    let mut at_nul = false;
    for _ in 1..units {
        let byte = bits.read_bits(8)? as u8;
        if byte == 0 {
            at_nul = true;
        } else if !at_nul {
            text.push(char::from(byte));
        }
    }
    if bits.read_bits(8)? != 0 {
        return Err(WireError::InvalidControlText);
    }
    Ok(text)
}

/// One validated outgoing bunch. The payload is packed LSB first, and the
/// unused high bits of its final byte are zero.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct OutBunch {
    channel: u16,
    channel_type: u8,
    open: bool,
    close: bool,
    reliable: bool,
    payload: Vec<u8>,
    payload_bits: u16,
}

impl OutBunch {
    /// Validate a bunch against the outgoing header and payload limits.
    pub fn new(
        channel: u16,
        channel_type: u8,
        open: bool,
        close: bool,
        reliable: bool,
        payload: Vec<u8>,
        payload_bits: u16,
    ) -> Result<Self, WireError> {
        if channel >= CHANNEL_LIMIT {
            return Err(WireError::ChannelOutOfRange);
        }
        if u16::from(channel_type) >= CHANNEL_TYPE_LIMIT {
            return Err(WireError::ChannelTypeOutOfRange);
        }
        let bits = usize::from(payload_bits);
        if bits > OUTBOUND_PAYLOAD_BITS {
            return Err(WireError::PayloadTooLong);
        }
        let tail = bits % 8;
        let spare_bits_set = tail != 0 && payload.last().is_some_and(|&last| last >> tail != 0);
        if payload.len() != bits.div_ceil(8) || spare_bits_set {
            return Err(WireError::InvalidPayload);
        }
        Ok(Self {
            channel,
            channel_type,
            open,
            close,
            reliable,
            payload,
            payload_bits,
        })
    }

    /// A reliable channel-zero bunch carrying one ASCII control string.
    pub fn control(text: &str, open: bool, close: bool) -> Result<Self, WireError> {
        if text.len() > OUTBOUND_PAYLOAD_BITS / 8 - STRING_OVERHEAD {
            return Err(WireError::ControlTooLong);
        }
        if !text.is_ascii() || text.as_bytes().contains(&0) {
            return Err(WireError::InvalidControlText);
        }
        let mut payload = Vec::with_capacity(text.len() + STRING_OVERHEAD);
        payload.extend_from_slice(&((text.len() + 1) as u32).to_le_bytes());
        payload.extend_from_slice(text.as_bytes());
        payload.push(0);
        let payload_bits = (payload.len() * 8) as u16;
        Self::new(
            0,
            CONTROL_CHANNEL_TYPE,
            open,
            close,
            true,
            payload,
            payload_bits,
        )
    }

    pub fn channel(&self) -> u16 {
        self.channel
    }

    pub fn channel_type(&self) -> u8 {
        self.channel_type
    }

    pub fn open(&self) -> bool {
        self.open
    }

    pub fn close(&self) -> bool {
        self.close
    }

    pub fn reliable(&self) -> bool {
        self.reliable
    }

    pub fn payload(&self) -> &[u8] {
        &self.payload
    }

    pub fn payload_bits(&self) -> u16 {
        self.payload_bits
    }
}

/// Encode one packet carrying one bunch. A reliable bunch needs a sequence in
/// wire range; an unreliable bunch must not have one.
pub fn encode_bunch(
    id: u16,
    sequence: Option<u16>,
    bunch: &OutBunch,
) -> Result<Vec<u8>, WireError> {
    if id >= PACKET_ID_LIMIT {
        return Err(WireError::PacketIdOutOfRange);
    }
    match (bunch.reliable, sequence) {
        (true, Some(value)) if value >= SEQUENCE_LIMIT => Err(WireError::SequenceOutOfRange),
        (true, Some(_)) | (false, None) => Ok(write_bunch_packet(id, sequence, bunch)),
        _ => Err(WireError::SequenceMismatch),
    }
}

/// Encode one reliable channel-zero bunch containing one ASCII FString.
/// The supplied IDs are already in wire range; the caller owns any wrapping.
pub fn encode_control(
    id: u16,
    sequence: u16,
    text: &str,
    open: bool,
    close: bool,
) -> Result<Vec<u8>, WireError> {
    if sequence >= SEQUENCE_LIMIT {
        return Err(WireError::SequenceOutOfRange);
    }
    encode_bunch(id, Some(sequence), &OutBunch::control(text, open, close)?)
}

/// Encode a packet with only one ACK record.
pub fn encode_ack(id: u16, acked: u16) -> Result<Vec<u8>, WireError> {
    if id >= PACKET_ID_LIMIT || acked >= PACKET_ID_LIMIT {
        return Err(WireError::PacketIdOutOfRange);
    }
    Ok(write_ack_packet(id, acked))
}

/// Encode a recordless packet.
pub fn encode_keepalive(id: u16) -> Result<Vec<u8>, WireError> {
    if id >= PACKET_ID_LIMIT {
        return Err(WireError::PacketIdOutOfRange);
    }
    Ok(write_keepalive_packet(id))
}

// These writers assume every field is already in wire range. The public
// encoders and `connection::Connection` establish that before calling them.
fn write_bunch_packet(id: u16, sequence: Option<u16>, bunch: &OutBunch) -> Vec<u8> {
    let mut bits = BitWriter::new();
    bits.ranged(id, PACKET_ID_LIMIT);
    bits.write_bit(false); // ACK discriminator
    bits.write_bit(bunch.open || bunch.close);
    if bunch.open || bunch.close {
        bits.write_bit(bunch.open);
        bits.write_bit(bunch.close);
    }
    bits.write_bit(bunch.reliable);
    bits.ranged(bunch.channel, CHANNEL_LIMIT);
    if let Some(sequence) = sequence {
        bits.ranged(sequence, SEQUENCE_LIMIT);
    }
    if bunch.reliable || bunch.open {
        bits.ranged(u16::from(bunch.channel_type), CHANNEL_TYPE_LIMIT);
    }
    bits.ranged(bunch.payload_bits, BUNCH_DATA_LIMIT);
    let whole = usize::from(bunch.payload_bits) / 8;
    for &byte in &bunch.payload[..whole] {
        bits.write_bits(u32::from(byte), 8);
    }
    let rest = usize::from(bunch.payload_bits) % 8;
    if rest != 0 {
        bits.write_bits(u32::from(bunch.payload[whole]), rest);
    }
    bits.finish_packet()
}

fn write_ack_packet(id: u16, acked: u16) -> Vec<u8> {
    let mut bits = BitWriter::new();
    bits.ranged(id, PACKET_ID_LIMIT);
    bits.write_bit(true);
    bits.ranged(acked, PACKET_ID_LIMIT);
    bits.finish_packet()
}

fn write_keepalive_packet(id: u16) -> Vec<u8> {
    let mut bits = BitWriter::new();
    bits.ranged(id, PACKET_ID_LIMIT);
    bits.finish_packet()
}

/// LSB-first bit reader with UE3 `FBitReader` order: bit 0 of each byte is
/// read first. Reading past the end returns [`WireError::UnexpectedEnd`].
#[derive(Clone, Debug)]
pub struct BitReader<'a> {
    datagram: &'a [u8],
    pos: usize,
    end: usize,
}

impl<'a> BitReader<'a> {
    /// Read every bit of `bytes`.
    pub fn new(bytes: &'a [u8]) -> Self {
        Self {
            datagram: bytes,
            pos: 0,
            end: bytes.len() * 8,
        }
    }

    /// Read exactly `end` bits from padded storage. No read can use padding
    /// past the declared boundary as part of a value.
    pub fn with_bit_len(bytes: &'a [u8], end: usize) -> Result<Self, WireError> {
        if end.div_ceil(8) > bytes.len() {
            return Err(WireError::UnexpectedEnd);
        }
        Ok(Self {
            datagram: bytes,
            pos: 0,
            end,
        })
    }

    /// Bits consumed so far.
    pub fn pos(&self) -> usize {
        self.pos
    }

    /// Bits left before the end.
    pub fn remaining(&self) -> usize {
        self.end - self.pos
    }

    pub fn read_bit(&mut self) -> Result<bool, WireError> {
        if self.pos == self.end {
            return Err(WireError::UnexpectedEnd);
        }
        let value = self.datagram[self.pos >> 3] & (1 << (self.pos & 7)) != 0;
        self.pos += 1;
        Ok(value)
    }

    /// Read `count` bits, least significant first.
    ///
    /// # Panics
    ///
    /// Panics if `count` exceeds 32.
    pub fn read_bits(&mut self, count: usize) -> Result<u32, WireError> {
        assert!(count <= 32, "read_bits reads at most 32 bits");
        let mut value = 0;
        for shift in 0..count {
            value |= u32::from(self.read_bit()?) << shift;
        }
        Ok(value)
    }

    /// UE3 `ReadInt(max)`: read bits for masks 1, 2, 4, … while the value so
    /// far plus the mask stays below `max`. The bit count depends on the low
    /// bits read, and the result is always below `max` (0 when `max <= 1`).
    pub fn read_int(&mut self, max: u32) -> Result<u32, WireError> {
        let (mut value, mut mask) = (0u64, 1u64);
        while value + mask < u64::from(max) {
            if self.read_bit()? {
                value |= mask;
            }
            mask <<= 1;
        }
        Ok(value as u32)
    }

    // Every framing maximum fits in 16 bits, so the value read does too.
    fn ranged(&mut self, max: u16) -> Result<u16, WireError> {
        Ok(self.read_int(u32::from(max))? as u16)
    }

    fn take(&mut self, count: usize) -> Result<BitReader<'a>, WireError> {
        if count > self.remaining() {
            return Err(WireError::UnexpectedEnd);
        }
        let pos = self.pos;
        self.pos += count;
        Ok(BitReader {
            datagram: self.datagram,
            pos,
            end: self.pos,
        })
    }
}

/// LSB-first bit writer with UE3 `FBitWriter` order, the mirror of
/// [`BitReader`]. Unused high bits of the last byte stay zero.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct BitWriter {
    bytes: Vec<u8>,
    len: usize,
}

impl BitWriter {
    pub fn new() -> Self {
        Self::default()
    }

    /// Bits written so far.
    pub fn bit_len(&self) -> usize {
        self.len
    }

    pub fn as_bytes(&self) -> &[u8] {
        &self.bytes
    }

    pub fn into_bytes(self) -> Vec<u8> {
        self.bytes
    }

    pub fn write_bit(&mut self, value: bool) {
        if self.len & 7 == 0 {
            self.bytes.push(0);
        }
        if value {
            self.bytes[self.len >> 3] |= 1 << (self.len & 7);
        }
        self.len += 1;
    }

    /// Write the low `count` bits of `value`, least significant first.
    ///
    /// # Panics
    ///
    /// Panics if `count` exceeds 32.
    pub fn write_bits(&mut self, value: u32, count: usize) {
        assert!(count <= 32, "write_bits writes at most 32 bits");
        for shift in 0..count {
            self.write_bit(value & (1 << shift) != 0);
        }
    }

    /// UE3 `WriteInt(value, max)`, the mirror of [`BitReader::read_int`].
    /// A `value` at or above `max` is not representable; callers check it.
    pub fn write_int(&mut self, value: u32, max: u32) {
        let (mut so_far, mut mask) = (0u64, 1u64);
        while so_far + mask < u64::from(max) {
            let set = u64::from(value) & mask != 0;
            self.write_bit(set);
            if set {
                so_far |= mask;
            }
            mask <<= 1;
        }
    }

    /// Append every bit of `other`, in order.
    pub fn append(&mut self, other: &BitWriter) {
        for index in 0..other.len {
            self.write_bit(other.bytes[index >> 3] & (1 << (index & 7)) != 0);
        }
    }

    fn ranged(&mut self, value: u16, max: u16) {
        self.write_int(u32::from(value), u32::from(max));
    }

    // Close a packet: the terminator bit, then zero padding to a byte.
    fn finish_packet(mut self) -> Vec<u8> {
        self.write_bit(true);
        self.bytes
    }
}
