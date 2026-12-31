using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Selfie camera state and photo captures. The official server mirrors the selfie stick values to five replicated
/// properties of AHTPlayerState; its photo-capture RPC advances the SELFIE_CAPTURED quests (F-292, T-58).
/// </summary>
internal static class PhotoSystem
{
    public const int HoldFn = 536, AnimFn = 538, FaceFn = 539, PitchFn = 540, YawFn = 541, CaptureFn = 797, SimpleQuestPhotoFn = 851;
    // AHTPlayerState handles (1.6.0): UseStickPitchRotator, UseStickYawRotator, bHoldSelfieStick,
    // SelfieHoldStickAnimIndex and SelfieHoldStickFaceIndex. They are the 27 slots after property ordinal 71..75.
    public const uint PitchHandle = 98, YawHandle = 99, HoldHandle = 100, AnimHandle = 101, FaceHandle = 102;

    public sealed record State(bool Hold, int Anim, int Face, float Pitch, float Yaw, string Capture, int QuestPhotos)
    {
        public static readonly State Empty = new(false, 0, 0, 0, 0, "", 0);
    }

    /// <summary>Null: not a message of the selfie camera or photos.</summary>
    public static (Outcome Outcome, State State)? Handle(GameDataManager data, PlayerProfile player, int channel, int function,
        RpcReader args, State state)
    {
        if (channel != 4) return null;
        switch (function)
        {
            case HoldFn:
            {
                bool value = args.Bool();
                state = state with { Hold = value };
                return (new Outcome(player, $"selfie stick {(value ? "held" : "released")}", [new StateField(HoldHandle, w => w.WriteBit(value))]), state);
            }
            case AnimFn:
            {
                int value = args.Int32();
                state = state with { Anim = value };
                return (new Outcome(player, $"selfie animation {value}", [new StateField(AnimHandle, w => w.WriteInt32(value))]), state);
            }
            case FaceFn:
            {
                int value = args.Int32();
                state = state with { Face = value };
                return (new Outcome(player, $"selfie face {value}", [new StateField(FaceHandle, w => w.WriteInt32(value))]), state);
            }
            case PitchFn:
            {
                float value = BitConverter.Int32BitsToSingle(args.Int32());
                state = state with { Pitch = value };
                return (new Outcome(player, $"selfie pitch {value}", [new StateField(PitchHandle, w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(value)))]), state);
            }
            case YawFn:
            {
                float value = BitConverter.Int32BitsToSingle(args.Int32());
                state = state with { Yaw = value };
                return (new Outcome(player, $"selfie yaw {value}", [new StateField(YawHandle, w => w.WriteUInt32(BitConverter.SingleToUInt32Bits(value)))]), state);
            }
            case CaptureFn:
            {
                string capture = args.Name();
                state = state with { Capture = capture };
                var done = QuestSystem.Report(data, player, "SELFIE_CAPTURED", 1, Random.Shared, what: [capture]);
                return (done ?? new Outcome(player, $"photo {capture} saved (no quest needs it)", []), state);
            }
            case SimpleQuestPhotoFn:
                state = state with { QuestPhotos = state.QuestPhotos + 1 };
                return (new Outcome(player, "simple-quest photo reported", []), state);
            default: return null;
        }
    }
}
