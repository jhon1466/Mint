using System.Text;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Stamina of the player (F-191). The client predicts the cost and waits for the server's value: without it the bar never refills.
/// Both official captures agree: a dodge costs 15 (GAStrengthCost), every StrengthCost event of a montage 2, and it refills at
/// 14.06 per second while running and twice as fast otherwise. A perfect dodge is free.
/// </summary>
internal static class StaminaSystem
{
    public const float Max = 130f; // rule for other accounts not found (F-137)
    public const uint CurrentHandle = 65;
    public const float DodgeCost = 15f;
    const float EventCost = 2f, RunningRefill = 14.0625f;
    const int DodgePauseMs = 350, EventPauseMs = 100, Running = 2;
    const string CostEvent = "Event.Montage.Player.Common.StrengthCost";

    internal sealed class State
    {
        readonly object _lock = new();
        float _current = Max;
        long _refillAt, _last;
        bool _active;

        public int Gait { get; set; } = Running;
        /// <summary>How much faster it fills with a meal.</summary>
        public float Refill { get; set; } = 1;
        public float Current { get { lock (_lock) return _current; } }

        /// <returns>True if nobody is refilling yet and the caller must start.</returns>
        /// <param name="part">What a dodge still costs with a piece of furniture that lowers it.</param>
        public bool Spend(float cost, long now, float part = 1)
        {
            lock (_lock)
            {
                Advance(now);
                _current = Math.Max(0, _current - cost * part);
                _refillAt = now + (cost == DodgeCost ? DodgePauseMs : EventPauseMs);
                bool start = !_active;
                _active = true;
                return start;
            }
        }

        /// <summary>A perfect dodge gives back what the dodge cost.</summary>
        public void Refund(float cost, long now) { lock (_lock) { Advance(now); _current = Math.Min(Max, _current + cost); } }

        /// <returns>The value to send; <c>Full</c> ends the refill.</returns>
        public (float Value, bool Full) Tick(long now)
        {
            lock (_lock)
            {
                Advance(now);
                bool full = _current >= Max;
                if (full) _active = false;
                return (_current, full);
            }
        }

        public void Stop() { lock (_lock) _active = false; }

        void Advance(long now)
        {
            long from = Math.Max(_last, _refillAt);
            if (now > from) _current = Math.Min(Max, _current + (now - from) / 1000f * RunningRefill * Refill * (Gait == Running ? 1 : 2));
            _last = now;
        }
    }

    /// <summary>Cost of a call to the ability component of a pawn; 0 if it spends nothing.</summary>
    public static float Cost(byte[] packet, int start, int bits)
    {
        string Text(int at)
        {
            if (at + 32 > bits) return "";
            var r = new BitReader(packet) { Position = start + at };
            int length = r.ReadInt32();
            return length is <= 1 or > 128 || at + 32 + length * 8 > bits ? "" : Encoding.ASCII.GetString(r.ReadBytes(length), 0, length - 1);
        }
        if (bits < 40) return 0;
        byte head = new BitReader(packet) { Position = start }.ReadByte();
        return head switch
        {
            0xCA when Text(66) is "FrontEvade" or "BackEvade" => DodgeCost,
            0xD1 when Text(27) == CostEvent => EventCost,
            _ => 0,
        };
    }
}
