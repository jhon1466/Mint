using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Layouts saved for the camps (F-257): up to three for each one. Messages 56 to 59 of the rooms, and the names in 812.
/// The texts of the client are "CP1" (pieces) and "CT1" (places): rows separated by 0x1E and fields by 0x1F.
/// </summary>
internal static class CampSystem
{
    public const string Table = "CampFurnitureRec";
    public const int Save = 56, Use = 57, Remove = 58, Recover = 59, SetNameFn = 812, FlagFn = 813, NameFn = 425, ResultFn = 233;
    const int Plans = 3, PlaceReason = 0x7F1, StoreReason = 0x3B, MaxRows = 10_000, MaxName = 64;
    const char Next = '\x1E', Field = '\x1F';
    /// <summary>What a piece may move when it is put on the ground of another place (RVA 0xA0EDF20).</summary>
    const double Aside = 1, Height = 1001, Small = 0.001, Near = 0.1;

    /// <summary>Where the client wants a piece. Without <paramref name="Ground"/> it does not fit.</summary>
    readonly record struct Spot(string Item, Place At, Place? Ground);

    static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static CampPlan? Plan(PlayerProfile player, string room, int index) => (HomeSystem.Of(player).Camps ?? []).FirstOrDefault(c => Same(c.Room, room) && c.Index == index);
    static PlayerProfile With(PlayerProfile player, CampPlan plan) => HomeSystem.With(player, HomeSystem.Of(player) with
    {
        Camps = [.. (HomeSystem.Of(player).Camps ?? []).Where(c => !(Same(c.Room, plan.Room) && c.Index == plan.Index)), .. plan.Pieces is null && plan.Name.Length == 0 ? [] : new[] { plan }],
    });
    /// <summary>The pieces of a room that plans touch: the special ones stay as they are.</summary>
    static List<PlacedFurniture> Layout(GameDataManager data, PlayerProfile player, string room) =>
        [.. HomeSystem.Of(player).Placed.Where(p => Same(p.Room, room) && !data.Homes.Special.ContainsKey(p.Item))];

    public static (string, Action<BitWriter>) Names(PlayerProfile player) => ("CampPlanNames", w =>
    {
        var named = (HomeSystem.Of(player).Camps ?? []).Where(c => c.Name.Length > 0).ToList();
        w.WriteUInt16((ushort)named.Count);
        foreach (var plan in named)
        {
            RpcWriter.RawName(w, plan.Room);
            w.WriteInt32(plan.Index);
            WriteText(w, plan.Name);
        }
    });

    static void WriteText(BitWriter w, string text)
    {
        bool ascii = text.All(char.IsAscii);
        byte[] bytes = (ascii ? Encoding.UTF8 : Encoding.Unicode).GetBytes(text + "\0");
        w.WriteInt32(ascii ? bytes.Length : -bytes.Length / 2);
        w.WriteBytes(bytes);
    }

    public static Outcome SetName(PlayerProfile player, string room, int index, string wanted, string name)
    {
        if (index is < 1 or > Plans || room.Length == 0 || !Same(room, wanted) || !HomeSystem.Owns(player, room)) return Outcome.Refuse($"name for plan {index} of {wanted}");
        if (name.Length == 0) return new Outcome(player, "a plan without a name", [HomeSystem.Notice("ui_name_empty")]);
        if (name.Length > MaxName) return new Outcome(player, "the name of the plan is too long", [HomeSystem.Notice("ui_name_too_long")]);
        if (name.Any(char.IsControl)) return new Outcome(player, "the name of the plan is not valid", [HomeSystem.Notice("ui_naming_illegal")]);
        var after = With(player, (Plan(player, room, index) ?? new CampPlan(room, index)) with { Name = name });
        return new Outcome(after, $"plan {index} of {room} has a name", [new StateRpc(NameFn, w => w.Int32(index).Text(room).Text(name)), EventSystem.Property(Names(after))]);
    }

    /// <param name="room">The own house where the player is, or empty.</param>
    public static Outcome Handle(GameDataManager data, PlayerProfile player, int type, IReadOnlyList<Wrapper> values, string room)
    {
        int index = type == Recover ? 0 : GachaSystem.Int(values, 0), request = type switch { Save => GachaSystem.Int(values, 2), Use => GachaSystem.Int(values, 3), Recover => GachaSystem.Int(values, 1), _ => 0 };
        string asked = HomeSystem.Word(values, type == Recover ? 0 : 1);
        Outcome Result(PlayerProfile after, bool done, string said, string rows = "", int skipped = 0, string failure = "None", IReadOnlyList<Outgoing>? before = null) => new(after, said,
        [
            .. before ?? [],
            new StateRpc(ResultFn, w => w.Int32(type).Int32(index).Bool(done).Text(asked).Int32(request).Text(rows).Int32(skipped).Name(failure)),
        ]);
        Outcome No(string why, string failure = "None") => Result(player, false, $"camp plan {index}: {why}", failure: failure);

        if (room.Length == 0 || !Same(room, asked) || type != Recover && index is < 1 or > Plans) return No($"not possible in {asked}");
        var here = Layout(data, player, room);
        switch (type)
        {
            case Save:
                return Result(With(player, (Plan(player, room, index) ?? new CampPlan(room, index)) with { Room = room, Pieces = here }), true, $"camp plan {index} of {room}: {here.Count} pieces saved");
            case Remove:
                return Result(Plan(player, room, index) is { } old ? With(player, old with { Pieces = null }) : player, true, $"camp plan {index} of {room} removed");
            case Use:
            {
                var saved = Plan(player, room, index)?.Pieces is { Count: > 0 } known ? known.ToList() : ReadPieces(data, HomeSystem.Word(values, 2), room);
                if (saved is not { Count: > 0 } || ReadSpots(HomeSystem.Word(values, 5)) is not { } spots || ReadPieces(data, HomeSystem.Word(values, 6), room) is not { } kept) return No("unknown content");
                if (spots.Count != saved.Count) return No($"{spots.Count} places for {saved.Count} pieces");
                var wanted = new List<PlacedFurniture>();
                foreach (var spot in spots)
                {
                    if (Take(saved, spot.Item, spot.At) is not { } piece || !Fits(spot)) return No($"{spot.Item} is not in the plan there");
                    if (spot.Ground is { } ground && !data.Homes.Special.ContainsKey(piece.Item)) wanted.Add(piece with { Room = room, At = HomeSystem.List(ground) });
                }
                int skipped = spots.Count - wanted.Count;

                // Everything goes back to the bag except what a guest is using.
                var gone = here.ToList();
                foreach (var piece in kept) Take(gone, piece.Item, HomeSystem.At(piece.At));
                var messages = new List<Outgoing>();
                var after = HomeSystem.Return(data, player, gone.SelectMany(HomeSystem.Contents));
                var placed = HomeSystem.Of(player).Placed.Where(p => !gone.Any(g => ReferenceEquals(g, p))).ToList();
                foreach (var piece in gone) after = AquariumSystem.Relocate(after, piece, null, messages);
                var used = placed.Select(HomeSystem.Key).ToHashSet();
                int missing = 0;
                foreach (var piece in wanted)
                {
                    if (placed.Count >= HomeSystem.MaxPlaced || !data.Homes.Furniture.TryGetValue(piece.Item, out var info) || !info.Room
                        || data.Homes.MaxCount.TryGetValue(info.Id, out int most) && placed.Count(p => Same(p.Item, info.Id)) >= most
                        || used.Contains(HomeSystem.Key(piece)) || Pay(after, piece.Item) is not { } paid) { missing++; continue; }
                    // What was on it only comes along if the player still has it.
                    var now = piece with { Used = "", Shelf = null };
                    if (piece.Used.Length > 0 && Pay(paid, piece.Used) is { } decorated) (paid, now) = (decorated, now with { Used = piece.Used });
                    var shelf = new Dictionary<int, string>();
                    foreach (var (at, figure) in piece.Shelf ?? new Dictionary<int, string>())
                        if (Pay(paid, figure) is { } filled) { paid = filled; shelf[at] = figure; }
                    if (shelf.Count > 0) now = now with { Shelf = shelf };
                    after = paid;
                    used.Add(HomeSystem.Key(now));
                    placed.Add(now);
                }
                after = HomeSystem.Placed(data, after, placed);
                ProgressionSystem.AddStacks(messages, player, after, PlaceReason);
                messages.Add(HomeSystem.State(data, after));
                return Result(after, true, $"camp plan {index} of {room}: {wanted.Count - missing} pieces placed, {skipped} do not fit, {missing} not owned", Write(data, Layout(data, after, room)), skipped, before: messages);
            }
            default:
            {
                // The ground changed: every piece moves to it, or goes to the bag if it does not fit.
                if (ReadSpots(HomeSystem.Word(values, 3)) is not { } spots || spots.Count != here.Count) return No("unknown places");
                var left = here.ToList();
                var moves = new Dictionary<PlacedFurniture, Place?>(ReferenceEqualityComparer.Instance);
                foreach (var spot in spots)
                {
                    if (Take(left, spot.Item, spot.At) is not { } piece || !Fits(spot)) return No($"{spot.Item} is not there");
                    moves[piece] = spot.Ground;
                }
                var messages = new List<Outgoing>();
                var gone = moves.Where(m => m.Value is null).Select(m => m.Key).ToList();
                var after = HomeSystem.Return(data, player, gone.SelectMany(HomeSystem.Contents));
                foreach (var piece in gone) after = AquariumSystem.Relocate(after, piece, null, messages);
                var placed = new List<PlacedFurniture>();
                foreach (var piece in HomeSystem.Of(player).Placed)
                {
                    if (!moves.TryGetValue(piece, out var ground)) { placed.Add(piece); continue; }
                    if (ground is not { } to) continue;
                    var moved = piece with { At = HomeSystem.List(to) };
                    if (HomeSystem.Key(moved) != HomeSystem.Key(piece)) after = AquariumSystem.Relocate(after, piece, moved.At, messages);
                    placed.Add(moved);
                }
                after = HomeSystem.Placed(data, after, placed);
                ProgressionSystem.AddStacks(messages, player, after, StoreReason);
                if (gone.Count > 0) messages.Add(HomeSystem.Notice("Multilingual_CampInvalidFurnitureStored"));
                messages.Add(HomeSystem.State(data, after));
                return Result(after, true, $"camp {room}: {gone.Count} pieces did not fit", Write(data, Layout(data, after, room)), before: messages);
            }
        }
    }

    static PlayerProfile? Pay(PlayerProfile player, string item) => RewardSystem.Spend(player, [new RewardSystem.Reward(item, 1)]);

    /// <summary>Takes from the list the piece with that name and place.</summary>
    static PlacedFurniture? Take(List<PlacedFurniture> from, string item, Place at)
    {
        int index = from.FindIndex(p => Same(p.Item, item) && Math.Abs(p.At[4] - at.X) <= Near && Math.Abs(p.At[5] - at.Y) <= Near && Math.Abs(p.At[6] - at.Z) <= Near);
        if (index < 0) return null;
        var piece = from[index];
        from.RemoveAt(index);
        return piece;
    }

    static bool Fits(Spot spot)
    {
        if (spot.Ground is not { } to) return true;
        var from = spot.At;
        double turn = Math.Abs(from.Qx * to.Qx + from.Qy * to.Qy + from.Qz * to.Qz + from.Qw * to.Qw);
        return Math.Abs(from.X - to.X) <= Aside && Math.Abs(from.Y - to.Y) <= Aside && Math.Abs(from.Z - to.Z) <= Height && turn >= 1 - Small
            && Math.Abs(from.Sx - to.Sx) <= Small && Math.Abs(from.Sy - to.Sy) <= Small && Math.Abs(from.Sz - to.Sz) <= Small;
    }

    static string Write(GameDataManager data, IEnumerable<PlacedFurniture> pieces) => "CP1" + string.Concat(pieces.Select(p =>
        Next + string.Join(Field, p.Item, HomeSystem.TypeOf(data, p.Item), p.Used, HomeSystem.ShelfText(p), HomeTables.Write(HomeSystem.At(p.At)))));

    static List<PlacedFurniture>? ReadPieces(GameDataManager data, string text, string room)
    {
        if (text.Length == 0 || text == "CP1") return [];
        var rows = text.Split(Next);
        if (rows[0] != "CP1" || rows.Length > MaxRows) return null;
        var pieces = new List<PlacedFurniture>();
        foreach (string row in rows.Skip(1))
        {
            var fields = row.Split(Field);
            if (fields.Length != 5 || HomeTables.Read(fields[4]) is not { } at) return null;
            var shelf = (fields[3].Length == 0 ? [] : HomeSystem.Listed(fields[3])).Where(s => s.Item2.Length > 0).DistinctBy(s => s.Item1).ToDictionary(s => s.Item1, s => s.Item2);
            pieces.Add(new PlacedFurniture(room, data.Homes.Furniture.GetValueOrDefault(fields[0])?.Id ?? fields[0], HomeSystem.List(at), fields[2] == "None" ? "" : fields[2], shelf.Count > 0 ? shelf : null));
        }
        return pieces;
    }

    static List<Spot>? ReadSpots(string text)
    {
        var rows = text.Split(Next);
        if (rows[0] != "CT1" || rows.Length > MaxRows) return null;
        var spots = new List<Spot>();
        foreach (string row in rows.Skip(1))
        {
            var fields = row.Split(Field);
            if (fields.Length != 3 || HomeTables.Read(fields[1]) is not { } at) return null;
            var ground = fields[2].Length > 0 ? HomeTables.Read(fields[2]) : null;
            if (fields[2].Length > 0 && ground is null) return null;
            spots.Add(new Spot(fields[0], at, ground));
        }
        return spots;
    }
}
