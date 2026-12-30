using Mint.Protocol.World;

namespace Mint.GameServer.World;

/// <summary>Reliable delivery to a client that freezes while it loads, as in the 19 s stall of 28/12 (F-230). Its time is simulated.</summary>
internal static class DeliveryCheck
{
    public static bool Run(Action<string> log)
    {
        var failures = new List<string>();
        foreach (var (seconds, buffer, loss) in new[] { (0, 65536, 0.2), (19.5, 65536, 0.0), (19.5, 8192, 0.1), (120, 32768, 0.1) })
            if (Freeze(seconds, buffer, loss) is { } failure) failures.Add($"freeze of {seconds} s, buffer {buffer}, loss {loss:P0}: {failure}");
        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} reliable messages reach a client that freezes and loses packets");
        return failures.Count == 0;
    }

    static string? Freeze(double seconds, int buffer, double loss)
    {
        const int Messages = 600, Size = 200, Mask = 0x3FFF;
        var random = new Random(7);
        long start = Environment.TickCount64, now = start, thaw = start + 1000 + (long)(seconds * 1000);
        var state = new ControlSessionState(100, 50, 1, new byte[16]);
        state.StartHeartbeat();
        var socket = new Queue<byte[]>();
        var received = new HashSet<int>();
        var seen = new HashSet<int>();
        int queued = 0, highest = 99, sent = 0, client = 50, repeatedWhileFrozen = 0;

        void Send(byte[] packet)
        {
            if (random.NextDouble() < loss || queued + packet.Length > buffer) return;
            socket.Enqueue(packet);
            queued += packet.Length;
        }

        for (; now < thaw + 30_000; now += 50)
        {
            bool frozen = now >= start + 1000 && now < thaw;
            for (int i = 0; i < 3 && sent < Messages; i++, sent++)
            {
                var o = state.ReserveActorPacket();
                var body = new byte[Size];
                BitConverter.TryWriteBytes(body.AsSpan(20), sent);
                byte[] packet = ControlPacket.RestampHeader(body, o.Sequence, o.ClientAck, o.ClientHistory);
                state.TrackReliablePacket(o.Sequence, packet, now);
                Send(packet);
            }
            if ((now - start) % 200 == 0)
            {
                var again = state.CollectRetransmits(now);
                if (frozen && now > start + 2000) repeatedWhileFrozen += again.Count;
                foreach (byte[] packet in again) Send(packet);
            }
            if (frozen) continue;
            while (socket.TryDequeue(out var packet))
            {
                queued -= packet.Length;
                int sequence = ControlPacket.ReadPacketHeader(packet).Sequence;
                seen.Add(sequence);
                if (((sequence - highest) & Mask) < 0x2000) highest = sequence;
                received.Add(BitConverter.ToInt32(packet, 20));
            }
            var history = new uint[8];
            for (int delta = 0; delta < 256; delta++)
                if (seen.Contains((highest - delta) & Mask)) history[delta >> 5] |= 1u << (delta & 31);
            state.ObserveClientPacket(++client);
            state.ObserveClientAck(highest, history, now);
            if (sent == Messages && state.PendingReliable == 0) break;
        }
        if (received.Count != Messages) return $"{Messages - received.Count} of {Messages} messages never arrived";
        if (state.PendingReliable > 0) return $"{state.PendingReliable} messages still pending";
        return repeatedWhileFrozen > 0 ? $"{repeatedWhileFrozen} repeated to a frozen client" : null;
    }
}
