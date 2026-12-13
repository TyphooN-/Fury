//! Caller-supplied metadata for the offline shared-pawn view. An object
//! index or replication handle is never inferred from a client packet.

use std::{fmt, sync::Arc};

use crate::class_net_cache::{ClassNetCache, NetFieldKind};
use crate::package_map::ObjectRef;
use crate::rep_value::write_vector;
use crate::{BitWriter, OutBunch, WireError};

const ACTOR_CHANNEL_TYPE: u8 = 2;

/// Integral location in the representable compressed-vector range.
pub type PawnPosition = [i32; 3];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SharedPawnError {
    NotAnArchetypeIndex,
    PositionOutOfRange,
    MissingLocation,
    NotConfigured,
    StaleGeneration,
}

impl fmt::Display for SharedPawnError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Self::NotAnArchetypeIndex => "a shared pawn needs a flat archetype index",
            Self::PositionOutOfRange => "pawn position does not fit a compressed vector",
            Self::MissingLocation => "a shared pawn needs one scalar Actor.Location property",
            Self::NotConfigured => "shared pawn views are disabled on this host",
            Self::StaleGeneration => {
                "that endpoint and generation do not own an active shared pawn"
            }
        })
    }
}

impl std::error::Error for SharedPawnError {}

/// Immutable metadata for a non-owning view of another player's pawn.
/// The first offline slice uses only its spawn and `Actor.Location`; it
/// does not infer appearance, possession or package metadata.
#[derive(Debug)]
pub struct SharedPawnPlan {
    cache: Arc<ClassNetCache>,
    location_handle: u32,
    archetype: ObjectRef,
    spawn_at: PawnPosition,
}

impl SharedPawnPlan {
    pub fn new(
        cache: Arc<ClassNetCache>,
        archetype: ObjectRef,
        spawn_at: PawnPosition,
    ) -> Result<Self, SharedPawnError> {
        if archetype.net_index().is_none() {
            return Err(SharedPawnError::NotAnArchetypeIndex);
        }
        validate_position(spawn_at)?;
        let location_handle = {
            let mut location = cache.all_fields().filter(|f| f.name == "Location");
            let Some(field) = location.next().filter(|f| {
                f.owner_class == "Actor"
                    && f.kind == NetFieldKind::Property
                    && f.type_name == "UStructProperty"
                    && f.array_dim == 1
                    && !f.is_dynamic_array
            }) else {
                return Err(SharedPawnError::MissingLocation);
            };
            if location.next().is_some() {
                return Err(SharedPawnError::MissingLocation);
            }
            field.handle
        };
        Ok(Self {
            cache,
            location_handle,
            archetype,
            spawn_at,
        })
    }

    pub fn cache(&self) -> &ClassNetCache {
        &self.cache
    }

    pub fn archetype(&self) -> ObjectRef {
        self.archetype
    }

    pub fn spawn_at(&self) -> PawnPosition {
        self.spawn_at
    }

    pub(crate) fn open_bunch(
        &self,
        channel: u16,
        position: PawnPosition,
    ) -> Result<OutBunch, WireError> {
        let mut bits = BitWriter::new();
        self.archetype.write(&mut bits);
        // This slice requires an archetype with no initial-rotation bitstream.
        position_bunch(channel, true, bits, position)
    }

    pub(crate) fn location_bunch(
        &self,
        channel: u16,
        position: PawnPosition,
    ) -> Result<OutBunch, WireError> {
        let mut bits = BitWriter::new();
        bits.write_int(self.location_handle, self.cache.max_index());
        position_bunch(channel, false, bits, position)
    }

    pub(crate) fn close_bunch(channel: u16) -> Result<OutBunch, WireError> {
        OutBunch::new(
            channel,
            ACTOR_CHANNEL_TYPE,
            false,
            true,
            true,
            Vec::new(),
            0,
        )
    }
}

// The position comes from the host's validated roster, not the packet decoder.
fn position_bunch(
    channel: u16,
    open: bool,
    mut bits: BitWriter,
    position: PawnPosition,
) -> Result<OutBunch, WireError> {
    let [x, y, z] = position.map(|c| c as f32);
    write_vector(&mut bits, x, y, z);
    let len = bits.bit_len() as u16;
    OutBunch::new(
        channel,
        ACTOR_CHANNEL_TYPE,
        open,
        false,
        true,
        bits.into_bytes(),
        len,
    )
}

pub(crate) fn validate_position(position: PawnPosition) -> Result<(), SharedPawnError> {
    if position
        .into_iter()
        .all(|c| (-(1 << 20)..(1 << 20)).contains(&c))
    {
        Ok(())
    } else {
        Err(SharedPawnError::PositionOutOfRange)
    }
}
