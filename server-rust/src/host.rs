//! A socket-free multi-peer host. It generalizes the C# reference's
//! single-connection receive loop (`Fury.ArenaServer/Program.cs`) to one
//! [`Connection`] and one control-channel handshake per remote endpoint, so a
//! peer can leave and return as a new generation while the others stay.
//!
//! Every call takes the caller's monotonic clock and returns the datagrams to
//! send; the caller owns the socket. The first receive or tick sets the server
//! clock epoch. An optional arena plan enables independent actor bootstrap
//! on `JOIN` for each generation.

use std::collections::{BTreeMap, BTreeSet};
use std::net::SocketAddr;
use std::sync::Arc;

use crate::arena_session::{ArenaError, ArenaPlan, ArenaSession};
use crate::connection::{Connection, Sent};
use crate::package_negotiation::{
    HaveReply, PackageAdvertisement, PackageLineError, build_uses_lines, parse_have,
};
use crate::rep_value::RepValue;
use crate::shared_arena::{PawnPosition, SharedPawnError, SharedPawnPlan, validate_position};
use crate::{Bunch, BunchBody, CHANNEL_LIMIT, OutBunch, Packet, Record, WireError, decode_packet};

/// The reference host's CHALLENGE reply, confirmed against the client.
pub const DEFAULT_CHALLENGE: &str = "CHALLENGE NONCE=0 VER=2797 MINVER=2327";
/// The reference host's default WELCOME probe.
pub const DEFAULT_WELCOME: &str = "WELCOME LEVEL=EL1_Mortem GAME=GOGame.GOCombatGameEL1";

// Program.cs, SendServerTimeIfDue: retry readiness at 1 s and re-arm from
// each actual send, not from an absolute 15 s boundary.
const SERVER_TIME_RPC: &str = "ClientSetServerTime";
const SERVER_TIME_FIRST_DELAY_MS: u64 = 1_000;
const SERVER_TIME_INTERVAL_MS: u64 = 15_000;

/// Replies and timers. The defaults follow the reference host, except that it
/// admits one connection and never retires it.
#[derive(Clone, Debug)]
pub struct HostConfig {
    pub challenge: String,
    pub welcome: String,
    /// Control lines sent before WELCOME, such as the reference's USES lines.
    pub uses: Vec<String>,
    /// Peers admitted at once. A new endpoint beyond this is dropped.
    pub max_peers: usize,
    /// Age at which an unacknowledged reliable bunch is resent (reference: 1 s).
    pub retransmit_ms: u64,
    /// Resends per bunch before it stops being resent (reference: 8).
    pub max_resends: u32,
    /// Send idle time after which a welcomed peer gets a keepalive
    /// (reference: 0.2 s, the client's `KeepAliveTime`).
    pub keepalive_ms: u64,
    /// Receive silence after which a peer is retired. The client's own
    /// `ConnectionTimeout` is 45 s; the retail server's value is unobserved.
    pub peer_timeout_ms: u64,
}

impl HostConfig {
    /// Fill `uses` from header metadata in the caller's package-map order.
    pub fn with_packages(
        mut self,
        packages: &[PackageAdvertisement],
    ) -> Result<Self, PackageLineError> {
        self.uses = build_uses_lines(packages)?;
        Ok(self)
    }
}

impl Default for HostConfig {
    fn default() -> Self {
        Self {
            challenge: DEFAULT_CHALLENGE.to_owned(),
            welcome: DEFAULT_WELCOME.to_owned(),
            uses: Vec::new(),
            max_peers: 2,
            retransmit_ms: 1_000,
            max_resends: 8,
            keepalive_ms: 200,
            peer_timeout_ms: 45_000,
        }
    }
}

/// One datagram for the caller to send to `to`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Datagram {
    pub to: SocketAddr,
    /// The peer generation that produced it. Drop it if that generation is no
    /// longer current (see [`Host::is_current`]).
    pub generation: u64,
    pub packet_id: i64,
    pub bytes: Vec<u8>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LeaveReason {
    /// The peer closed channel 0. Assumed from UE3's `UChannel::CleanUp`,
    /// which closes the connection with its control channel; the 35256
    /// client's close has not been observed.
    Closed,
    /// Nothing arrived from the peer for `peer_timeout_ms`.
    TimedOut,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum DropReason {
    Malformed(WireError),
    /// A datagram from an unadmitted endpoint did not open channel 0.
    NotOpening,
    /// A new endpoint arrived while `max_peers` peers were admitted.
    Full,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum HostEvent {
    Joined {
        peer: SocketAddr,
        generation: u64,
    },
    Welcomed {
        peer: SocketAddr,
        generation: u64,
    },
    /// A syntactically checked reply. It does not certify loaded packages.
    PackageHave {
        peer: SocketAddr,
        generation: u64,
        result: Result<(), PackageLineError>,
    },
    EnteredArena {
        peer: SocketAddr,
        generation: u64,
    },
    /// Arena replication failed; see [`Peer::arena_error`].
    ArenaFailed {
        peer: SocketAddr,
        generation: u64,
    },
    /// This recipient has used its full range of non-recycled pawn channels.
    SharedPawnCapacity {
        peer: SocketAddr,
        generation: u64,
    },
    MovementRejected {
        peer: SocketAddr,
        generation: u64,
        channel: u16,
        error: WireError,
    },
    Left {
        peer: SocketAddr,
        generation: u64,
        reason: LeaveReason,
    },
    Dropped {
        peer: SocketAddr,
        reason: DropReason,
    },
}

/// The output of one host call, each list in production order.
#[derive(Debug, Default, PartialEq, Eq)]
pub struct Step {
    pub datagrams: Vec<Datagram>,
    pub events: Vec<HostEvent>,
}

#[derive(Debug)]
struct Replies {
    challenge_first: OutBunch,
    challenge_again: OutBunch,
    uses: Vec<OutBunch>,
    welcome: OutBunch,
}

#[derive(Clone, Copy, Debug)]
struct Timing {
    retransmit_ms: u64,
    max_resends: u32,
    keepalive_ms: u64,
    peer_timeout_ms: u64,
}

/// Bounded HAVE observations for a single generation. Counts saturate; only
/// the most recent valid reply is retained.
#[derive(Debug, Default)]
pub struct PackageReplies {
    pub valid: u32,
    pub malformed: u32,
    pub last_valid: Option<HaveReply>,
}

#[derive(Debug)]
struct SharedPawnView {
    channel: u16,
    last_sent: PawnPosition,
}

/// One admitted endpoint for one session generation.
#[derive(Debug)]
pub struct Peer {
    addr: SocketAddr,
    generation: u64,
    connection: Connection,
    hello_replies: u32,
    welcome_sent: bool,
    in_arena: bool,
    arena: Option<ArenaSession>,
    arena_error: Option<ArenaError>,
    next_server_time_ms: Option<u64>,
    // Subject generation -> this recipient's view, not the source of truth.
    shared_pawn_views: BTreeMap<u64, SharedPawnView>,
    next_shared_channel: u16,
    shared_pawn_capacity_reported: bool,
    package_replies: PackageReplies,
    last_receive_ms: u64,
    last_send_ms: u64,
}

impl Peer {
    fn new(addr: SocketAddr, generation: u64, now_ms: u64) -> Self {
        Self {
            addr,
            generation,
            connection: Connection::new(),
            hello_replies: 0,
            welcome_sent: false,
            in_arena: false,
            arena: None,
            arena_error: None,
            next_server_time_ms: None,
            shared_pawn_views: BTreeMap::new(),
            next_shared_channel: 0,
            shared_pawn_capacity_reported: false,
            package_replies: PackageReplies::default(),
            last_receive_ms: now_ms,
            last_send_ms: now_ms,
        }
    }

    pub fn addr(&self) -> SocketAddr {
        self.addr
    }

    pub fn generation(&self) -> u64 {
        self.generation
    }

    pub fn connection(&self) -> &Connection {
        &self.connection
    }

    pub fn hello_replies(&self) -> u32 {
        self.hello_replies
    }

    pub fn welcome_sent(&self) -> bool {
        self.welcome_sent
    }

    pub fn in_arena(&self) -> bool {
        self.in_arena
    }

    pub fn arena(&self) -> Option<&ArenaSession> {
        self.arena.as_ref()
    }

    pub fn arena_error(&self) -> Option<&ArenaError> {
        self.arena_error.as_ref()
    }

    pub fn package_replies(&self) -> &PackageReplies {
        &self.package_replies
    }

    fn emit(&mut self, sent: Sent, now_ms: u64, step: &mut Step) {
        self.last_send_ms = now_ms;
        step.datagrams.push(Datagram {
            to: self.addr,
            generation: self.generation,
            packet_id: sent.packet_id,
            bytes: sent.bytes,
        });
    }

    fn send_control(&mut self, bunch: &OutBunch, now_ms: u64, step: &mut Step) {
        let sent = self.connection.send_bunch(bunch.clone(), now_ms);
        self.emit(sent, now_ms, step);
    }

    /// Handle one decoded packet as the reference loop does: every ACK record
    /// first, then each bunch in order. Returns true if channel 0 closed.
    fn dispatch(
        &mut self,
        replies: &Replies,
        packet: &Packet,
        now_ms: u64,
        step: &mut Step,
    ) -> bool {
        for record in &packet.records {
            if let Record::Ack(acked) = record {
                for resent in self.connection.on_ack(*acked, now_ms) {
                    self.emit(resent.sent, now_ms, step);
                }
            }
        }
        let mut acked_this_packet = false;
        let mut closed = false;
        for record in &packet.records {
            let Record::Bunch(bunch) = record else {
                continue;
            };
            // A packet carrying any actor-channel bunch is ACKed, reliable or
            // not; on channel 0 only reliable bunches are. One ACK per packet.
            if (bunch.channel != 0 || bunch.sequence.is_some()) && !acked_this_packet {
                let ack = self.connection.build_ack(packet.id);
                self.emit(ack, now_ms, step);
                acked_this_packet = true;
            }
            if bunch.channel != 0 {
                self.dispatch_movement(bunch, now_ms, step);
                continue;
            }
            if let BunchBody::Control(lines) = &bunch.body {
                for line in lines {
                    self.control_line(replies, line, now_ms, step);
                }
            }
            closed |= bunch.close;
        }
        closed
    }

    fn control_line(&mut self, replies: &Replies, line: &str, now_ms: u64, step: &mut Step) {
        let verb = line.split_once(' ').map_or(line, |(verb, _)| verb);
        let (peer, generation) = (self.addr, self.generation);
        match verb {
            "HELLO" => {
                // Every HELLO gets a CHALLENGE; only the first opens channel 0.
                self.hello_replies = self.hello_replies.saturating_add(1);
                let reply = if self.hello_replies == 1 {
                    &replies.challenge_first
                } else {
                    &replies.challenge_again
                };
                self.send_control(reply, now_ms, step);
            }
            "LOGIN" if !self.welcome_sent => {
                self.welcome_sent = true;
                for uses in &replies.uses {
                    self.send_control(uses, now_ms, step);
                }
                self.send_control(&replies.welcome, now_ms, step);
                step.events.push(HostEvent::Welcomed { peer, generation });
            }
            "HAVE" => {
                let result = match parse_have(line) {
                    Ok(Some(reply)) => {
                        self.package_replies.valid = self.package_replies.valid.saturating_add(1);
                        self.package_replies.last_valid = Some(reply);
                        Ok(())
                    }
                    Ok(None) => return,
                    Err(error) => {
                        self.package_replies.malformed =
                            self.package_replies.malformed.saturating_add(1);
                        Err(error)
                    }
                };
                step.events.push(HostEvent::PackageHave {
                    peer,
                    generation,
                    result,
                });
            }
            "JOIN" if !self.in_arena => {
                self.in_arena = true;
                step.events
                    .push(HostEvent::EnteredArena { peer, generation });
            }
            _ => {}
        }
    }

    fn fail_arena(&mut self, error: ArenaError, step: &mut Step) {
        self.arena_error = Some(error);
        step.events.push(HostEvent::ArenaFailed {
            peer: self.addr,
            generation: self.generation,
        });
    }

    fn dispatch_movement(&mut self, bunch: &Bunch, now_ms: u64, step: &mut Step) {
        let Some(arena) = &self.arena else {
            return;
        };
        if self.arena_error.is_some() {
            return;
        }
        let stream = match arena.decode_movement(bunch) {
            Ok(Some(stream)) => stream,
            Ok(None) => return,
            Err(error) => {
                step.events.push(HostEvent::MovementRejected {
                    peer: self.addr,
                    generation: self.generation,
                    channel: bunch.channel,
                    error,
                });
                return;
            }
        };
        let Some(latest) = stream
            .calls
            .last()
            .and_then(|movement| movement.latest_timestamp())
            .filter(|t| t.is_finite())
        else {
            return;
        };
        match arena.try_fire_rpc(
            &mut self.connection,
            "PC",
            "ClientAckGoodMove",
            &[RepValue::Float(latest)],
            now_ms,
        ) {
            Ok(Some(sent)) => self.emit(sent, now_ms, step),
            Ok(None) => {}
            Err(error) => self.fail_arena(error, step),
        }
    }

    fn pump_arena(&mut self, now_ms: u64, step: &mut Step) {
        let Some(arena) = &mut self.arena else {
            return;
        };
        if self.arena_error.is_some() {
            return;
        }
        match arena.pump(&mut self.connection, now_ms) {
            Ok(sent) => {
                for datagram in sent {
                    self.emit(datagram, now_ms, step);
                }
            }
            Err(error) => self.fail_arena(error, step),
        }
    }

    fn send_server_time_if_due(&mut self, now_ms: u64, elapsed_ms: u64, step: &mut Step) {
        let (Some(arena), Some(due)) = (&self.arena, self.next_server_time_ms) else {
            return;
        };
        if self.arena_error.is_some() || now_ms < due {
            return;
        }
        // The last two fields are the reference's log-date placeholders.
        let arguments = [
            RepValue::Double(elapsed_ms as f64 / 1_000.0),
            RepValue::Int(0),
            RepValue::Float(0.0),
        ];
        match arena.try_fire_rpc(
            &mut self.connection,
            "PC",
            SERVER_TIME_RPC,
            &arguments,
            now_ms,
        ) {
            Ok(Some(sent)) => {
                self.emit(sent, now_ms, step);
                self.next_server_time_ms = now_ms.checked_add(SERVER_TIME_INTERVAL_MS);
            }
            Ok(None) => self.next_server_time_ms = now_ms.checked_add(SERVER_TIME_FIRST_DELAY_MS),
            Err(error) => self.fail_arena(error, step),
        }
    }

    fn pump_shared_pawns(
        &mut self,
        pawn: &SharedPawnPlan,
        first_channel: u16,
        positions: &BTreeMap<u64, PawnPosition>,
        now_ms: u64,
        step: &mut Step,
    ) -> Result<(), WireError> {
        // Do not close a not-yet-known actor. Keep its previous retained
        // sequence history until the existing open is acknowledged.
        let retired: Vec<_> = self
            .shared_pawn_views
            .iter()
            .filter_map(|(&subject, view)| {
                (!positions.contains_key(&subject)
                    && self
                        .connection
                        .channel(view.channel)
                        .is_some_and(|ch| ch.open_acked()))
                .then_some((subject, view.channel))
            })
            .collect();
        for (subject, channel) in retired {
            let sent = self
                .connection
                .send_bunch(SharedPawnPlan::close_bunch(channel)?, now_ms);
            self.emit(sent, now_ms, step);
            self.shared_pawn_views.remove(&subject);
        }

        self.next_shared_channel = self.next_shared_channel.max(first_channel);
        for (&subject, &position) in positions {
            if subject == self.generation {
                continue;
            }
            if let Some(view) = self.shared_pawn_views.get_mut(&subject) {
                if view.last_sent != position
                    && self
                        .connection
                        .channel(view.channel)
                        .is_some_and(|ch| ch.open_acked() && ch.unacked_count() == 0)
                {
                    // At most one reliable position in flight. New mutations
                    // coalesce on the host instead of filling the retry queue.
                    let sent = self
                        .connection
                        .send_bunch(pawn.location_bunch(view.channel, position)?, now_ms);
                    view.last_sent = position;
                    self.emit(sent, now_ms, step);
                }
                continue;
            }
            let channel = self.next_shared_channel;
            if channel >= CHANNEL_LIMIT {
                if !self.shared_pawn_capacity_reported {
                    self.shared_pawn_capacity_reported = true;
                    step.events.push(HostEvent::SharedPawnCapacity {
                        peer: self.addr,
                        generation: self.generation,
                    });
                }
                continue;
            }
            // Never reuse a channel in one connection: even a closed view
            // can have reliable bunches retained under that channel's sequence.
            let sent = self
                .connection
                .send_bunch(pawn.open_bunch(channel, position)?, now_ms);
            self.emit(sent, now_ms, step);
            self.shared_pawn_views.insert(
                subject,
                SharedPawnView {
                    channel,
                    last_sent: position,
                },
            );
            self.next_shared_channel += 1;
        }
        Ok(())
    }

    fn keepalive_if_idle(&mut self, keepalive_ms: u64, now_ms: u64, step: &mut Step) {
        if self.welcome_sent && now_ms.saturating_sub(self.last_send_ms) >= keepalive_ms {
            let sent = self.connection.build_keepalive();
            self.emit(sent, now_ms, step);
        }
    }
}

/// Admitted peers in join order, with the replies and timers they share.
#[derive(Debug)]
pub struct Host {
    replies: Replies,
    timing: Timing,
    max_peers: usize,
    peers: Vec<Peer>,
    generations: u64,
    arena_plan: Option<Arc<ArenaPlan>>,
    clock_origin_ms: Option<u64>,
    // Host-owned position, separate from each connection's view progress.
    shared_pawn_positions: BTreeMap<u64, PawnPosition>,
}

impl Host {
    /// Validate every configured control line once, before any peer arrives.
    pub fn new(config: &HostConfig) -> Result<Self, WireError> {
        let uses = config
            .uses
            .iter()
            .map(|line| OutBunch::control(line, false, false))
            .collect::<Result<Vec<_>, _>>()?;
        Ok(Self {
            replies: Replies {
                challenge_first: OutBunch::control(&config.challenge, true, false)?,
                challenge_again: OutBunch::control(&config.challenge, false, false)?,
                uses,
                welcome: OutBunch::control(&config.welcome, false, false)?,
            },
            timing: Timing {
                retransmit_ms: config.retransmit_ms,
                max_resends: config.max_resends,
                keepalive_ms: config.keepalive_ms,
                peer_timeout_ms: config.peer_timeout_ms,
            },
            max_peers: config.max_peers,
            peers: Vec::new(),
            generations: 0,
            arena_plan: None,
            clock_origin_ms: None,
            shared_pawn_positions: BTreeMap::new(),
        })
    }

    /// Enable actor bootstrap on `JOIN`, sharing only the immutable plan.
    pub fn with_arena(config: &HostConfig, plan: Arc<ArenaPlan>) -> Result<Self, WireError> {
        let mut host = Self::new(config)?;
        host.arena_plan = Some(plan);
        Ok(host)
    }

    pub fn peers(&self) -> &[Peer] {
        &self.peers
    }

    pub fn peer(&self, addr: SocketAddr) -> Option<&Peer> {
        self.peers.iter().find(|peer| peer.addr == addr)
    }

    /// Whether `generation` is still the admitted session at `addr`.
    pub fn is_current(&self, addr: SocketAddr, generation: u64) -> bool {
        self.peer(addr)
            .is_some_and(|peer| peer.generation == generation)
    }

    /// Set the server-authorized position of an active pawn. This API does
    /// not authenticate or apply position data supplied by inbound RPCs.
    pub fn set_pawn_position(
        &mut self,
        addr: SocketAddr,
        generation: u64,
        position: PawnPosition,
    ) -> Result<(), SharedPawnError> {
        if self
            .arena_plan
            .as_ref()
            .and_then(|plan| plan.shared_pawn())
            .is_none()
        {
            return Err(SharedPawnError::NotConfigured);
        }
        if !self.is_current(addr, generation) {
            return Err(SharedPawnError::StaleGeneration);
        }
        let old = self
            .shared_pawn_positions
            .get_mut(&generation)
            .ok_or(SharedPawnError::StaleGeneration)?;
        validate_position(position)?;
        *old = position;
        Ok(())
    }

    fn pump_shared_pawns(&mut self, now_ms: u64, step: &mut Step) {
        let Some(plan) = &self.arena_plan else {
            return;
        };
        let Some(pawn) = plan.shared_pawn() else {
            return;
        };
        let active: BTreeSet<_> = self
            .peers
            .iter()
            .filter_map(|peer| {
                (peer.arena_error.is_none()
                    && peer.arena.as_ref().is_some_and(ArenaSession::complete))
                .then_some(peer.generation)
            })
            .collect();
        self.shared_pawn_positions
            .retain(|generation, _| active.contains(generation));
        for &generation in &active {
            self.shared_pawn_positions
                .entry(generation)
                .or_insert(pawn.spawn_at());
        }
        for peer in &mut self.peers {
            if active.contains(&peer.generation)
                && let Err(error) = peer.pump_shared_pawns(
                    pawn,
                    plan.first_shared_channel(),
                    &self.shared_pawn_positions,
                    now_ms,
                    step,
                )
            {
                peer.fail_arena(
                    ArenaError::Replication {
                        actor: "shared pawn".into(),
                        error: error.into(),
                    },
                    step,
                );
            }
        }
    }

    /// Queue a caller-driven RPC for this exact generation and only after the
    /// actor's open ACK. A retired or unready generation returns no output.
    pub fn try_fire_arena_rpc(
        &mut self,
        addr: SocketAddr,
        generation: u64,
        actor: &str,
        function: &str,
        parameters: &[RepValue],
        now_ms: u64,
    ) -> Result<Step, ArenaError> {
        let mut step = Step::default();
        if let Some(peer) = self
            .peers
            .iter_mut()
            .find(|p| p.addr == addr && p.generation == generation)
            && peer.arena_error.is_none()
            && let Some(arena) = &peer.arena
            && let Some(sent) =
                arena.try_fire_rpc(&mut peer.connection, actor, function, parameters, now_ms)?
        {
            peer.emit(sent, now_ms, &mut step);
        }
        Ok(step)
    }

    /// Handle one datagram from `from`. Only a well-formed packet that opens
    /// channel 0 admits a new endpoint, and each admission is a new
    /// generation. Any datagram from an admitted endpoint counts as contact.
    pub fn receive(&mut self, from: SocketAddr, datagram: &[u8], now_ms: u64) -> Step {
        let mut step = Step::default();
        let elapsed_ms = now_ms.saturating_sub(*self.clock_origin_ms.get_or_insert(now_ms));
        let found = self.peers.iter().position(|peer| peer.addr == from);
        if let Some(at) = found {
            self.peers[at].last_receive_ms = now_ms;
        }
        let packet = match decode_packet(datagram) {
            Ok(packet) => packet,
            Err(error) => {
                step.events.push(HostEvent::Dropped {
                    peer: from,
                    reason: DropReason::Malformed(error),
                });
                return step;
            }
        };
        let at = if let Some(at) = found {
            at
        } else {
            let opens = packet.records.iter().any(
                |record| matches!(record, Record::Bunch(bunch) if bunch.channel == 0 && bunch.open),
            );
            let refusal = if !opens {
                Some(DropReason::NotOpening)
            } else if self.peers.len() >= self.max_peers {
                Some(DropReason::Full)
            } else {
                None
            };
            if let Some(reason) = refusal {
                step.events.push(HostEvent::Dropped { peer: from, reason });
                return step;
            }
            self.generations += 1;
            self.peers.push(Peer::new(from, self.generations, now_ms));
            step.events.push(HostEvent::Joined {
                peer: from,
                generation: self.generations,
            });
            self.peers.len() - 1
        };

        let peer = &mut self.peers[at];
        if peer.dispatch(&self.replies, &packet, now_ms, &mut step) {
            let peer = self.peers.remove(at);
            step.events.push(HostEvent::Left {
                peer: peer.addr,
                generation: peer.generation,
                reason: LeaveReason::Closed,
            });
        } else {
            if peer.in_arena
                && peer.arena.is_none()
                && let Some(plan) = &self.arena_plan
            {
                peer.arena = Some(ArenaSession::new(Arc::clone(plan)));
                if plan.has_function("PC", SERVER_TIME_RPC) {
                    peer.next_server_time_ms = now_ms.checked_add(SERVER_TIME_FIRST_DELAY_MS);
                }
            }
            peer.pump_arena(now_ms, &mut step);
            peer.keepalive_if_idle(self.timing.keepalive_ms, now_ms, &mut step);
            peer.send_server_time_if_due(now_ms, elapsed_ms, &mut step);
        }
        self.pump_shared_pawns(now_ms, &mut step);
        step
    }

    /// Retire silent peers, then resend overdue reliable bunches and send
    /// keepalives, as the reference does whenever its receive times out. Call
    /// it on a fixed cadence: with several peers, traffic from one must not
    /// starve another's timers.
    pub fn tick(&mut self, now_ms: u64) -> Step {
        let mut step = Step::default();
        let elapsed_ms = now_ms.saturating_sub(*self.clock_origin_ms.get_or_insert(now_ms));
        let timing = self.timing;
        self.peers.retain(|peer| {
            let silent = now_ms.saturating_sub(peer.last_receive_ms) >= timing.peer_timeout_ms;
            if silent {
                step.events.push(HostEvent::Left {
                    peer: peer.addr,
                    generation: peer.generation,
                    reason: LeaveReason::TimedOut,
                });
            }
            !silent
        });
        for peer in &mut self.peers {
            let resent =
                peer.connection
                    .resend_timed_out(now_ms, timing.retransmit_ms, timing.max_resends);
            for resend in resent {
                peer.emit(resend.sent, now_ms, &mut step);
            }
            peer.pump_arena(now_ms, &mut step);
            peer.keepalive_if_idle(timing.keepalive_ms, now_ms, &mut step);
            peer.send_server_time_if_due(now_ms, elapsed_ms, &mut step);
        }
        self.pump_shared_pawns(now_ms, &mut step);
        step
    }
}
