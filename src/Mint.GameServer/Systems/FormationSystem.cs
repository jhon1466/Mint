using Mint.Database;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Team screen: decodes the AHTPlayerState formation RPCs (1.6.0 UHT signatures and field numbers, F-152)
/// and computes the resulting teams. It has no network or storage side effects, so it can be checked offline.
/// </summary>
internal static class FormationSystem
{
    public const int ServerActiveCharacterFormationFn = 555;
    public const int ServerChangeFormationAllFn = 583;
    public const int ServerCharacterChangeFormationFn = 589;
    public const int ServerCharacterEquipFormationFn = 591;
    public const int ServerCharacterUnEquipFormationFn = 597;
    public const int ServerFormationExchangeCharacterFn = 676;
    public const int ServerSetFormationNameFn = 824;
    public const int ServerSetFormationPersistentFn = 825;

    const int MaxFormations = 20;
    const int MaxNameLength = 64;

    public static bool IsRequest(int function) => function is
        ServerActiveCharacterFormationFn or ServerChangeFormationAllFn or ServerCharacterChangeFormationFn or
        ServerCharacterEquipFormationFn or ServerCharacterUnEquipFormationFn or ServerFormationExchangeCharacterFn or
        ServerSetFormationNameFn or ServerSetFormationPersistentFn;

    public sealed record State(IReadOnlyList<PlayerFormation> Formations, int Active);

    /// <summary>
    /// Applies one request. Returns null when it is malformed or not allowed (unknown character, empty active team,
    /// nothing to do); the caller then just re-sends the current teams so the client's screen goes back to them.
    /// </summary>
    /// <param name="characterOf">Maps the item ID the client uses for a character to its character ID.</param>
    public static State? Apply(State state, int function, BitReader args, int argBits,
        Func<uint, uint, string?> characterOf, out string description)
    {
        description = $"fn={function}";
        int end = args.Position + argBits;
        try
        {
            (uint Solt, uint Serial) item = default;
            if (function is ServerCharacterChangeFormationFn or ServerCharacterEquipFormationFn && args.ReadBit())
                item = (args.ReadUInt32(), args.ReadUInt32());
            int index = ReadInt(args);
            if (index is < 0 or >= MaxFormations) return null;

            var teams = state.Formations.Select(f => f with { Characters = [.. f.Characters] }).ToList();
            while (teams.Count <= index) teams.Add(new PlayerFormation("", []));
            var team = teams[index].Characters;
            int active = state.Active;

            switch (function)
            {
                case ServerCharacterChangeFormationFn:
                case ServerCharacterEquipFormationFn:
                {
                    int slot = function == ServerCharacterChangeFormationFn ? ReadInt(args) : team.Count;
                    if (characterOf(item.Solt, item.Serial) is not { } character || slot is < 0 or >= PlayerDatabase.MaxFormationSize)
                        return null;
                    description = $"team {index}: {character} -> slot {slot}";
                    int current = team.IndexOf(character);
                    if (current >= 0 && slot < team.Count) (team[current], team[slot]) = (team[slot], team[current]);
                    else if (current >= 0) return null; // already in the team, dropped on an empty slot
                    else if (slot < team.Count) team[slot] = character;
                    else team.Add(character);
                    break;
                }
                case ServerCharacterUnEquipFormationFn:
                {
                    int slot = ReadInt(args);
                    if (slot < 0 || slot >= team.Count) return null;
                    description = $"team {index}: remove {team[slot]}";
                    team.RemoveAt(slot);
                    break;
                }
                case ServerFormationExchangeCharacterFn:
                {
                    int from = ReadInt(args), to = ReadInt(args);
                    if (from < 0 || to < 0 || from >= team.Count || to >= team.Count) return null;
                    description = $"team {index}: exchange {from} <-> {to}";
                    (team[from], team[to]) = (team[to], team[from]);
                    break;
                }
                case ServerChangeFormationAllFn:
                {
                    team.Clear();
                    int count = args.ReadBit() ? args.ReadUInt16() : 0;
                    if (count > PlayerDatabase.MaxFormationSize) return null;
                    for (int i = 0; i < count; i++)
                    {
                        ReadName(args);
                        uint solt = args.ReadUInt32(), serial = args.ReadUInt32();
                        if (solt == 0 && serial == 0) continue; // empty slot
                        if (characterOf(solt, serial) is not { } character || team.Contains(character)) return null;
                        team.Add(character);
                    }
                    description = $"team {index}: [{string.Join(", ", team)}]";
                    break;
                }
                case ServerActiveCharacterFormationFn:
                    description = $"activate team {index}";
                    active = index;
                    break;
                case ServerSetFormationNameFn:
                {
                    string name = args.ReadBit() ? ReadText(args) : "";
                    if (name.Length > MaxNameLength) return null;
                    description = $"team {index}: renamed";
                    teams[index] = teams[index] with { Name = name };
                    break;
                }
                case ServerSetFormationPersistentFn:
                    teams[index] = teams[index] with { Persistent = args.ReadBit() }; // bool parameters have no presence bit
                    description = $"team {index}: persistent={teams[index].Persistent}";
                    break;
                default:
                    return null;
            }

            if (args.Position != end || teams[active].Characters.Count == 0) return null;
            return new State(teams, active);
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    // RPC parameters start with a presence bit; an absent one has its default value.
    static int ReadInt(BitReader r) => r.ReadBit() ? r.ReadInt32() : 0;

    static void ReadName(BitReader r)
    {
        if (r.ReadBit()) { r.ReadPackedUInt32(); return; }
        ReadText(r);
        r.ReadUInt32();
    }

    static string ReadText(BitReader r)
    {
        int length = r.ReadInt32();
        if (length == 0) return "";
        if (length is < -1024 or > 1024) throw new InvalidDataException("RPC string is too long.");
        // FString: positive = one byte per character, negative = UTF-16; both include the terminator.
        return (length > 0
            ? System.Text.Encoding.Latin1.GetString(r.ReadBytes(length))
            : System.Text.Encoding.Unicode.GetString(r.ReadBytes(-length * 2))).TrimEnd('\0');
    }
}
