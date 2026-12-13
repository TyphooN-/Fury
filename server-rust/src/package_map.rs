//! Object references on the wire, after the C# reference's
//! `Fury.Net/PackageMap.cs` (UE3 `UPackageMapLevel::SerializeObject`,
//! wire-format §4): one form bit, then `Int(1023)` for an actor channel or
//! `Int(2^31)` for a flat net index. Resolving a reference to an object needs
//! the package index space, which is not ported yet.

use std::fmt;

use crate::{BitReader, BitWriter, WireError};

/// `Int()` maximum of a flat net index: a 31-bit field.
pub const NET_INDEX_LIMIT: u32 = 0x8000_0000;
/// `Int()` maximum of an actor-channel index: `MAX_CHANNELS`.
pub const CHANNEL_INDEX_LIMIT: u32 = 1_023;

/// A network object reference as it appears on the wire.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct ObjectRef {
    channel_ref: bool,
    index: u32,
}

impl ObjectRef {
    /// Channel form with index 0, which the save path writes for an object
    /// the package map cannot index.
    pub const NULL: Self = Self {
        channel_ref: true,
        index: 0,
    };

    /// A dynamic actor, by its actor-channel index; index 0 is NULL.
    pub fn from_channel(index: u32) -> Result<Self, WireError> {
        if index >= CHANNEL_INDEX_LIMIT {
            return Err(WireError::ChannelOutOfRange);
        }
        Ok(Self {
            channel_ref: true,
            index,
        })
    }

    /// A class default object, archetype or static actor, by flat net index.
    pub fn from_net_index(index: u32) -> Result<Self, WireError> {
        if index >= NET_INDEX_LIMIT {
            return Err(WireError::NetIndexOutOfRange);
        }
        Ok(Self {
            channel_ref: false,
            index,
        })
    }

    pub fn is_channel_ref(self) -> bool {
        self.channel_ref
    }

    pub fn is_null(self) -> bool {
        self == Self::NULL
    }

    pub fn channel_index(self) -> Option<u32> {
        self.channel_ref.then_some(self.index)
    }

    pub fn net_index(self) -> Option<u32> {
        (!self.channel_ref).then_some(self.index)
    }

    /// The save path of `SerializeObject`.
    pub fn write(self, bits: &mut BitWriter) {
        bits.write_bit(self.channel_ref);
        let max = if self.channel_ref {
            CHANNEL_INDEX_LIMIT
        } else {
            NET_INDEX_LIMIT
        };
        bits.write_int(self.index, max);
    }

    /// The load path of `SerializeObject`. `Int(max)` never yields a value at
    /// or above `max`, so only running out of bits can fail.
    pub fn read(bits: &mut BitReader<'_>) -> Result<Self, WireError> {
        if bits.read_bit()? {
            Self::from_channel(bits.read_int(CHANNEL_INDEX_LIMIT)?)
        } else {
            Self::from_net_index(bits.read_int(NET_INDEX_LIMIT)?)
        }
    }
}

impl fmt::Display for ObjectRef {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match (self.channel_ref, self.index) {
            (true, 0) => f.write_str("NULL"),
            (true, index) => write!(f, "channel #{index}"),
            (false, index) => write!(f, "net index {index}"),
        }
    }
}
