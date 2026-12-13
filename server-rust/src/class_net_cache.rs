//! The replication handle space of one class, after the C# reference's
//! `Fury.Packages/ClassNetCache.cs` (UE3 `FClassNetCache`, wire-format §2.1).
//! Each class owns the handles from its `fields_base`, its parent's
//! `max_index`, up to its own `max_index`, so the chain lays every class's
//! fields end to end, root first. Building caches from script packages is not
//! ported yet; callers supply the fields.

use std::fmt;
use std::sync::Arc;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum NetFieldKind {
    Property,
    Function,
}

/// One entry in a class's handle space (UE3 `FFieldNetCache`). The handle
/// precedes each replicated value on the wire as `Int(max_index)`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct NetFieldEntry {
    pub handle: u32,
    pub name: String,
    pub owner_class: String,
    pub kind: NetFieldKind,
    /// The property class, such as `UIntProperty`, or `function`.
    pub type_name: String,
    /// Static-array dimension. Above 1, a one-byte element index precedes
    /// the value.
    pub array_dim: u32,
    /// Property: `CPF_Net`. Function: `FUNC_NetReliable`.
    pub reliable: bool,
    /// In this build a dynamic array puts its handle and zero value bits on
    /// the wire (wire-format §2.2).
    pub is_dynamic_array: bool,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum CacheError {
    /// A field's handle is not the class's `fields_base` plus its position.
    HandleMismatch {
        position: usize,
        expected: u32,
        found: u32,
    },
    /// The handle space would not fit a 32-bit `Int()` maximum.
    TooManyFields,
}

impl fmt::Display for CacheError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::HandleMismatch {
                position,
                expected,
                found,
            } => write!(
                f,
                "field {position} has handle {found}, expected {expected}"
            ),
            Self::TooManyFields => f.write_str("class handle space exceeds 32 bits"),
        }
    }
}

impl std::error::Error for CacheError {}

#[derive(Debug)]
pub struct ClassNetCache {
    class_name: String,
    parent: Option<Arc<ClassNetCache>>,
    fields_base: u32,
    max_index: u32,
    fields: Vec<NetFieldEntry>,
}

impl ClassNetCache {
    /// Build a class's cache on top of its parent's. The C# reference only
    /// documents that each handle is `fields_base` plus the field's position;
    /// this constructor enforces it.
    pub fn new(
        class_name: impl Into<String>,
        parent: Option<Arc<ClassNetCache>>,
        fields: Vec<NetFieldEntry>,
    ) -> Result<Self, CacheError> {
        let fields_base = parent.as_deref().map_or(0, ClassNetCache::max_index);
        let max_index = u32::try_from(fields.len())
            .ok()
            .and_then(|count| fields_base.checked_add(count))
            .ok_or(CacheError::TooManyFields)?;
        for (position, field) in fields.iter().enumerate() {
            let expected = fields_base + position as u32;
            if field.handle != expected {
                return Err(CacheError::HandleMismatch {
                    position,
                    expected,
                    found: field.handle,
                });
            }
        }
        Ok(Self {
            class_name: class_name.into(),
            parent,
            fields_base,
            max_index,
            fields,
        })
    }

    pub fn class_name(&self) -> &str {
        &self.class_name
    }

    pub fn parent(&self) -> Option<&ClassNetCache> {
        self.parent.as_deref()
    }

    /// The first handle this class owns.
    pub fn fields_base(&self) -> u32 {
        self.fields_base
    }

    /// This class's own fields, in handle order.
    pub fn fields(&self) -> &[NetFieldEntry] {
        &self.fields
    }

    /// UE3 `GetMaxIndex()`: the `Int()` maximum for this class's handles.
    pub fn max_index(&self) -> u32 {
        self.max_index
    }

    /// UE3 `GetFromIndex(handle)`: walk up to the class that owns the handle.
    pub fn get_from_index(&self, handle: u32) -> Option<&NetFieldEntry> {
        let mut cache = self;
        while handle < cache.fields_base {
            cache = cache.parent.as_deref()?;
        }
        cache.fields.get((handle - cache.fields_base) as usize)
    }

    /// The chain from the root class down to this one.
    pub fn chain(&self) -> Vec<&ClassNetCache> {
        let mut chain = Vec::new();
        let mut next = Some(self);
        while let Some(cache) = next {
            chain.push(cache);
            next = cache.parent.as_deref();
        }
        chain.reverse();
        chain
    }

    /// Every field in handle order, root class first.
    pub fn all_fields(&self) -> impl Iterator<Item = &NetFieldEntry> {
        self.chain()
            .into_iter()
            .flat_map(|cache| cache.fields.iter())
    }
}
