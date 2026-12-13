//! Actor-channel opens, property updates and outbound function calls, after
//! `Fury.Packages/ActorReplicator.cs` and wire-format §§1–3, 6. Callers supply
//! the class cache, already-resolved values, and a per-recipient context.
//! This module builds bunches; it assigns no channels or sequences and does
//! not send packets or resolve dynamic references.

use std::collections::{BTreeMap, BTreeSet};
use std::fmt;

use crate::class_net_cache::{ClassNetCache, NetFieldEntry, NetFieldKind};
use crate::package_map::ObjectRef;
use crate::rep_value::{RepValue, write_rotator, write_vector};
use crate::replication_conditions::{ConditionError, RepContext, should_replicate};
use crate::{BitWriter, OUTBOUND_PAYLOAD_BITS, OutBunch, WireError};

const ACTOR_CHANNEL_TYPE: u8 = 2;

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Spawn {
    /// A level actor has no location or rotation after its reference.
    Static,
    /// A dynamic actor sends its location, and a rotation if the archetype
    /// has `bNetInitialRotation`.
    Dynamic {
        location: (f32, f32, f32),
        rotation: Option<(i32, i32, i32)>,
    },
}

#[derive(Clone, Debug, PartialEq)]
pub struct ReplicatedActor {
    /// Net-index reference to a dynamic archetype or a static actor.
    pub archetype: ObjectRef,
    pub spawn: Spawn,
    /// Replicated scalar values by name, with their wire types already chosen.
    pub values: BTreeMap<String, RepValue>,
    /// Replicated static-array values indexed by property name then element.
    pub array_values: BTreeMap<String, BTreeMap<u32, RepValue>>,
}

impl ReplicatedActor {
    pub fn new(archetype: ObjectRef, spawn: Spawn) -> Self {
        Self {
            archetype,
            spawn,
            values: BTreeMap::new(),
            array_values: BTreeMap::new(),
        }
    }
}

/// One handle, optional element index, and value. The serialized item owns
/// its bits, but its diagnostic name and original value borrow their owners.
#[derive(Debug)]
pub struct RepItem<'a> {
    pub handle: u32,
    pub name: &'a str,
    pub element: Option<u8>,
    pub value: &'a RepValue,
    pub bits: BitWriter,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ActorRepError {
    UnknownProperty(String),
    UnknownFunction(String),
    Condition(ConditionError),
    ArrayElementOutOfRange {
        field: String,
        element: u32,
        array_dim: u32,
    },
    ExpectedDynamicArrayMarker(String),
    FieldTooLarge {
        field: String,
        bits: usize,
    },
    Wire(WireError),
}

impl fmt::Display for ActorRepError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::UnknownProperty(name) => write!(f, "unknown replicated property '{name}'"),
            Self::UnknownFunction(name) => write!(f, "unknown replicated function '{name}'"),
            Self::Condition(error) => write!(f, "{error}"),
            Self::ArrayElementOutOfRange {
                field,
                element,
                array_dim,
            } => {
                write!(
                    f,
                    "{field}[{element}] is outside dimension {array_dim} or cannot fit the element byte"
                )
            }
            Self::ExpectedDynamicArrayMarker(name) => write!(
                f,
                "dynamic array '{name}' requires the zero-bit value marker"
            ),
            Self::FieldTooLarge { field, bits } => write!(
                f,
                "property '{field}' needs {bits} bits; the bunch cap is {OUTBOUND_PAYLOAD_BITS}"
            ),
            Self::Wire(error) => write!(f, "{error}"),
        }
    }
}

impl std::error::Error for ActorRepError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        match self {
            Self::Condition(error) => Some(error),
            Self::Wire(error) => Some(error),
            _ => None,
        }
    }
}

impl From<WireError> for ActorRepError {
    fn from(error: WireError) -> Self {
        Self::Wire(error)
    }
}

impl From<ConditionError> for ActorRepError {
    fn from(error: ConditionError) -> Self {
        Self::Condition(error)
    }
}

/// Encode the channel-open record: object reference, then any spawn fields.
pub fn build_open_record(actor: &ReplicatedActor) -> BitWriter {
    let mut bits = BitWriter::new();
    actor.archetype.write(&mut bits);
    if let Spawn::Dynamic {
        location: (x, y, z),
        rotation,
    } = actor.spawn
    {
        write_vector(&mut bits, x, y, z);
        if let Some((pitch, yaw, roll)) = rotation {
            write_rotator(&mut bits, pitch, yaw, roll);
        }
    }
    bits
}

/// Select and serialize the supplied properties in root-to-leaf handle order.
/// Static-array elements are ascending within their handle. Unknown property
/// names are refused even if their values would not be sent.
pub fn build_items<'a>(
    actor: &'a ReplicatedActor,
    cache: &'a ClassNetCache,
    context: &RepContext,
) -> Result<Vec<RepItem<'a>>, ActorRepError> {
    let properties: Vec<_> = cache
        .all_fields()
        .filter(|field| field.kind == NetFieldKind::Property)
        .collect();
    let names: BTreeSet<_> = properties.iter().map(|field| field.name.as_str()).collect();
    for name in actor.values.keys().chain(actor.array_values.keys()) {
        if !names.contains(name.as_str()) {
            return Err(ActorRepError::UnknownProperty(name.clone()));
        }
    }

    let mut items = Vec::new();
    let max = cache.max_index();
    for field in properties {
        if field.array_dim > 1 {
            let Some(elements) = actor.array_values.get(&field.name) else {
                continue;
            };
            if !should_replicate(&field.owner_class, &field.name, context)? {
                continue;
            }
            for (&index, value) in elements {
                let element = u8::try_from(index)
                    .ok()
                    .filter(|_| index < field.array_dim)
                    .ok_or_else(|| ActorRepError::ArrayElementOutOfRange {
                        field: field.name.clone(),
                        element: index,
                        array_dim: field.array_dim,
                    })?;
                items.push(make_item(field, Some(element), value, max)?);
            }
        } else if let Some(value) = actor.values.get(&field.name)
            && should_replicate(&field.owner_class, &field.name, context)?
        {
            items.push(make_item(field, None, value, max)?);
        }
    }
    Ok(items)
}

fn make_item<'a>(
    field: &'a NetFieldEntry,
    element: Option<u8>,
    value: &'a RepValue,
    max: u32,
) -> Result<RepItem<'a>, ActorRepError> {
    if field.is_dynamic_array && !matches!(value, RepValue::DynArray) {
        return Err(ActorRepError::ExpectedDynamicArrayMarker(
            field.name.clone(),
        ));
    }
    let mut bits = BitWriter::new();
    bits.write_int(field.handle, max);
    if let Some(element) = element {
        bits.write_bits(u32::from(element), 8);
    }
    value.write(&mut bits);
    Ok(RepItem {
        handle: field.handle,
        name: &field.name,
        element,
        value,
        bits,
    })
}

/// Build reliable actor bunches; the first always contains the open record.
pub fn build_initial_bunches(
    actor: &ReplicatedActor,
    cache: &ClassNetCache,
    context: &RepContext,
    channel: u16,
) -> Result<Vec<OutBunch>, ActorRepError> {
    let open = build_open_record(actor);
    let items = build_items(actor, cache, context)?;
    pack_bunches(Some(open), &items, channel)
}

/// Build reliable property-only bunches (none when nothing is selected).
pub fn build_update_bunches(
    actor: &ReplicatedActor,
    cache: &ClassNetCache,
    context: &RepContext,
    channel: u16,
) -> Result<Vec<OutBunch>, ActorRepError> {
    let items = build_items(actor, cache, context)?;
    pack_bunches(None, &items, channel)
}

/// Build one outbound RPC. Presence is one bit per non-bool parameter, even
/// for a static array. The function entry supplies the reliability flag.
pub fn build_function_call_bunch(
    function: &str,
    parameters: &[RepValue],
    cache: &ClassNetCache,
    channel: u16,
) -> Result<OutBunch, ActorRepError> {
    let field = cache
        .all_fields()
        .find(|f| f.kind == NetFieldKind::Function && f.name == function)
        .ok_or_else(|| ActorRepError::UnknownFunction(function.to_owned()))?;
    let mut bits = BitWriter::new();
    bits.write_int(field.handle, cache.max_index());
    for param in parameters {
        if !matches!(param, RepValue::Bool(_)) {
            bits.write_bit(true);
        }
        param.write(&mut bits);
    }
    actor_bunch(channel, false, field.reliable, bits)
}

fn pack_bunches(
    open: Option<BitWriter>,
    items: &[RepItem<'_>],
    channel: u16,
) -> Result<Vec<OutBunch>, ActorRepError> {
    if open.is_none() && items.is_empty() {
        return Ok(Vec::new());
    }
    let mut first_open = open.is_some();
    let mut bits = open.unwrap_or_default();
    let mut bunches = Vec::new();
    for item in items {
        let count = item.bits.bit_len();
        if count > OUTBOUND_PAYLOAD_BITS {
            return Err(ActorRepError::FieldTooLarge {
                field: item.name.to_owned(),
                bits: count,
            });
        }
        if bits.bit_len() + count > OUTBOUND_PAYLOAD_BITS {
            bunches.push(actor_bunch(
                channel,
                first_open,
                true,
                std::mem::take(&mut bits),
            )?);
            first_open = false;
        }
        bits.append(&item.bits);
    }
    bunches.push(actor_bunch(channel, first_open, true, bits)?);
    Ok(bunches)
}

fn actor_bunch(
    channel: u16,
    open: bool,
    reliable: bool,
    bits: BitWriter,
) -> Result<OutBunch, ActorRepError> {
    if channel == 0 {
        return Err(WireError::ChannelOutOfRange.into());
    }
    let count = bits.bit_len();
    if count > OUTBOUND_PAYLOAD_BITS {
        return Err(WireError::PayloadTooLong.into());
    }
    Ok(OutBunch::new(
        channel,
        ACTOR_CHANNEL_TYPE,
        open,
        false,
        reliable,
        bits.into_bytes(),
        count as u16,
    )?)
}
