using System.Text.Json;
using System.Text.Json.Nodes;
using Mint.Database;
using Mint.GameServer.Data;

namespace Mint.GameServer.Systems;

/// <summary>What follows from a new account level: the menus it opens and the quests that waited for it.</summary>
internal static class AccountSystem
{
    /// <summary>
    /// Stores the protagonist (ERoleSex). An account that already played keeps everything: its protagonist becomes the
    /// chosen one, with the same level, Fork, teams and ability levels.
    /// </summary>
    public static PlayerProfile ChooseRole(GameDataManager data, PlayerProfile player, int sex)
    {
        if (sex < 0 || sex >= data.Protagonists.Count) throw new ArgumentOutOfRangeException(nameof(sex));
        string from = data.Protagonists[0], to = data.Protagonists[sex];
        if (from == to) return player with { Sex = sex };
        string Swap(string id) => id == from ? to : id;
        return player with
        {
            Sex = sex,
            Characters = player.Characters?.Select(c => c.CharacterId != from ? c : c with
            {
                CharacterId = to,
                Abilities = c.Abilities?.ToDictionary(a => data.MaleAbilities.GetValueOrDefault(a.Key, a.Key), a => a.Value),
            }).ToList(),
            Formation = player.Formation?.Select(Swap).ToList(),
            Formations = player.Formations?.Select(f => f with { Characters = f.Characters.Select(Swap).ToList() }).ToList(),
            ActiveCharacterId = player.ActiveCharacterId is { } active ? Swap(active) : null,
            Forks = player.Forks?.Select(f => f.CharacterId == from ? f with { CharacterId = to } : f).ToList(),
        };
    }

    /// <summary>ServerCharacterSexChange, without arguments. The client closes its session by itself and enters again (E-142).</summary>
    public const int SexChangeFn = 596;
    /// <summary>CharacterDataAsset.RoleSexChangeCoolDown, in hours.</summary>
    static readonly TimeSpan SexChangeWait = TimeSpan.FromHours(24);

    /// <summary>
    /// The other protagonist takes the place of the current one: same level, gear, teams, outfits, bonds and portrait, with the
    /// names of DT_RoleSexChangeDataTable. Null while the wait of the last change is not over.
    /// </summary>
    public static PlayerProfile? ChangeSex(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        var events = player.Events ?? PlayerEvents.Empty;
        if (data.SexSwaps.Count != 2 || events.SexChanged > 0 && now.UtcTicks - events.SexChanged < SexChangeWait.Ticks) return null;
        int sex = player.Sex == 1 ? 1 : 0;
        var (names, portraits) = data.SexSwaps[sex];
        // Keys such as "1051/Fashion_1051_1" are made of names too.
        string Name(string s) => s.StartsWith('/') ? s : string.Join('/', s.Split('/').Select(part => names.GetValueOrDefault(part, part)));
        JsonNode? Walk(JsonNode? node) => node switch
        {
            JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(Name(p.Key), Walk(p.Value)))),
            JsonArray a => new JsonArray([.. a.Select(Walk)]),
            JsonValue v when v.GetValueKind() == JsonValueKind.String => JsonValue.Create(Name(v.GetValue<string>())),
            _ => node?.DeepClone(),
        };
        T? Swap<T>(T? value) where T : class => value is null ? null : Walk(JsonSerializer.SerializeToNode(value)).Deserialize<T>();
        return player with
        {
            Sex = 1 - sex,
            Characters = Swap(player.Characters), Formation = Swap(player.Formation), Formations = Swap(player.Formations),
            ActiveCharacterId = player.ActiveCharacterId is { } active ? Name(active) : null,
            Forks = Swap(player.Forks), Modules = Swap(player.Modules), Likeability = Swap(player.Likeability),
            Avatar = player.Avatar is { } portrait ? portraits.GetValueOrDefault(portrait, portrait) : null,
            Events = Swap(events)! with { SexChanged = now.UtcTicks },
        };
    }

    /// <summary>A character won in the story joins the active team if there is room, as in the official account.</summary>
    static PlayerProfile JoinTeam(PlayerProfile before, PlayerProfile after)
    {
        var gained = (after.Characters ?? []).Select(c => c.CharacterId).Except((before.Characters ?? []).Select(c => c.CharacterId)).ToList();
        if (gained.Count == 0 || after.TutorialSkipped || after.Formations is not { Count: > 0 } teams) return after;
        var party = teams[after.ActiveFormation].Characters.Concat(gained).Distinct().Take(PlayerDatabase.MaxFormationSize).ToList();
        return after with
        {
            Formation = party,
            Formations = teams.Select((team, i) => i == after.ActiveFormation ? team with { Characters = party } : team).ToList(),
        };
    }

    public static Outcome AfterChange(GameDataManager data, PlayerProfile before, Outcome outcome, Random random)
    {
        outcome = Follow(data, before, outcome, random);
        if (outcome.Player is { } after)
        {
            var messages = outcome.Messages.ToList();
            SceneSystem.Follow(data, before, after, messages, DateTimeOffset.UtcNow);
            HomeSystem.Follow(data, before, after, messages);
            if (messages.Count > outcome.Messages.Count) outcome = outcome with { Messages = messages };
        }
        return ProgressionSystem.Complete(before, outcome);
    }

    static Outcome Follow(GameDataManager data, PlayerProfile before, Outcome outcome, Random random)
    {
        outcome = ItemUseSystem.Absorb(data, before, outcome, DateTimeOffset.UtcNow, random);
        outcome = FollowLevels(data, before, QuestSystem.FollowItems(data, before, QuestSystem.FollowChats(data, outcome, random), random), random);
        if (outcome.Player is not { Sandbox: false }) return AppearanceSystem.AfterChange(data, before, outcome);
        outcome = LikeabilitySystem.AfterChange(data, before, outcome, DateTimeOffset.Now);
        var after = outcome.Player!;
        var now = DateTimeOffset.UtcNow;
        var messages = outcome.Messages.ToList();
        after = AchievementSystem.Track(data, before, after, messages);
        after = DailySystem.Track(data, before, after, now);
        after = PassSystem.Track(data, before, after, now);
        after = TycoonSystem.Track(data, before, after, messages, random);
        EventSystem.Follow(data, before, after, messages);
        AppraisalSystem.Follow(data, before, after, messages);
        OpActivitySystem.Follow(data, before, after, messages, now);
        return AppearanceSystem.AfterChange(data, before, outcome with { Player = MailSystem.Deliver(data, after, now), Messages = messages });
    }

    static Outcome FollowLevels(GameDataManager data, PlayerProfile before, Outcome outcome, Random random)
    {
        if (outcome.Player is not { } after) return outcome;
        bool levelUp = after.RoleLevel > before.RoleLevel;
        if (!levelUp && after.CompletedQuests?.Count == before.CompletedQuests?.Count && TycoonSystem.Level(after) == TycoonSystem.Level(before) && TycoonSystem.Level(after, TycoonSystem.Pukaland) == TycoonSystem.Level(before, TycoonSystem.Pukaland)
            && StoreSystem.Of(after).Brands.Count == StoreSystem.Of(before).Brands.Count) return outcome;
        var messages = outcome.Messages.ToList();
        after = EventSystem.KeepPaidLevels(before, after); // the reward of a level is claimed in its own page (F-231)
        foreach (string function in FunctionUnlockSystem.UnlockedFunctions(data, after).Except(FunctionUnlockSystem.UnlockedFunctions(data, before)))
            messages.Add(new StateRpc(FunctionUnlockSystem.ClientFunctionUnlockFn, w => w.Name(function)));
        after = QuestSystem.StartTrial(data, after, messages);
        after = JoinTeam(before, after);
        if (!levelUp) return outcome with { Player = after, Messages = messages };
        after = QuestSystem.StartPending(data, after, messages);
        return outcome with { Player = after, Messages = messages, Description = $"{outcome.Description}; account level {before.RoleLevel} -> {after.RoleLevel}" };
    }
}
