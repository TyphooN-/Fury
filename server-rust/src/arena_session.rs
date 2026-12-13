//! Media-free arena channel orchestration, after the pinned C#
//! `Fury.Packages/ArenaSession.cs`. Only the immutable actor definitions can
//! be shared. A session and the connection it pumps belong to one recipient.

use std::collections::{BTreeMap, BTreeSet};
use std::fmt;
use std::sync::Arc;

use crate::actor_replicator::{
    ActorRepError, ReplicatedActor, build_function_call_bunch, build_initial_bunches,
    build_update_bunches,
};
use crate::class_net_cache::{ClassNetCache, NetFieldKind};
use crate::connection::{Connection, Sent};
use crate::movement_rpc::{MovementStream, decode_movement};
use crate::package_map::ObjectRef;
use crate::rep_value::RepValue;
use crate::replication_conditions::RepContext;
use crate::shared_arena::SharedPawnPlan;
use crate::{Bunch, CHANNEL_LIMIT, WireError};

/// A once-only call on this actor, with target refs followed by literals.
#[derive(Clone, Debug)]
pub struct PendingRpc {
    pub function: String,
    pub targets: Vec<String>,
    pub literals: Vec<RepValue>,
}

/// An actor definition, including the values and predicates for one recipient.
#[derive(Clone, Debug)]
pub struct SessionActor {
    pub name: String,
    pub cache: Arc<ClassNetCache>,
    pub actor: ReplicatedActor,
    pub initial_context: RepContext,
    /// Defaults to the initial context with `net_initial` cleared.
    pub update_context: Option<RepContext>,
    /// Scalar object property to target actor name. Never put an unresolved
    /// target directly in the actor definition as a channel index.
    pub cross_refs: BTreeMap<String, String>,
    pub rpc_calls: Vec<PendingRpc>,
}

impl SessionActor {
    pub fn new(
        name: impl Into<String>,
        cache: Arc<ClassNetCache>,
        actor: ReplicatedActor,
        initial_context: RepContext,
    ) -> Self {
        Self {
            name: name.into(),
            cache,
            actor,
            initial_context,
            update_context: None,
            cross_refs: BTreeMap::new(),
            rpc_calls: Vec::new(),
        }
    }

    fn update_context(&self) -> RepContext {
        self.update_context.unwrap_or(RepContext {
            net_initial: false,
            ..self.initial_context
        })
    }

    fn replication_error(&self, error: ActorRepError) -> ArenaError {
        ArenaError::Replication {
            actor: self.name.clone(),
            error,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ArenaError {
    ChannelRange {
        first: u16,
        actors: usize,
    },
    DuplicateActor(String),
    UnknownTarget {
        actor: String,
        member: String,
        target: String,
    },
    InvalidCrossRef {
        actor: String,
        property: String,
    },
    DuplicateRpc {
        actor: String,
        function: String,
    },
    ChannelOccupied(u16),
    Replication {
        actor: String,
        error: ActorRepError,
    },
}

impl fmt::Display for ArenaError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::ChannelRange { first, actors } => write!(
                f,
                "{actors} actors cannot be assigned starting at channel {first}"
            ),
            Self::DuplicateActor(actor) => write!(f, "duplicate arena actor '{actor}'"),
            Self::UnknownTarget {
                actor,
                member,
                target,
            } => write!(f, "{actor}.{member} targets absent actor '{target}'"),
            Self::InvalidCrossRef { actor, property } => write!(
                f,
                "{actor}.{property} is not an unassigned scalar replication property"
            ),
            Self::DuplicateRpc { actor, function } => {
                write!(f, "{actor}.{function} is scheduled more than once")
            }
            Self::ChannelOccupied(channel) => {
                write!(f, "actor channel {channel} is already in use")
            }
            Self::Replication { actor, error } => write!(f, "{actor}: {error}"),
        }
    }
}

impl std::error::Error for ArenaError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        match self {
            Self::Replication { error, .. } => Some(error),
            _ => None,
        }
    }
}

/// Shareable definitions, in caller-supplied dependency order. The plan
/// contains no ACKs, sequence numbers, open state or other peer progress.
#[derive(Debug)]
pub struct ArenaPlan {
    first_channel: u16,
    actors: Vec<SessionActor>,
    index: BTreeMap<String, usize>,
    shared_pawn: Option<SharedPawnPlan>,
}

impl ArenaPlan {
    pub fn new(actors: Vec<SessionActor>, first_channel: u16) -> Result<Self, ArenaError> {
        if first_channel == 0
            || first_channel >= CHANNEL_LIMIT
            || actors.len() > usize::from(CHANNEL_LIMIT - first_channel)
        {
            return Err(ArenaError::ChannelRange {
                first: first_channel,
                actors: actors.len(),
            });
        }
        let mut index = BTreeMap::new();
        for (i, actor) in actors.iter().enumerate() {
            if index.insert(actor.name.clone(), i).is_some() {
                return Err(ArenaError::DuplicateActor(actor.name.clone()));
            }
        }
        for actor in &actors {
            let check_target = |member: &str, target: &str| {
                if index.contains_key(target) {
                    Ok(())
                } else {
                    Err(ArenaError::UnknownTarget {
                        actor: actor.name.clone(),
                        member: member.into(),
                        target: target.into(),
                    })
                }
            };
            for (property, target) in &actor.cross_refs {
                check_target(property, target)?;
                let scalar = actor.cache.all_fields().any(|f| {
                    f.kind == NetFieldKind::Property
                        && f.name == *property
                        && f.array_dim == 1
                        && !f.is_dynamic_array
                });
                if !scalar
                    || actor.actor.values.contains_key(property)
                    || actor.actor.array_values.contains_key(property)
                {
                    return Err(ArenaError::InvalidCrossRef {
                        actor: actor.name.clone(),
                        property: property.clone(),
                    });
                }
            }
            let mut functions = BTreeSet::new();
            for rpc in &actor.rpc_calls {
                if !functions.insert(rpc.function.as_str()) {
                    return Err(ArenaError::DuplicateRpc {
                        actor: actor.name.clone(),
                        function: rpc.function.clone(),
                    });
                }
                for target in &rpc.targets {
                    check_target(&rpc.function, target)?;
                }
            }
        }
        Ok(Self {
            first_channel,
            actors,
            index,
            shared_pawn: None,
        })
    }

    /// Opt in with caller-supplied metadata for a remote pawn view. Reserve
    /// at least one channel beyond the immutable bootstrap set.
    pub fn with_shared_pawn(mut self, pawn: SharedPawnPlan) -> Result<Self, ArenaError> {
        let first = self.channel(self.actors.len());
        if first >= CHANNEL_LIMIT {
            return Err(ArenaError::ChannelRange { first, actors: 1 });
        }
        self.shared_pawn = Some(pawn);
        Ok(self)
    }

    pub fn shared_pawn(&self) -> Option<&SharedPawnPlan> {
        self.shared_pawn.as_ref()
    }

    pub(crate) fn first_shared_channel(&self) -> u16 {
        self.channel(self.actors.len())
    }

    pub(crate) fn has_function(&self, actor: &str, function: &str) -> bool {
        self.index.get(actor).is_some_and(|&i| {
            self.actors[i]
                .cache
                .all_fields()
                .any(|f| f.kind == NetFieldKind::Function && f.name == function)
        })
    }

    // `new` has checked the entire channel range before converting indices.
    fn channel(&self, index: usize) -> u16 {
        self.first_channel + index as u16
    }
}

#[derive(Clone, Debug, Default)]
struct Progress {
    open_sent: bool,
    handled_refs: BTreeSet<String>,
    sent_rpcs: BTreeSet<usize>,
}

/// The bootstrap progress of one peer generation. Pump only with that
/// generation's [`Connection`]. Caller-owned time and datagrams keep this
/// independent from sockets and the host receive loop.
#[derive(Debug)]
pub struct ArenaSession {
    plan: Arc<ArenaPlan>,
    progress: Vec<Progress>,
}

impl ArenaSession {
    pub fn new(plan: Arc<ArenaPlan>) -> Self {
        Self {
            progress: vec![Progress::default(); plan.actors.len()],
            plan,
        }
    }

    pub fn channels(&self) -> impl Iterator<Item = (&str, u16)> {
        self.plan
            .actors
            .iter()
            .enumerate()
            .map(|(i, a)| (a.name.as_str(), self.plan.channel(i)))
    }

    /// True once all open bunches and startup calls have been queued and every
    /// cross-ref was considered. It does not attest to delivery. As in C#,
    /// a ref whose predicate excludes it still counts as handled.
    pub fn complete(&self) -> bool {
        self.progress.iter().zip(&self.plan.actors).all(|(p, a)| {
            p.open_sent
                && p.handled_refs.len() == a.cross_refs.len()
                && p.sent_rpcs.len() == a.rpc_calls.len()
        })
    }

    fn open_acked(&self, connection: &Connection, index: usize) -> bool {
        self.progress[index].open_sent
            && connection
                .channel(self.plan.channel(index))
                .is_some_and(|ch| ch.open_acked())
    }

    fn resolve(&self, connection: &Connection, target: &str) -> Option<RepValue> {
        let &i = self.plan.index.get(target)?;
        if !self.open_acked(connection, i) {
            return None;
        }
        ObjectRef::from_channel(u32::from(self.plan.channel(i)))
            .ok()
            .map(RepValue::Object)
    }

    /// Queue opens, newly resolvable refs and eligible startup RPCs in actor
    /// order. A target's open ACK must already exist on this connection. Do
    /// not allocate packets or publish progress if encoding any item fails.
    pub fn pump(
        &mut self,
        connection: &mut Connection,
        now_ms: u64,
    ) -> Result<Vec<Sent>, ArenaError> {
        if self.complete() {
            return Ok(Vec::new());
        }
        let mut staged = self.progress.clone();
        let mut bunches = Vec::new();
        for (i, (definition, next)) in self.plan.actors.iter().zip(&mut staged).enumerate() {
            let channel = self.plan.channel(i);
            let mut ready = BTreeMap::new();
            for (property, target) in &definition.cross_refs {
                if !next.handled_refs.contains(property)
                    && let Some(value) = self.resolve(connection, target)
                {
                    ready.insert(property.clone(), value);
                }
            }
            next.handled_refs.extend(ready.keys().cloned());
            if !next.open_sent {
                if connection.channel(channel).is_some() {
                    return Err(ArenaError::ChannelOccupied(channel));
                }
                let mut actor = definition.actor.clone();
                actor.values.append(&mut ready);
                let opens = build_initial_bunches(
                    &actor,
                    &definition.cache,
                    &definition.initial_context,
                    channel,
                )
                .map_err(|e| definition.replication_error(e))?;
                bunches.extend(opens);
                next.open_sent = true;
            } else if !ready.is_empty() {
                let mut actor =
                    ReplicatedActor::new(definition.actor.archetype, definition.actor.spawn);
                actor.values = ready;
                let updates = build_update_bunches(
                    &actor,
                    &definition.cache,
                    &definition.update_context(),
                    channel,
                )
                .map_err(|e| definition.replication_error(e))?;
                bunches.extend(updates);
            }
            if next.handled_refs.len() == definition.cross_refs.len() {
                for (index, rpc) in definition.rpc_calls.iter().enumerate() {
                    if next.sent_rpcs.contains(&index) {
                        continue;
                    }
                    let params: Option<Vec<_>> = rpc
                        .targets
                        .iter()
                        .map(|target| self.resolve(connection, target))
                        .collect();
                    let Some(mut params) = params else {
                        continue;
                    };
                    params.extend_from_slice(&rpc.literals);
                    let bunch = build_function_call_bunch(
                        &rpc.function,
                        &params,
                        &definition.cache,
                        channel,
                    )
                    .map_err(|e| definition.replication_error(e))?;
                    bunches.push(bunch);
                    next.sent_rpcs.insert(index);
                }
            }
        }
        self.progress = staged;
        Ok(bunches
            .into_iter()
            .map(|b| connection.send_bunch(b, now_ms))
            .collect())
    }

    /// Bind incoming movement to this session's PlayerController channel
    /// before interpreting its field handles.
    pub fn decode_movement(&self, bunch: &Bunch) -> Result<Option<MovementStream>, WireError> {
        let Some(&i) = self.plan.index.get("PC") else {
            return Ok(None);
        };
        if !self.progress[i].open_sent || bunch.channel != self.plan.channel(i) {
            return Ok(None);
        }
        decode_movement(bunch, &self.plan.actors[i].cache)
    }

    /// Queue a caller-driven repeating RPC only after its own actor channel's
    /// open ACK. This does not consume the startup RPC bookkeeping.
    pub fn try_fire_rpc(
        &self,
        connection: &mut Connection,
        actor: &str,
        function: &str,
        parameters: &[RepValue],
        now_ms: u64,
    ) -> Result<Option<Sent>, ArenaError> {
        let Some(&i) = self.plan.index.get(actor) else {
            return Ok(None);
        };
        if !self.open_acked(connection, i) {
            return Ok(None);
        }
        let definition = &self.plan.actors[i];
        let bunch = build_function_call_bunch(
            function,
            parameters,
            &definition.cache,
            self.plan.channel(i),
        )
        .map_err(|e| definition.replication_error(e))?;
        Ok(Some(connection.send_bunch(bunch, now_ms)))
    }
}
