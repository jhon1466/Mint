using Mint.Protocol.World;

namespace Mint.GameServer.World;

internal readonly record struct ControlPacketStateSnapshot(
    int Sequence, int ClientAck, uint ClientHistory, byte FrameTime);

/// <summary>PacketNotify state for one UE control connection, including reliable packet ACK tracking and retransmission.</summary>
internal sealed class ControlSessionState(int nextServerSequence, int lastClientAcked,
    uint ackedHistory, byte[] basisPacket)
{
    sealed class UnackedPacket(int lastPacketSeq, byte[] packet, long lastSentMs)
    {
        public int LastPacketSeq = lastPacketSeq;
        public byte[] Packet = packet;
        public long LastSentMs = lastSentMs;
    }

    const int SequenceMask = 0x3FFF;
    const int HalfSequenceSpace = 0x2000;

    readonly object _sync = new();
    readonly List<UnackedPacket> _unacked = [];
    int _nextServerSequence = nextServerSequence & SequenceMask;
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
        lock (_sync) _unacked.Add(new UnackedPacket(packetSequence & SequenceMask, packet, nowMs));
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
            for (int i = _unacked.Count - 1; i >= 0; i--)
            {
                int delta = (clientAckOfServerSeq - _unacked[i].LastPacketSeq) & SequenceMask;
                if (delta < history.Length * 32 && ((history[delta >> 5] >> (delta & 31)) & 1u) != 0) _unacked.RemoveAt(i);
            }
            return silent;
        }
    }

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
                if (_heardMs <= entry.LastSentMs || nowMs - entry.LastSentMs < retryIntervalMs) continue;
                _lastClientAcked = _highestClientSequence;
                _ackedHistory = _receiveHistory;
                var fresh = Snapshot(_lastClientAcked, _ackedHistory);
                CommitOutgoing();
                entry.Packet = ControlPacket.RestampHeader(entry.Packet, fresh.Sequence, fresh.ClientAck, fresh.ClientHistory);
                entry.LastPacketSeq = fresh.Sequence;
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

    void CommitOutgoing() => _nextServerSequence = (_nextServerSequence + 1) & SequenceMask;
}
