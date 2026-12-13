//! Reliable delivery for one remote peer, after the C# reference's
//! `Fury.Net/NetConnection.cs` and `Fury.Net/NetChannel.cs` (UE3's
//! `UNetConnection` and `UChannel`). It never touches a socket: every call
//! returns the packets to put on the wire, and the caller supplies the clock.

use std::collections::VecDeque;

use crate::{
    OutBunch, PACKET_ID_LIMIT, SEQUENCE_LIMIT, write_ack_packet, write_bunch_packet,
    write_keepalive_packet,
};

/// Lift a wrapped 14-bit packet ID into the neighbourhood of `reference`, as
/// UE3's `UNetConnection::MakeRelative` does for packet IDs.
pub fn lift_packet_id(wire: u16, reference: i64) -> i64 {
    let max = i64::from(PACKET_ID_LIMIT);
    let mut delta = (i64::from(wire) - reference) & (max - 1);
    if delta >= max / 2 {
        delta -= max;
    }
    reference + delta
}

fn wire_id(packet_id: i64) -> u16 {
    (packet_id & i64::from(PACKET_ID_LIMIT - 1)) as u16
}

/// One packet produced by the connection, tagged with its unbounded ID.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Sent {
    pub packet_id: i64,
    pub bytes: Vec<u8>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ResendReason {
    /// An ACK skipped the packet that last carried the bunch.
    Nak,
    /// The bunch waited for its ACK past the caller's timeout.
    Timeout,
}

/// A retained reliable bunch put back on the wire under a new packet ID. The
/// sequence never changes across resends.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Resent {
    pub channel: u16,
    pub sequence: u16,
    pub reason: ResendReason,
    pub sent: Sent,
}

#[derive(Debug)]
struct OutRecord {
    bunch: OutBunch,
    sequence: u16,
    packet_id: i64,
    acked: bool,
    sent_at_ms: u64,
    resends: u32,
}

/// Reliable state for one channel index.
#[derive(Debug)]
pub struct Channel {
    index: u16,
    out_reliable: u32,
    open_acked: bool,
    open_packet_id: Option<i64>,
    out_rec: VecDeque<OutRecord>,
}

impl Channel {
    fn new(index: u16) -> Self {
        Self {
            index,
            out_reliable: 0,
            open_acked: false,
            open_packet_id: None,
            out_rec: VecDeque::new(),
        }
    }

    pub fn index(&self) -> u16 {
        self.index
    }

    /// The last reliable sequence assigned, before wrapping to the wire field.
    pub fn out_reliable(&self) -> u32 {
        self.out_reliable
    }

    /// True once a packet carrying this channel's open bunch was acknowledged.
    pub fn open_acked(&self) -> bool {
        self.open_acked
    }

    pub fn open_packet_id(&self) -> Option<i64> {
        self.open_packet_id
    }

    /// Reliable bunches still waiting to leave the retry list in order.
    pub fn unacked_count(&self) -> usize {
        self.out_rec.len()
    }
}

/// Outgoing packet IDs, channels and ACK bookkeeping for one remote peer.
#[derive(Debug)]
pub struct Connection {
    next_packet_id: i64,
    out_ack_packet_id: i64,
    out_packets_lost: u64,
    channels: Vec<Channel>,
}

impl Default for Connection {
    fn default() -> Self {
        Self::new()
    }
}

impl Connection {
    pub fn new() -> Self {
        Self {
            next_packet_id: 0,
            out_ack_packet_id: -1,
            out_packets_lost: 0,
            channels: Vec::new(),
        }
    }

    /// The unbounded ID the next outgoing packet will use.
    pub fn next_packet_id(&self) -> i64 {
        self.next_packet_id
    }

    /// The highest of our packet IDs acknowledged with no gap before it.
    pub fn out_ack_packet_id(&self) -> i64 {
        self.out_ack_packet_id
    }

    /// Our packets skipped by the peer's ACK stream.
    pub fn out_packets_lost(&self) -> u64 {
        self.out_packets_lost
    }

    pub fn channel(&self, index: u16) -> Option<&Channel> {
        self.channels.iter().find(|channel| channel.index == index)
    }

    fn alloc(&mut self) -> i64 {
        let packet_id = self.next_packet_id;
        self.next_packet_id += 1;
        packet_id
    }

    // Channels keep first-use order, which fixes the order of resends that
    // share one ACK, as the C# dictionary's insertion order does.
    fn channel_mut(&mut self, index: u16) -> &mut Channel {
        let found = self
            .channels
            .iter()
            .position(|channel| channel.index == index);
        let at = found.unwrap_or_else(|| {
            self.channels.push(Channel::new(index));
            self.channels.len() - 1
        });
        &mut self.channels[at]
    }

    /// Put one bunch on the wire in its own packet. A reliable bunch takes the
    /// channel's next sequence and stays retained until acknowledged.
    pub fn send_bunch(&mut self, bunch: OutBunch, now_ms: u64) -> Sent {
        let packet_id = self.alloc();
        let channel = self.channel_mut(bunch.channel());
        if bunch.open() {
            channel.open_packet_id = Some(packet_id);
        }
        if !bunch.reliable() {
            let bytes = write_bunch_packet(wire_id(packet_id), None, &bunch);
            return Sent { packet_id, bytes };
        }
        channel.out_reliable = channel.out_reliable.wrapping_add(1);
        let sequence = (channel.out_reliable % u32::from(SEQUENCE_LIMIT)) as u16;
        let bytes = write_bunch_packet(wire_id(packet_id), Some(sequence), &bunch);
        channel.out_rec.push_back(OutRecord {
            bunch,
            sequence,
            packet_id,
            acked: false,
            sent_at_ms: now_ms,
            resends: 0,
        });
        Sent { packet_id, bytes }
    }

    /// Process one ACK record naming one of our packets. Every packet skipped
    /// since the last contiguous ACK counts as lost and its reliable bunches
    /// are resent; then acknowledged bunches leave each channel's retry list in
    /// sequence order.
    pub fn on_ack(&mut self, acked_wire_id: u16, now_ms: u64) -> Vec<Resent> {
        let full = lift_packet_id(acked_wire_id, self.out_ack_packet_id);
        let mut resent = Vec::new();
        if self.out_ack_packet_id < full {
            for lost in self.out_ack_packet_id + 1..full {
                self.resend_lost(lost, now_ms, &mut resent);
                self.out_packets_lost += 1;
            }
            self.out_ack_packet_id = full;
        }
        for channel in &mut self.channels {
            for record in &mut channel.out_rec {
                if record.packet_id == full {
                    record.acked = true;
                    if record.bunch.open() {
                        channel.open_acked = true;
                    }
                }
            }
            if channel.open_packet_id == Some(full) {
                channel.open_acked = true;
            }
            while channel.out_rec.front().is_some_and(|record| record.acked) {
                channel.out_rec.pop_front();
            }
        }
        resent
    }

    fn resend_lost(&mut self, lost: i64, now_ms: u64, out: &mut Vec<Resent>) {
        for channel in &mut self.channels {
            for record in &mut channel.out_rec {
                if record.acked || record.packet_id != lost {
                    continue;
                }
                let packet_id = self.next_packet_id;
                self.next_packet_id += 1;
                if record.bunch.open() {
                    channel.open_packet_id = Some(packet_id);
                }
                out.push(resend(
                    channel.index,
                    record,
                    packet_id,
                    now_ms,
                    ResendReason::Nak,
                ));
            }
        }
    }

    /// Resend each unacknowledged reliable bunch that has waited at least
    /// `timeout_ms`, at most `max_resends` times per bunch. The C# host does
    /// this on a receive timeout; it is not part of UE3's ACK path.
    pub fn resend_timed_out(
        &mut self,
        now_ms: u64,
        timeout_ms: u64,
        max_resends: u32,
    ) -> Vec<Resent> {
        let mut out = Vec::new();
        for channel in &mut self.channels {
            for record in &mut channel.out_rec {
                let due = now_ms
                    .checked_sub(record.sent_at_ms)
                    .is_some_and(|age| age >= timeout_ms);
                if record.acked || record.resends >= max_resends || !due {
                    continue;
                }
                let packet_id = self.next_packet_id;
                self.next_packet_id += 1;
                if record.bunch.open() {
                    channel.open_packet_id = Some(packet_id);
                }
                out.push(resend(
                    channel.index,
                    record,
                    packet_id,
                    now_ms,
                    ResendReason::Timeout,
                ));
            }
        }
        out
    }

    /// Encode an unreliable ACK for one of the peer's packet IDs.
    pub fn build_ack(&mut self, peer_packet_id: u16) -> Sent {
        let packet_id = self.alloc();
        let acked = peer_packet_id & (PACKET_ID_LIMIT - 1);
        Sent {
            packet_id,
            bytes: write_ack_packet(wire_id(packet_id), acked),
        }
    }

    /// Encode a recordless keepalive packet.
    pub fn build_keepalive(&mut self) -> Sent {
        let packet_id = self.alloc();
        Sent {
            packet_id,
            bytes: write_keepalive_packet(wire_id(packet_id)),
        }
    }
}

fn resend(
    channel: u16,
    record: &mut OutRecord,
    packet_id: i64,
    now_ms: u64,
    reason: ResendReason,
) -> Resent {
    record.packet_id = packet_id;
    record.sent_at_ms = now_ms;
    record.resends = record.resends.saturating_add(1);
    let bytes = write_bunch_packet(wire_id(packet_id), Some(record.sequence), &record.bunch);
    Resent {
        channel,
        sequence: record.sequence,
        reason,
        sent: Sent { packet_id, bytes },
    }
}
