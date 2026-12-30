using System.Text;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Songs of the player: the radio of the vehicles, the walkman and the record player at home (F-271). All of them stay silent
/// until the server says which songs there are. Every answer brings the whole list, each song with its mark of favourite.
/// </summary>
internal static class MusicSystem
{
    public const int RequestFn = 726, ReplyFn = 372;
    // What the client asks (0 owned, 1 favourites, 2 mark, 3 unmark) and what it is told (0 list, 1 new songs, 2 marked, 3 unmarked).
    const int AskSongs = 0, AskLiked = 1, Like = 2, Unlike = 3;
    const int Songs = 0, NewSongs = 1, Liked = 2, Unliked = 3;
    const int UseReason = 2001;

    static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    /// <summary>Those that everybody has, then those won, in the order of the table.</summary>
    public static IReadOnlyList<string> Owned(GameDataManager data, PlayerProfile player)
    {
        var won = (player.Events?.Songs ?? []).ToHashSet(Ids);
        return [.. data.Progression.Songs.Where(s => s.Listed && (s.Free || won.Contains(s.Id))).Select(s => s.Id)];
    }

    static StateRpc List(GameDataManager data, PlayerProfile player, int type)
    {
        var liked = (player.Events?.LikedSongs ?? []).ToHashSet(Ids);
        var values = Owned(data, player).SelectMany(id => new[] { Wrapper.Name(id), Wrapper.Bool(liked.Contains(id)) }).ToArray();
        return new StateRpc(ReplyFn, w => { if (type == 0) w.Default(); else w.Int32(type); w.Wrappers(values); });
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args)
    {
        if (channel != 4 || function != RequestFn) return null;
        int type = args.Int32();
        var values = GachaSystem.Values(args);
        if (type == AskSongs) return new Outcome(player, "songs of the player", [List(data, player, Songs)]);
        if (type == AskLiked) return new Outcome(player, "favourite songs", [List(data, player, Liked)]);
        if (type is not (Like or Unlike)) return Outcome.Refuse($"music request {type} is not known");
        string asked = GachaSystem.Name(values, 0);
        if (Owned(data, player).FirstOrDefault(s => Ids.Equals(s, asked)) is not { } song) return Outcome.Refuse($"song {asked} is not owned");
        var events = player.Events ?? PlayerEvents.Empty;
        var rest = (events.LikedSongs ?? []).Where(s => !Ids.Equals(s, song));
        var after = player with { Events = events with { LikedSongs = type == Like ? [.. rest, song] : [.. rest] } };
        return new Outcome(after, $"song {song} {(type == Like ? "marked" : "unmarked")}", [List(data, after, type == Like ? Liked : Unliked)]);
    }

    /// <summary>A record is used from the bag: it is spent and its songs stay. Null when the item is not a record.</summary>
    public static Outcome? Use(GameDataManager data, PlayerProfile player, PlayerItem item, long amount, IReadOnlyList<Wrapper> parameters)
    {
        if (!data.Progression.Records.TryGetValue(item.ItemId, out var songs)) return null;
        var events = player.Events ?? PlayerEvents.Empty;
        var fresh = songs.Except(events.Songs ?? [], Ids).ToList();
        if (fresh.Count == 0) return new Outcome(player, $"{item.ItemId}: its songs are already active", [Notice("sys_music_already_activated", [])]);
        if (amount != 1 || RewardSystem.Spend(player, [new(item.ItemId, 1)]) is not { } paid) return Outcome.Refuse($"{item.ItemId} x{amount}");
        var after = paid with { Events = events with { Songs = [.. events.Songs ?? [], .. fresh] } };
        var messages = new List<Outgoing>
        {
            new PlayerComponentRpc(PlayerComponent.Inventory, QuickBarSystem.UsedFn, w => w.Name(item.ItemId).Int64(amount).Wrappers([.. parameters]).Bool(false).Int32(UseReason)),
        };
        ProgressionSystem.AddStacks(messages, player, after, UseReason);
        messages.Add(Notice("sys_active_music", [.. fresh.Select(id => data.Progression.Songs.FirstOrDefault(s => Ids.Equals(s.Id, id))?.Title ?? id)]));
        messages.Add(List(data, after, NewSongs));
        return new Outcome(after, $"{item.ItemId} used: {string.Join(", ", fresh)}", messages);
    }

    /// <summary>The two notices of the game's own code (RVA 0x7D6E1B0, 0x84FBB10): text, what goes in it, and where it shows.</summary>
    static StateRpc Notice(string key, IReadOnlyList<string> inside) => new(AppearanceSystem.MessageFn, w =>
    {
        w.Text(key);
        if (inside.Count == 0) w.Default();
        else
        {
            w.Raw.WriteBit(true);
            w.Raw.WriteUInt16((ushort)inside.Count);
            foreach (string text in inside)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(text + "\0");
                w.Raw.WriteInt32(bytes.Length);
                w.Raw.WriteBytes(bytes);
            }
        }
        w.Name("Common");
    });
}
