using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Mint.Protocol.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Affinity with the characters and phone chats (F-212). The client names what the player did (a gift, a sentence read, an
/// answer chosen) and the server moves the chat. Formats and order come from the 27/12 captures, re-encoded in likeability-check.
/// </summary>
internal static class LikeabilitySystem
{
    public const int RequestFn = 693, ReplyFn = 328;
    // ELikeabilityShipMsgCToS
    const int GiftRequest = 4, OptionRequest = 8, NextRequest = 9, RewardRequest = 11, HourRequest = 12, ChatRequest = 13, ReadRequest = 14, OpenRequest = 15, OpenItemRequest = 16, GroupRequest = 25, ManyGiftsRequest = 28;
    // ELikeabilityShipMsgSToC
    const int AddedReply = 1, ListReply = 2, UpdateReply = 3, NewReply = 5, GiftCountReply = 7, OpenReply = 10, RewardReply = 15, ChatUpdateReply = 16, NoticeReply = 17,
        ChatReply = 19, ReadReply = 20, GroupReply = 27, KeepsakeReply = 28;
    const int GiftReason = 2017, RewardReason = 37; // reasons of the two official inventory notices
    const string PhoneFunction = "LikeabilityChat";

    static readonly StringComparison Ids = StringComparison.OrdinalIgnoreCase;
    static bool Same(string a, string b) => a.Equals(b, Ids);
    internal static PlayerLikeability State(PlayerProfile player) => player.Likeability ?? PlayerLikeability.Empty;

    /// <summary>Photos and mementos of a character: the phone album keeps them, they never reach the bag.</summary>
    internal static bool IsKeepsake(GameDataManager data, string id) => id.StartsWith("Friendship_", Ids) && data.Progression.Items.GetValueOrDefault(id) is { AutoUse: true };

    // ---- affinity ----

    internal static IReadOnlyList<LikeabilityRole> Roles(GameDataManager data, PlayerProfile player)
    {
        var saved = State(player).Roles ?? [];
        return [.. (player.Characters ?? []).Select(c => data.Likeability.RoleOf(c.CharacterId)).OfType<AffinityRole>().DistinctBy(r => r.Id)
            .Select(r => saved.FirstOrDefault(s => Same(s.RoleId, r.Id)) ?? new LikeabilityRole(r.Id, 0, r.FirstLevel))];
    }

    static PlayerProfile With(PlayerProfile player, LikeabilityRole role)
    {
        var state = State(player);
        return player with { Likeability = state with { Roles = [.. (state.Roles ?? []).Where(r => !Same(r.RoleId, role.RoleId)), role] } };
    }

    /// <summary>The gifts of each day are counted apart, from the same hour as the daily tasks.</summary>
    static PlayerProfile NewDay(PlayerProfile player, DateTimeOffset now)
    {
        var state = State(player);
        long day = ShopSystem.PeriodStart("Daily", now);
        return state.GiftDay == day ? player
            : player with { Likeability = state with { GiftDay = day, Roles = state.Roles?.Select(r => r with { Gifts = 0 }).ToList() } };
    }

    /// <summary>The value starts again at each level (official: level 3 with 610, level 4 with 3240).</summary>
    static LikeabilityRole Raise(PlayerProfile player, AffinityRole info, LikeabilityRole role, int points)
    {
        int value = role.Value + points, level = role.Level;
        while (level < info.Levels.Count && value >= info.Levels[level].Needed && info.Levels[level].Quests.All(q => QuestSystem.IsDone(player, q)))
            value -= info.Levels[level++].Needed;
        return role with { Value = value, Level = level };
    }

    /// <summary>Counter of all the gifts given to someone; those of the day are in the role.</summary>
    public const string GiftsGiven = "Gift:";

    internal static Outcome Give(GameDataManager data, PlayerProfile player, string roleId, string itemId, DateTimeOffset now) =>
        Give(data, player, roleId, [(itemId, 1)], now);

    /// <summary>Gifts given so far to everybody, those without a limit too.</summary>
    public static long Given(PlayerProfile player) =>
        (TycoonSystem.Of(player).Counts ?? new Dictionary<string, long>()).Where(c => c.Key.StartsWith(GiftsGiven, StringComparison.Ordinal)).Sum(c => c.Value);
    const int MaxGifts = 100_000;
    /// <summary>
    /// Several gifts at once (ServerLikeabilityBatchSendGift, sent by 0x999E570): character, gifts and how many of each.
    /// Each one follows the rules of a single gift; those that are left when the last level or the limit of the day is reached stay in the bag.
    /// </summary>
    internal static Outcome Give(GameDataManager data, PlayerProfile player, string roleId, IReadOnlyList<(string Item, int Amount)> gifts, DateTimeOffset now)
    {
        if (gifts.Count == 0 || gifts.Any(g => g.Amount <= 0) || gifts.Sum(g => (long)g.Amount) > MaxGifts) return Outcome.Refuse("no valid amount of gifts");
        player = NewDay(player, now);
        foreach (var group in gifts.GroupBy(g => g.Item, StringComparer.OrdinalIgnoreCase))
        {
            if (!data.Likeability.Gifts.ContainsKey(group.Key)) return Outcome.Refuse($"{group.Key} is not a gift");
            if (RewardSystem.Spend(player, [new(group.Key, group.Sum(g => (long)g.Amount))]) is null) return Outcome.Refuse($"{group.Key} is not owned");
        }
        if (Roles(data, player).FirstOrDefault(r => Same(r.RoleId, roleId)) is not { } role) return Outcome.Refuse($"no affinity with {roleId}");
        var info = data.Likeability.Roles[role.RoleId];
        if (role.Level >= info.Levels.Count) return Outcome.Refuse($"{role.RoleId} is at the last level");

        int today = Roles(data, player).Sum(r => r.Gifts), total = 0, count = 0;
        bool liked = false;
        var after = role;
        var given = new List<RewardSystem.Reward>();
        foreach (var (itemId, amount) in gifts)
        {
            var gift = data.Likeability.Gifts[itemId];
            bool special = gift.Special.TryGetValue(role.RoleId, out int points);
            if (!special) points = gift.Points;
            int done = 0;
            for (; done < amount && after.Level < info.Levels.Count; done++)
            {
                if (!gift.Unlimited && (after.Gifts >= data.Likeability.GiftsPerRole || today >= data.Likeability.GiftsPerDay)) break;
                if (!gift.Unlimited) today++;
                after = Raise(player, info, after with { Gifts = after.Gifts + (gift.Unlimited ? 0 : 1) }, points);
                total += points;
            }
            if (done == 0) continue;
            liked |= special;
            count += done;
            given.Add(new(itemId, done));
        }
        if (count == 0) return Outcome.Refuse("no gifts left today");

        var paid = given.Aggregate(player, (p, g) => RewardSystem.Spend(p, [g])!);
        var updated = TycoonSystem.Add(With(paid, after), GiftsGiven + role.RoleId, count);
        var messages = new List<Outgoing>
        {
            Reply(GiftCountReply, Wrapper.Int32(today)),
            Reply(UpdateReply, One(after)),
            Added(role, after, total),
            Reply(UpdateReply, One(after), Wrapper.Bool(true), Wrapper.Bool(liked)),
        };
        ProgressionSystem.AddStacks(messages, player, paid, GiftReason);
        return new Outcome(updated, $"{string.Join(", ", given.Select(g => g.Amount == 1 ? g.ItemId : $"{g.Amount} x {g.ItemId}"))} for {role.RoleId}: affinity {after.Level}, {after.Value} points", messages);
    }

    public static bool Knows(GameDataManager data, PlayerProfile player, string roleId) => Roles(data, player).Any(r => Same(r.RoleId, roleId));

    /// <summary>A keepsake goes to its album, never to the bag.</summary>
    public static PlayerProfile Keep(PlayerProfile player, string itemId, List<Outgoing> messages)
    {
        var state = State(player);
        if ((state.Keepsakes ?? []).Contains(itemId, StringComparer.OrdinalIgnoreCase)) return player;
        messages.Add(Reply(KeepsakeReply, Wrapper.Name(itemId)));
        return player with { Likeability = state with { Keepsakes = [.. state.Keepsakes ?? [], itemId] } };
    }

    /// <summary>Affinity that does not come from a gift.</summary>
    public static (PlayerProfile Player, IReadOnlyList<Outgoing> Messages)? Gain(GameDataManager data, PlayerProfile player, string roleId, int points)
    {
        if (Roles(data, player).FirstOrDefault(r => Same(r.RoleId, roleId)) is not { } role) return null;
        if (role.Level >= data.Likeability.Roles[role.RoleId].Levels.Count) return (player, []);
        var after = Raise(player, data.Likeability.Roles[role.RoleId], role, points);
        return (With(player, after), [Reply(UpdateReply, One(after)), Added(role, after, points)]);
    }

    static Outcome Reward(GameDataManager data, PlayerProfile player, string roleId, int level, Random random)
    {
        if (Roles(data, player).FirstOrDefault(r => Same(r.RoleId, roleId)) is not { } role) return Outcome.Refuse($"no affinity with {roleId}");
        var info = data.Likeability.Roles[role.RoleId];
        if (level < 1 || level > role.Level || level > info.Levels.Count) return Outcome.Refuse($"{roleId} has not reached level {level}");
        if ((role.Rewards & 1 << level) != 0) return Outcome.Refuse($"{roleId}: reward of level {level} already taken");
        if (info.Levels[level - 1].DropId is not { } drop || RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is not { } rewards)
            return Outcome.Refuse($"{roleId}: level {level} has no known reward");

        var after = role with { Rewards = role.Rewards | 1 << level };
        var updated = With(player, after);
        var messages = new List<Outgoing> { Reply(RewardReply, Wrapper.Name(role.RoleId), Wrapper.Int32(level), Taken(info, after)) };
        foreach (var keepsake in rewards.Where(r => IsKeepsake(data, r.ItemId)))
        {
            var state = State(updated);
            if ((state.Keepsakes ?? []).Contains(keepsake.ItemId, StringComparer.OrdinalIgnoreCase)) continue;
            updated = updated with { Likeability = state with { Keepsakes = [.. state.Keepsakes ?? [], keepsake.ItemId] } };
            messages.Add(Reply(KeepsakeReply, Wrapper.Name(keepsake.ItemId)));
        }
        if (rewards.Where(r => !IsKeepsake(data, r.ItemId)).ToList() is { Count: > 0 } items)
        {
            var paid = RewardSystem.Apply(data, updated, items);
            messages.Add(ProgressionSystem.Popup(items));
            ProgressionSystem.AddStacks(messages, updated, paid, RewardReason);
            updated = paid;
        }
        return new Outcome(updated, $"{roleId}: reward of affinity level {level}", messages);
    }

    // ---- chats ----

    static LikeabilityChat? Chat(PlayerProfile player, string id) => State(player).Chats?.FirstOrDefault(c => Same(c.ChatId, id));

    /// <summary>The player has read this sentence: it is before the last of its chat, or the last one and read.</summary>
    public static bool WasRead(GameDataManager data, PlayerProfile player, string itemId) =>
        data.Likeability.Items.TryGetValue(itemId, out var item) && Chat(player, item.ChatId) is { } chat && chat.Items.Contains(itemId, StringComparer.OrdinalIgnoreCase) &&
        (chat.Read || !Same(chat.Items[^1], itemId));

    static PlayerProfile With(PlayerProfile player, LikeabilityChat chat)
    {
        var state = State(player);
        var chats = (state.Chats ?? []).ToList();
        int at = chats.FindIndex(c => Same(c.ChatId, chat.ChatId));
        if (at >= 0) chats[at] = chat; else chats.Add(chat);
        return player with { Likeability = state with { Chats = chats } };
    }

    /// <summary>Contacts of the phone: their open chats in the order they came, and the marks of those with a story.</summary>
    internal static IReadOnlyList<Group> Contacts(GameDataManager data, PlayerProfile player) =>
        [.. (State(player).Chats ?? []).GroupBy(c => data.Likeability.Groups.GetValueOrDefault(c.ChatId, c.ChatId), StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            var open = g.Where(c => !c.Closed).ToList();
            var marked = open.Where(c => c.Flag >= 0).ToList();
            return new Group(g.Key, (open.FirstOrDefault() ?? g.Last()).ChatId, [.. marked.Select(c => c.ChatId)], [.. marked.Select(c => c.Flag)], [.. open.Select(c => c.ChatId)]);
        })];

    internal sealed record Group(string Id, string Last, IReadOnlyList<string> Marked, IReadOnlyList<int> Marks, IReadOnlyList<string> Open);

    /// <summary>A sentence reaches the phone: the first of a chat (<paramref name="notice"/>) or the next of one that is open.</summary>
    static PlayerProfile Show(GameDataManager data, PlayerProfile player, ChatItem item, List<Outgoing> messages, DateTimeOffset now, bool notice)
    {
        var chat = Chat(player, item.ChatId) ?? new LikeabilityChat(item.ChatId, []);
        chat = chat with
        {
            Items = [.. chat.Items, item.Id], Read = false, Closed = false, Ticks = notice || chat.Ticks == 0 ? now.Ticks : chat.Ticks,
            Flag = item.Flag < LikeabilityTables.CancelFlag ? item.Flag : chat.Flag,
        };
        player = With(player, chat);
        if (notice) player = player with { Likeability = State(player) with { Announced = item.Id } };
        // The end of some chats replaces others: they leave the phone and new ones take their place.
        foreach (string hidden in item.HideChats)
            if (!Same(hidden, item.ChatId) && Chat(player, hidden) is { Closed: false } old) player = With(player, old with { Closed = true, Flag = -1 });
        foreach (var (id, items) in item.Refresh)
            if (items.Count > 0) player = With(player, new LikeabilityChat(id, items, Read: false, Ticks: now.Ticks));

        string group = data.Likeability.Groups.GetValueOrDefault(item.ChatId, item.ChatId);
        messages.Add(Reply(notice ? NoticeReply : ChatUpdateReply, Wrapper.Name(group), Wrapper.Name(chat.ChatId), Wrapper.Name(item.Id), One(chat), List(Contacts(data, player))));
        // Official: the quest is accepted when its sentence arrives, before it is read (K111501).
        if (item.QuestId is { } quest) player = QuestSystem.Accept(data, player, quest, messages);
        return player;
    }

    /// <summary>A sentence comes now, or waits for its moment.</summary>
    static PlayerProfile Push(GameDataManager data, PlayerProfile player, ChatItem item, List<Outgoing> messages, DateTimeOffset now, bool notice, bool atOnce = false)
    {
        if (atOnce || item.Push == ChatPush.Immediately) return Show(data, player, item, messages, now, notice);
        var state = State(player);
        long due = item.Push switch
        {
            ChatPush.NextDay => ShopSystem.PeriodStart("Daily", now) + 86400,
            ChatPush.Delay => now.ToUnixTimeSeconds() + (long)Math.Ceiling(item.Delay),
            _ => 0,
        };
        return player with { Likeability = state with { Pending = [.. state.Pending ?? [], new LikeabilityPush(item.Id, notice, state.Day + item.Day, due)] } };
    }

    /// <summary>Is there any sentence whose moment does not depend on the game clock and has come?</summary>
    public static bool HasDue(PlayerProfile player, DateTimeOffset now) =>
        (player.Likeability?.Pending ?? []).Any(p => p.DueUnixSeconds > 0 && p.DueUnixSeconds <= now.ToUnixTimeSeconds());

    /// <summary>Sentences that were waiting and whose moment has come.</summary>
    public static Outcome? Due(GameDataManager data, PlayerProfile player, DateTimeOffset now, bool entering = false)
    {
        var state = State(player);
        bool Ready(LikeabilityPush p) => !data.Likeability.Items.TryGetValue(p.ItemId, out var item) || item.Push switch
        {
            ChatPush.SwitchScene => entering,
            ChatPush.GameTime => state.Day > p.Day || (state.Day == p.Day && state.Hour >= item.Hour),
            _ => p.DueUnixSeconds <= now.ToUnixTimeSeconds(),
        };
        var ready = (state.Pending ?? []).Where(Ready).ToList();
        if (ready.Count == 0) return null;
        player = player with { Likeability = state with { Pending = [.. state.Pending!.Except(ready)] } };
        var messages = new List<Outgoing>();
        foreach (var push in ready)
            if (data.Likeability.Items.TryGetValue(push.ItemId, out var item)) player = Show(data, player, item, messages, now, push.Notice);
        return new Outcome(player, $"phone: {string.Join(", ", ready.Select(p => p.ItemId))}", messages);
    }

    /// <summary>
    /// Hour of the game world, sent by the client each time it changes. It only goes back when a day ends; the story also moves
    /// it one or two hours back, which is not a new day.
    /// </summary>
    static Outcome Hour(GameDataManager data, PlayerProfile player, int hour, DateTimeOffset now)
    {
        if (hour is < 0 or > 23) return Outcome.Refuse($"hour {hour}");
        var state = State(player);
        player = player with { Likeability = state with { Hour = hour, Day = state.Day + (state.Hour - hour > 2 ? 1 : 0) } };
        return Due(data, player, now) is { } due ? due : new Outcome(player, $"game hour {hour}", []);
    }

    /// <summary>The chat that offers a quest names that same quest: it cannot ask for it to be finished, only to be available.</summary>
    internal static bool Met(GameDataManager data, PlayerProfile player, ChatItem item) => item.Conditions.All(c =>
        c.OnLevel ? Roles(data, player).Any(r => Same(r.RoleId, c.Id) && r.Level >= c.Value)
        : QuestSystem.IsDone(player, c.Id) || (data.World.QuestChats.GetValueOrDefault(c.Id)?.Offer is { } offer && Same(offer, item.Id) && QuestSystem.IsOffered(data, player, c.Id)));

    /// <summary>
    /// Chats that the account should have by now and has not received. The tables name four origins: a finished quest, a quest in
    /// progress, a quest that a chat offers, and a level of affinity. They explain the 38 chats of the official accounts.
    /// </summary>
    static IEnumerable<ChatItem> Missing(GameDataManager data, PlayerProfile player)
    {
        var state = State(player);
        var known = new HashSet<string>((state.Chats ?? []).SelectMany(c => c.Items).Concat((state.Pending ?? []).Select(p => p.ItemId)), StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        var chats = data.World.QuestChats;
        var done = (player.CompletedQuests ?? []).AsEnumerable();
        if (player.TutorialSkipped) done = chats.Keys.Where(q => QuestSystem.IsDone(player, q)).Order(StringComparer.OrdinalIgnoreCase).Union(done, StringComparer.OrdinalIgnoreCase);
        foreach (string quest in done)
            if (chats.TryGetValue(quest, out var after)) names.AddRange(after.OnFinish);
        foreach (var quest in player.Quests ?? [])
            if (chats.TryGetValue(quest.QuestId, out var active) && active.OnAccept is { } accepted) names.Add(accepted);
        if (FunctionUnlockSystem.UnlockedFunctions(data, player).Contains(PhoneFunction))
        {
            names.AddRange(chats.Where(q => q.Value.Offer is not null && QuestSystem.IsOffered(data, player, q.Key)).Select(q => q.Value.Offer!));
            foreach (var role in Roles(data, player))
            {
                var info = data.Likeability.Roles[role.RoleId];
                names.AddRange(info.Levels.Take(role.Level).Select(l => l.ChatItemId).OfType<string>());
                names.AddRange(info.Chats.Where(c => role.Level > c.Level || (role.Level == c.Level && role.Value >= c.Value)).Select(c => c.ChatItemId));
            }
        }
        return names.Where(known.Add).Select(n => data.Likeability.Items.GetValueOrDefault(n)).OfType<ChatItem>().Where(i => Met(data, player, i));
    }

    /// <summary>After every change of the account: affinity with new characters, and the chats that the change brings.</summary>
    public static Outcome AfterChange(GameDataManager data, PlayerProfile before, Outcome outcome, DateTimeOffset now)
    {
        if (outcome.Player is not { } after || data.Likeability.Roles.Count == 0 || (ReferenceEquals(before.Characters, after.Characters) && ReferenceEquals(before.Quests, after.Quests) &&
            ReferenceEquals(before.CompletedQuests, after.CompletedQuests) && ReferenceEquals(before.Likeability?.Roles, after.Likeability?.Roles) && before.RoleLevel == after.RoleLevel)) return outcome;
        var messages = outcome.Messages.ToList();
        var known = Roles(data, before).Select(r => r.RoleId).ToHashSet();
        messages.AddRange(Roles(data, after).Where(r => !known.Contains(r.RoleId)).Select(r => Reply(NewReply, One(r))));
        foreach (var item in Missing(data, after).ToList()) after = Push(data, after, item, messages, now, notice: true);
        return outcome with { Player = after, Messages = messages };
    }

    /// <summary>
    /// The player enters: chats that were waiting for that, and those of the story played before Mint had a phone. They need no
    /// messages: they go in the properties of the account (<see cref="Properties"/>).
    /// </summary>
    public static PlayerProfile Enter(GameDataManager data, PlayerProfile player, DateTimeOffset now)
    {
        if (player.Sandbox || data.Likeability.Roles.Count == 0) return player;
        bool first = player.Likeability is null;
        player = NewDay(player, now);
        player = Due(data, player, now, entering: true)?.Player ?? player;
        foreach (var item in Missing(data, player).ToList()) player = Push(data, player, item, [], now, notice: true, atOnce: first);
        return player;
    }

    static Outcome? Next(GameDataManager data, PlayerProfile player, string itemId, int? option, DateTimeOffset now)
    {
        if (!data.Likeability.Items.TryGetValue(itemId, out var item)) return Outcome.Refuse($"unknown sentence {itemId}");
        if (Chat(player, item.ChatId) is not { Closed: false } chat || !Same(chat.Items[^1], itemId)) return Outcome.Refuse($"{itemId} is not the last sentence of its chat");
        if (option is null && item.Options.Count > 0) return Outcome.Refuse($"{itemId} waits for an answer");
        if (option is { } chosen && (chosen < 0 || chosen >= item.Options.Count)) return Outcome.Refuse($"{itemId} has no answer {chosen}");
        if ((option is { } o ? item.Options[o] : item.Next) is not { } id || !data.Likeability.Items.TryGetValue(id, out var next)) return Outcome.Refuse($"{itemId} is the end of its chat");
        if ((State(player).Pending ?? []).Any(p => Same(p.ItemId, id))) return Outcome.Refuse($"{id} comes later");
        var messages = new List<Outgoing>();
        return new Outcome(Push(data, player, next, messages, now, notice: false), $"chat {next.ChatId}: {next.Id}", messages);
    }

    static Outcome Read(GameDataManager data, PlayerProfile player, string chatId, string itemId, DateTimeOffset now, Random random)
    {
        if (Chat(player, chatId) is not { } chat || !Same(chat.Items[^1], itemId) || !data.Likeability.Items.TryGetValue(itemId, out var item)) return Outcome.Refuse($"{itemId} is not the last sentence of {chatId}");
        if (chat.Read) return Outcome.Refuse($"{itemId} already read");
        var messages = new List<Outgoing>();
        // The first bool only came true in the last chat announced, the first time it was read.
        bool announced = Same((State(player).Announced ?? ""), itemId);
        bool ended = item.Next is null && item.Options.Count == 0, marked = chat.Flag >= 0;
        chat = ended ? chat with { Read = true, Closed = true, Flag = -1, Ticks = 0 } : chat with { Read = true };
        player = With(player, chat);
        if (announced) player = player with { Likeability = State(player) with { Announced = null } };
        if (ended && item.RoleId is { } roleId && Roles(data, player).FirstOrDefault(r => Same(r.RoleId, roleId)) is { } role)
        {
            messages.Add(Reply(UpdateReply, One(role)));
            messages.Add(Added(role, role, 0));
        }
        // A sentence for another moment starts to wait when the one before is read.
        if (item.Next is { } id && item.Options.Count == 0 && data.Likeability.Items.TryGetValue(id, out var next) && next.Push != ChatPush.Immediately)
            player = Push(data, player, next, messages, now, notice: true);
        messages.Add(Reply(ReadReply, List(Contacts(data, player)), Wrapper.Name(chat.ChatId), Wrapper.Bool(announced), Wrapper.Bool(ended && marked), Wrapper.Name(item.Id),
            Wrapper.Name(data.Likeability.Groups.GetValueOrDefault(chat.ChatId, chat.ChatId)), One(chat)));
        if (item.DropId is { } drop && RewardSystem.Resolve(data, drop, player.RoleLevel, AppraisalSystem.Current(data, player), random) is { Count: > 0 } rewards)
        {
            var paid = RewardSystem.Apply(data, player, rewards);
            messages.Add(ProgressionSystem.Popup(rewards));
            ProgressionSystem.AddStacks(messages, player, paid, RewardReason);
            player = paid;
        }
        return new Outcome(player, $"chat {chat.ChatId}: {item.Id} read", messages);
    }

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now, Random random)
    {
        if (channel != 4 || function != RequestFn) return null;
        int type = args.Int32();
        var values = GachaSystem.Values(args);
        string Name(int i) => GachaSystem.Name(values, i);
        switch (type)
        {
            case GiftRequest: return Give(data, player, Name(0), Name(1), now);
            case ManyGiftsRequest: return Give(data, player, Name(0), Gifts(values), now);
            case RewardRequest: return Reward(data, player, Name(0), GachaSystem.Int(values, 1), random);
            case HourRequest: return Hour(data, player, GachaSystem.Int(values, 0), now);
            case OptionRequest: return Next(data, player, Name(0), GachaSystem.Int(values, 1), now);
            case NextRequest: return Next(data, player, Name(0), null, now);
            case ReadRequest: return Read(data, player, Name(1), Name(2), now, random);
            case ChatRequest:
                return Chat(player, Name(0)) is { } asked ? new Outcome(player, $"chat {asked.ChatId} opened", [Reply(ChatReply, Wrapper.Name(asked.ChatId), Wrapper.Names(asked.Items))])
                    : Outcome.Refuse($"no chat {Name(0)}");
            case GroupRequest:
            {
                var chats = (State(player).Chats ?? []).Where(c => !c.Closed && Same(data.Likeability.Groups.GetValueOrDefault(c.ChatId, c.ChatId), Name(0))).ToList();
                return new Outcome(player, $"phone contact {Name(0)}", [Reply(GroupReply, Wrapper.Name(Name(0)), Tagged(chats))]);
            }
            case OpenRequest:
            {
                var contact = Contacts(data, player).FirstOrDefault(g => Same(g.Id, Name(0)));
                return (contact?.Marked.FirstOrDefault() ?? contact?.Open.FirstOrDefault()) is not { } chat ? Outcome.Refuse($"{Name(0)} has no open chat")
                    : new Outcome(player, $"phone opened at {chat}", [Reply(OpenReply, Wrapper.Name(chat))]);
            }
            case OpenItemRequest:
                // The V key of the notice names a sentence, not a contact (ServerOpenChatByChatItemID).
                return data.Likeability.Items.TryGetValue(Name(0), out var sentence) && Chat(player, sentence.ChatId) is { } told
                    ? new Outcome(player, $"phone opened at {told.ChatId} by {Name(0)}", [Reply(OpenReply, Wrapper.Name(told.ChatId))])
                    : Outcome.Refuse($"sentence {Name(0)} is not in an open chat");
            default: return Outcome.Refuse($"affinity request {type} ({string.Join(", ", values.Select(v => v.Type))}) is not known");
        }
    }

    static List<(string Item, int Amount)> Gifts(IReadOnlyList<Wrapper> values)
    {
        if (values.Count != 3 || values[1] is not { Type: 36, TypeName: "FName" } names || values[2] is not { Type: 36, TypeName: "int32" } amounts)
            throw new InvalidDataException($"gifts as {string.Join(", ", values.Select(v => $"{v.Type} {v.TypeName}"))}");
        using var items = new BinaryReader(new MemoryStream(names.Data));
        using var counts = new BinaryReader(new MemoryStream(amounts.Data));
        int count = items.ReadInt32();
        if (count is < 0 or > 300 || counts.ReadInt32() != count) throw new InvalidDataException($"{count} gifts");
        var gifts = new List<(string, int)>();
        for (int i = 0; i < count; i++)
        {
            int length = items.ReadInt32();
            if (length is < 2 or > 256) throw new InvalidDataException($"gift name of {length}");
            gifts.Add((System.Text.Encoding.UTF8.GetString(items.ReadBytes(length)).TrimEnd('\0'), counts.ReadInt32()));
        }
        return gifts;
    }

    // ---- messages ----

    internal static StateRpc Reply(int type, params Wrapper[] values) => new(ReplyFn, w => w.Int32(type).Wrappers(values));
    static StateRpc Added(LikeabilityRole before, LikeabilityRole after, int points) =>
        Reply(AddedReply, Wrapper.Name(after.RoleId), Wrapper.Int32(points), Wrapper.Int32(before.Value), Wrapper.Int32(after.Value), Wrapper.Int32(before.Level), Wrapper.Int32(after.Level));

    /// <summary>Affinity with every character, when entering.</summary>
    public static StateRpc Login(GameDataManager data, PlayerProfile player) =>
        Reply(ListReply, Wrapper.Name("None"), Many("FLikeabilityInfo", Roles(data, player), Write));

    /// <summary>Contacts and mementos: properties of the account that go with those of <see cref="AppearanceSystem"/>.</summary>
    public static IEnumerable<(string Name, Action<BitWriter> Value)> Properties(GameDataManager data, PlayerProfile player)
    {
        yield return ("LikeabilityChatGroupSaveDataArray", w => WriteContacts(w, Contacts(data, player)));
        yield return ("LikeabilityGiftItemArray", w => WriteNames(w, State(player).Keepsakes ?? []));
    }

    internal static void WriteContacts(BitWriter w, IReadOnlyList<Group> contacts)
    {
        w.WriteUInt16((ushort)contacts.Count);
        foreach (var g in contacts)
        {
            RpcWriter.RawName(w, g.Id);
            RpcWriter.RawName(w, g.Last);
            WriteNames(w, g.Marked);
            w.WriteUInt16((ushort)g.Marks.Count);
            foreach (int mark in g.Marks) w.WriteInt32(mark);
            WriteNames(w, g.Open);
            w.WriteBit(true); // bNeedShow
        }
    }
    static void WriteNames(BitWriter w, IReadOnlyList<string> names)
    {
        w.WriteUInt16((ushort)names.Count);
        foreach (string name in names) RpcWriter.RawName(w, name);
    }

    internal static Wrapper One(LikeabilityRole role) => new(38, Write(role).ToArray(), "FLikeabilityInfo");
    internal static Wrapper One(LikeabilityChat chat) => new(38, Write(chat).ToArray(), "FLikeabilityChatSaveData");
    internal static Wrapper List(IReadOnlyList<Group> contacts) => Many("FLikeabilityChatGroupSaveData", contacts, Write);
    static Wrapper Taken(AffinityRole info, LikeabilityRole role) =>
        new(36, new Bytes().Int(info.Levels.Count).Raw([.. Enumerable.Range(1, info.Levels.Count).Select(l => (byte)(role.Rewards >> l & 1))]).ToArray(), "bool");
    static Wrapper Many<T>(string type, IReadOnlyList<T> values, Func<T, Bytes> write) => new(36, Array(values, write).ToArray(), type);
    static Bytes Array<T>(IReadOnlyList<T> values, Func<T, Bytes> write)
    {
        var b = new Bytes().Int(values.Count);
        foreach (var value in values) b.Append(write(value));
        return b;
    }
    static Bytes Names(IReadOnlyList<string> names) => Array(names, n => new Bytes().Text(n));

    // {id, value, level, gifts of today, favourite, quest, story quest, gifts, rewards taken, city invitations}
    static Bytes Write(LikeabilityRole r) => new Bytes().Text(r.RoleId).Int(r.Value).Int(r.Level).Int(r.Gifts).Byte(0).Text("None").Text("None").Int(0)
        .Append(r.Rewards == 0 ? new Bytes().Int(0) : new Bytes().Int(RewardLevels).Raw([.. Enumerable.Range(1, RewardLevels).Select(l => (byte)(r.Rewards >> l & 1))])).Int(0);
    const int RewardLevels = 10;

    static Bytes Write(LikeabilityChat c) => new Bytes().Text(c.ChatId).Text(c.Items[^1]).Text(StateName(c)).Byte(0).Int(c.Flag).Raw(BitConverter.GetBytes(c.Ticks));
    static string StateName(LikeabilityChat c) => $"ELikeabilityChatState::{(c.Read ? "Readed" : "Unread")}";
    static Bytes Write(Group g) => new Bytes().Text(g.Id).Text(g.Last).Append(Names(g.Marked)).Append(Array(g.Marks, m => new Bytes().Int(m))).Append(Names(g.Open)).Byte(1);

    /// <summary>The chats of one contact travel with the names of their fields.</summary>
    internal static Wrapper Tagged(IReadOnlyList<LikeabilityChat> chats) => new(38, Array(chats, c => new Bytes()
        .Tag("ChatID", new Bytes().Text(c.ChatId), "NameProperty", 0)
        .Tag("LastChatItemID", new Bytes().Text(c.Items[^1]), "NameProperty", 0)
        .Tag("State", new Bytes().Text(StateName(c)), "ByteProperty", 1, "ELikeabilityChatState", 1, "/Script/HTGame", 0)
        .Tag("bForceRefresh", new Bytes(), "BoolProperty", 0)
        .Tag("ChatFlagIndex", new Bytes().Int(c.Flag), "IntProperty", 0)
        .Tag("ActiveTime", new Bytes().Raw(BitConverter.GetBytes(c.Ticks)), "Int64Property", 0)
        .Text("None")).ToArray(), "FArrayLikeabilityChatSaveData");
}
