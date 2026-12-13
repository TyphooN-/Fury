//! Confirmed client-to-server movement signatures, after the C# reference's
//! `Fury.Packages/MovementRpc.cs`. This only decodes metadata-bound calls;
//! it does not validate or apply movement to a world.

use crate::class_net_cache::{ClassNetCache, NetFieldKind};
use crate::rep_value::{read_byte, read_float, read_int, read_vector};
use crate::{BitReader, Bunch, BunchBody, WireError};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum MovementKind {
    ServerMove,
    DualServerMove,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct MovementRpc {
    pub kind: MovementKind,
    pub timestamp0: Option<f32>,
    pub accel0: Option<(f32, f32, f32)>,
    pub pending_flags: Option<u8>,
    pub view0: Option<i32>,
    pub timestamp: Option<f32>,
    pub accel: Option<(f32, f32, f32)>,
    pub client_location: Option<(f32, f32, f32)>,
    pub new_flags: Option<u8>,
    pub client_roll: Option<u8>,
    pub view: Option<i32>,
}

impl MovementRpc {
    pub fn latest_timestamp(&self) -> Option<f32> {
        self.timestamp.or(self.timestamp0)
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct MovementStream {
    pub calls: Vec<MovementRpc>,
    /// A valid prefix ended before an unrecognized field's body; its layout
    /// is unknown, so the remainder cannot be scanned for more moves.
    pub unsupported_tail: Option<u32>,
}

/// Use the supplied PlayerController cache to decode zero or more calls.
/// Ignore channel 0, opens, closes and a non-movement first handle. Keep a
/// valid prefix on an unsupported tail as the reference does; a truncated
/// known call invalidates the whole stream. Do not read storage padding.
pub fn decode_movement(
    bunch: &Bunch,
    cache: &ClassNetCache,
) -> Result<Option<MovementStream>, WireError> {
    if bunch.channel == 0 || bunch.open || bunch.close {
        return Ok(None);
    }
    let BunchBody::Data(payload) = &bunch.body else {
        return Ok(None);
    };
    let mut reader = BitReader::with_bit_len(payload, usize::from(bunch.payload_bits))?;
    let mut stream = MovementStream {
        calls: Vec::new(),
        unsupported_tail: None,
    };
    while reader.remaining() != 0 {
        let handle = reader.read_int(cache.max_index())?;
        let kind = match cache
            .get_from_index(handle)
            .filter(|f| f.kind == NetFieldKind::Function)
            .map(|f| f.name.as_str())
        {
            Some("ServerMove") => MovementKind::ServerMove,
            Some("DualServerMove") => MovementKind::DualServerMove,
            _ if stream.calls.is_empty() => return Ok(None),
            _ => {
                stream.unsupported_tail = Some(handle);
                break;
            }
        };
        stream.calls.push(read_call(&mut reader, kind)?);
    }
    Ok(Some(stream))
}

fn read_call(bits: &mut BitReader<'_>, kind: MovementKind) -> Result<MovementRpc, WireError> {
    let (timestamp0, accel0, pending_flags, view0) = if kind == MovementKind::DualServerMove {
        (
            present(bits, read_float)?,
            present(bits, read_vector)?,
            present(bits, read_byte)?,
            present(bits, read_int)?,
        )
    } else {
        (None, None, None, None)
    };
    Ok(MovementRpc {
        kind,
        timestamp0,
        accel0,
        pending_flags,
        view0,
        timestamp: present(bits, read_float)?,
        accel: present(bits, read_vector)?,
        client_location: present(bits, read_vector)?,
        new_flags: present(bits, read_byte)?,
        client_roll: present(bits, read_byte)?,
        view: present(bits, read_int)?,
    })
}

fn present<T>(
    bits: &mut BitReader<'_>,
    read: impl FnOnce(&mut BitReader<'_>) -> Result<T, WireError>,
) -> Result<Option<T>, WireError> {
    if bits.read_bit()? {
        read(bits).map(Some)
    } else {
        Ok(None)
    }
}
