using Mint.Protocol.World;

namespace Mint.GameServer.World;

internal readonly record struct ControlPacketStateSnapshot(
    int Sequence, int ClientAck, uint ClientHistory, byte FrameTime);

/// <summary>PacketNotify state for one UE control connection, including reliable packet ACK tracking and retransmission.</summary>
internal sealed class ControlSessionState(int nextServerSequence, int lastClientAcked,
    uint ackedHistory, byte[] basisPacket)
{
    sealed class UnackedPacket(long number, byte[] packet, long lastSentMs)
    {
        public long Number = number;
        public byte[] Packet = packet;
        public long LastSentMs = lastSentMs;
    }

    const int SequenceMask = 0x3FFF;
    const int HalfSequenceSpace = 0x2000;
    /// <summary>
    /// Packets on their way while repeating. The client follows 256 between two confirmations; beyond that it throws everything
    /// away until it is answered, and repeating hundreds of tiny messages at once kept it there (cut of 01/01, E-102).
    /// </summary>
    const int RepeatWindow = 128, RepeatAlways = 16;

    readonly object _sync = new();
    readonly List<UnackedPacket> _unacked = [];
    int _nextServerSequence = nextServerSequence & SequenceMask;
    // The same count without going round every 16384 packets: an old lost message must not look like a new one that arrived.
    long _sent = SequenceMask + 1;
    long _confirmed = SequenceMask;
    int _lastClientAcked = lastClientAcked & SequenceMask;
    uint _ackedHistory = ackedHistory;
    int _highestClientSequence = lastClientAcked & SequenceMask;
    uint _receiveHistory = ackedHistory;
    bool _welcomeSent;
    bool _heartbeatActive;
    long _heardMs = Environment.TickCount64;

    public byte[] BasisPacket { get; } = basisPacket;

    public bool WelcomeSent
    {
        get { lock (_sync) return _welcomeSent; }
    }

    public bool HeartbeatActive
    {
        get { lock (_sync) return _heartbeatActive; }
    }

    public ControlPacketStateSnapshot PeekNextServerPacket()
    {
        lock (_sync) return Snapshot(_lastClientAcked, _ackedHistory);
    }

    public void CommitWelcome()
    {
        lock (_sync)
        {
            CommitOutgoing();
            _welcomeSent = true;
        }
    }

    public void ObserveClientPacket(int sequence)
    {
        lock (_sync) Observe(sequence);
    }

    public ControlPacketStateSnapshot ReserveAck(int clientSequence)
    {
        lock (_sync)
        {
            Observe(clientSequence);
            var result = Snapshot(_highestClientSequence, _receiveHistory);
            CommitOutgoing();
            _lastClientAcked = _highestClientSequence;
            _ackedHistory = _receiveHistory;
            return result;
        }
    }

    public void StartHeartbeat()
    {
        lock (_sync)
        {
            _heartbeatActive = true;
        }
    }

    public void StopHeartbeat()
    {
        lock (_sync) _heartbeatActive = false;
    }

    public void ObserveHeartbeatInput(int clientSequence)
    {
        lock (_sync) Observe(clientSequence);
    }

    public bool TryReserveHeartbeatAck(out ControlPacketStateSnapshot result)
    {
        lock (_sync)
        {
            if (!_heartbeatActive)
            {
                result = default;
                return false;
            }

            _lastClientAcked = _highestClientSequence;
            _ackedHistory = _receiveHistory;
            result = Snapshot(_lastClientAcked, _ackedHistory);
            CommitOutgoing();
            return true;
        }
    }

    public ControlPacketStateSnapshot ReserveActorPacket()
    {
        lock (_sync)
        {
            // Actor packets can be the first outgoing traffic after a control message
            // (notably NMT_Join); piggyback the latest receive window on them too.
            _lastClientAcked = _highestClientSequence;
            _ackedHistory = _receiveHistory;
            var result = Snapshot(_lastClientAcked, _ackedHistory);
            CommitOutgoing();
            return result;
        }
    }

    /// <summary>
    /// A reliable message is kept until the client confirms it: losing one blocks everything that follows on its channel,
    /// heartbeats included, and the game ends in "unstable connection" (F-230).
    /// </summary>
    public void TrackReliablePacket(int packetSequence, byte[] packet, long nowMs)
    {
        lock (_sync) _unacked.Add(new UnackedPacket(NumberOf(packetSequence), packet, nowMs));
    }

    public int PendingReliable { get { lock (_sync) return _unacked.Count; } }

    /// <summary>How long the client has sent nothing.</summary>
    public long SilentFor(long nowMs) { lock (_sync) return nowMs - _heardMs; }

    /// <summary>Returns how long the client had been silent until this packet.</summary>
    public long ObserveClientAck(int clientAckOfServerSeq, ReadOnlySpan<uint> history, long nowMs)
    {
        lock (_sync)
        {
            long silent = nowMs - _heardMs;
            _heardMs = nowMs;
            long confirmed = NumberOf(clientAckOfServerSeq);
            _confirmed = Math.Max(_confirmed, confirmed);
            for (int i = _unacked.Count - 1; i >= 0; i--)
            {
                long delta = confirmed - _unacked[i].Number;
                if (delta >= 0 && delta < history.Length * 32 && ((history[(int)(delta >> 5)] >> (int)(delta & 31)) & 1u) != 0) _unacked.RemoveAt(i);
            }
            return silent;
        }
    }

    /// <summary>The last packet sent with that sequence.</summary>
    long NumberOf(int sequence) => _sent - 1 - ((_nextServerSequence - 1 - sequence) & SequenceMask);

    /// <summary>
    /// What was not confirmed, oldest first. Only what the client had time to answer: while it is frozen (loading a map) it
    /// reads nothing, and repeating would fill its receive buffer and lose more. Limited by size for the same reason.
    /// </summary>
    public List<byte[]> CollectRetransmits(long nowMs, long retryIntervalMs = 350, int maxBytesPerTick = 16 * 1024)
    {
        var toSend = new List<byte[]>();
        lock (_sync)
        {
            int bytes = 0;
            foreach (var entry in _unacked)
            {
                if (bytes >= maxBytesPerTick) break;
                // What was lost also counts as on its way, so a few always go: their confirmation opens the window again.
                if (toSend.Count >= RepeatAlways && _sent - 1 - _confirmed >= RepeatWindow) break;
                if (_heardMs <= entry.LastSentMs || nowMs - entry.LastSentMs < retryIntervalMs) continue;
                _lastClientAcked = _highestClientSequence;
                _ackedHistory = _receiveHistory;
                var fresh = Snapshot(_lastClientAcked, _ackedHistory);
                CommitOutgoing();
                entry.Packet = ControlPacket.RestampHeader(entry.Packet, fresh.Sequence, fresh.ClientAck, fresh.ClientHistory);
                entry.Number = _sent - 1;
                entry.LastSentMs = nowMs;
                bytes += entry.Packet.Length;
                toSend.Add(entry.Packet);
            }
        }
        return toSend;
    }

    void Observe(int sequence)
    {
        int delta = (sequence - _highestClientSequence) & SequenceMask;
        if (delta == 0 || delta >= HalfSequenceSpace) return;
        _receiveHistory = delta >= 32 ? 1u : (_receiveHistory << delta) | 1u;
        _highestClientSequence = sequence;
    }

    ControlPacketStateSnapshot Snapshot(int clientAck, uint clientHistory)
        => new(_nextServerSequence, clientAck, clientHistory, 50);

    void CommitOutgoing()
    {
        _nextServerSequence = (_nextServerSequence + 1) & SequenceMask;
        _sent++;
    }
}
