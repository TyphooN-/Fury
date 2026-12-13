//! Replicated property values on the wire, after the C# reference's
//! `Fury.Net/ValueSerializer.cs` and `Fury.Net/RepValue.cs` (UE3
//! `UProperty::NetSerializeItem`, wire-format §2.2, plus the compressed vector
//! and rotator of §1). A value carries no handle or element index; the actor
//! replicator writes those. Delegates, interfaces and `FName` values are not
//! serialized here, as in the reference.

use crate::package_map::ObjectRef;
use crate::{BitReader, BitWriter, WireError, decode_fstring};

/// UE3 `appCeilLogTwo`: the bits needed for `arg` distinct values, 0 for 0 or 1.
pub fn ceil_log_two(arg: u32) -> u32 {
    if arg <= 1 {
        0
    } else {
        32 - (arg - 1).leading_zeros()
    }
}

/// The wire width of a byte property backed by an enum with `num_enums`
/// entries, including the script compiler's `_MAX` entry. The `_MAX` value is
/// never sent, so only `num_enums - 1` values need to fit (wire-format §2.2).
pub fn enum_width(num_enums: u32) -> usize {
    ceil_log_two(num_enums.saturating_sub(1)) as usize
}

/// UE3 `ENetRole`. The script compiler appends `ROLE_MAX`, so the wire width
/// comes from the package's `NumEnums()`, not from this list.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum NetRole {
    None = 0,
    SimulatedProxy = 1,
    AutonomousProxy = 2,
    Authority = 3,
}

/// UE3 `Actor.EPhysics`, with the same `_MAX` caveat as [`NetRole`].
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum Physics {
    None = 0,
    Walking = 1,
    Falling = 2,
    Swimming = 3,
    Flying = 4,
    Rotating = 5,
    Projectile = 6,
    Interpolating = 7,
    Spider = 8,
    Ladder = 9,
    RigidBody = 10,
    Unused = 11,
}

/// One replicated value, already resolved to its wire form.
#[derive(Clone, Debug, PartialEq)]
pub enum RepValue {
    /// One inline bit.
    Bool(bool),
    /// A plain byte property: eight bits.
    Byte(u8),
    /// A byte property backed by an enum: [`enum_width`] bits, not a ranged
    /// `Int()`. `num_enums` must come from the package. Bits of `value` above
    /// the width are dropped, as in the reference.
    Enum { value: u8, num_enums: u32 },
    /// Four little-endian bytes.
    Int(i32),
    /// Four little-endian bytes, IEEE-754.
    Float(f32),
    /// Eight little-endian bytes, IEEE-754.
    Double(f64),
    /// A UE3 `FString`.
    String(String),
    /// An object, class or component reference.
    Object(ObjectRef),
    /// `FVector::SerializeCompressed`, truncated to whole units.
    Vector { x: f32, y: f32, z: f32 },
    /// `FRotator::SerializeCompressed`: the low byte of each angle is dropped.
    Rotator { pitch: i32, yaw: i32, roll: i32 },
    /// A struct without a special case: members back to back in declaration
    /// order, with no handles, length or terminator.
    Struct(Vec<RepValue>),
    /// A static-array RPC parameter: every element back to back. A
    /// static-array property instead sends one handle and element byte each.
    StaticArray(Vec<RepValue>),
    /// A dynamic array: this build's `UArrayProperty::NetSerializeItem` is a
    /// stub, so only the handle reaches the wire.
    DynArray,
}

impl RepValue {
    pub fn net_role(role: NetRole, num_enums: u32) -> Self {
        Self::Enum {
            value: role as u8,
            num_enums,
        }
    }

    pub fn physics(physics: Physics, num_enums: u32) -> Self {
        Self::Enum {
            value: physics as u8,
            num_enums,
        }
    }

    /// Write just this value's bits.
    pub fn write(&self, bits: &mut BitWriter) {
        match self {
            Self::Bool(value) => bits.write_bit(*value),
            Self::Byte(value) => bits.write_bits(u32::from(*value), 8),
            Self::Enum { value, num_enums } => {
                bits.write_bits(u32::from(*value), enum_width(*num_enums));
            }
            Self::Int(value) => bits.write_bits(*value as u32, 32),
            Self::Float(value) => bits.write_bits(value.to_bits(), 32),
            Self::Double(value) => {
                let raw = value.to_bits();
                bits.write_bits(raw as u32, 32);
                bits.write_bits((raw >> 32) as u32, 32);
            }
            Self::String(value) => write_fstring(bits, value),
            Self::Object(reference) => reference.write(bits),
            Self::Vector { x, y, z } => write_vector(bits, *x, *y, *z),
            Self::Rotator { pitch, yaw, roll } => write_rotator(bits, *pitch, *yaw, *roll),
            Self::Struct(members) | Self::StaticArray(members) => {
                for member in members {
                    member.write(bits);
                }
            }
            Self::DynArray => {}
        }
    }

    /// The number of bits [`RepValue::write`] produces.
    pub fn bit_len(&self) -> usize {
        let mut bits = BitWriter::new();
        self.write(&mut bits);
        bits.bit_len()
    }
}

/// UE3 `FString`: a signed 32-bit length that counts the trailing NUL, then
/// Latin-1 bytes when every character fits in one, otherwise UTF-16 units
/// with the length negated. An empty string is a zero length alone.
pub fn write_fstring(bits: &mut BitWriter, text: &str) {
    if text.is_empty() {
        bits.write_bits(0, 32);
    } else if text.chars().all(|c| u32::from(c) <= 0xff) {
        bits.write_bits(text.chars().count() as u32 + 1, 32);
        for c in text.chars() {
            bits.write_bits(u32::from(c), 8);
        }
        bits.write_bits(0, 8);
    } else {
        let units: Vec<u16> = text.encode_utf16().collect();
        bits.write_bits((-(units.len() as i64 + 1)) as u32, 32);
        for unit in units {
            bits.write_bits(u32::from(unit), 16);
        }
        bits.write_bits(0, 16);
    }
}

/// `FVector::SerializeCompressed`: an exponent as `Int(20)`, then each
/// component truncated to whole units plus a bias of `2^(exp + 1)` in
/// `Int(2^(exp + 2))`. Components beyond about 2^20 units overflow the field,
/// as in the engine. Non-finite input saturates where the C# cast is
/// platform-defined.
pub fn write_vector(bits: &mut BitWriter, x: f32, y: f32, z: f32) {
    let components = [x as i32, y as i32, z as i32];
    let max_abs = components
        .iter()
        .map(|&c| i64::from(c).abs())
        .max()
        .unwrap_or(0);
    let exp = ceil_log_two((1 + max_abs) as u32).clamp(1, 20) - 1;
    bits.write_int(exp, 20);
    let bias = 1i64 << (exp + 1);
    let max = 1u32 << (exp + 2);
    for component in components {
        bits.write_int((i64::from(component) + bias) as u32, max);
    }
}

/// `FRotator::SerializeCompressed`: per angle, one presence bit and, when the
/// angle's high part is nonzero, the byte `(angle >> 8) as u8`.
pub fn write_rotator(bits: &mut BitWriter, pitch: i32, yaw: i32, roll: i32) {
    for angle in [pitch, yaw, roll] {
        let high = angle >> 8;
        bits.write_bit(high != 0);
        if high != 0 {
            bits.write_bits(u32::from(high as u8), 8);
        }
    }
}

pub fn read_bool(bits: &mut BitReader<'_>) -> Result<bool, WireError> {
    bits.read_bit()
}

pub fn read_byte(bits: &mut BitReader<'_>) -> Result<u8, WireError> {
    Ok(bits.read_bits(8)? as u8)
}

pub fn read_enum(bits: &mut BitReader<'_>, num_enums: u32) -> Result<u32, WireError> {
    bits.read_bits(enum_width(num_enums))
}

pub fn read_int(bits: &mut BitReader<'_>) -> Result<i32, WireError> {
    Ok(bits.read_bits(32)? as i32)
}

pub fn read_float(bits: &mut BitReader<'_>) -> Result<f32, WireError> {
    Ok(f32::from_bits(bits.read_bits(32)?))
}

pub fn read_double(bits: &mut BitReader<'_>) -> Result<f64, WireError> {
    let low = u64::from(bits.read_bits(32)?);
    let high = u64::from(bits.read_bits(32)?);
    Ok(f64::from_bits(low | (high << 32)))
}

/// Read an `FString`. Unlike the reference, the trailing NUL is required and
/// UTF-16 must be well formed; failures return
/// [`WireError::InvalidControlText`].
pub fn read_fstring(bits: &mut BitReader<'_>) -> Result<String, WireError> {
    decode_fstring(bits)
}

pub fn read_object(bits: &mut BitReader<'_>) -> Result<ObjectRef, WireError> {
    ObjectRef::read(bits)
}

pub fn read_vector(bits: &mut BitReader<'_>) -> Result<(f32, f32, f32), WireError> {
    let exp = bits.read_int(20)?;
    let bias = 1i64 << (exp + 1);
    let max = 1u32 << (exp + 2);
    let mut component =
        || -> Result<f32, WireError> { Ok((i64::from(bits.read_int(max)?) - bias) as f32) };
    Ok((component()?, component()?, component()?))
}

pub fn read_rotator(bits: &mut BitReader<'_>) -> Result<(i32, i32, i32), WireError> {
    let mut angle = || -> Result<i32, WireError> {
        Ok(if bits.read_bit()? {
            (bits.read_bits(8)? << 8) as i32
        } else {
            0
        })
    };
    Ok((angle()?, angle()?, angle()?))
}
