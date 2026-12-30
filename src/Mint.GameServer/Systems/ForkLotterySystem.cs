using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.World;
using Bytes = Mint.GameServer.Systems.VehicleSystem.Bytes;

namespace Mint.GameServer.Systems;

/// <summary>
/// Fork lotteries (F-208). There is no capture: requests and answers come from the senders and the reader of HTGame.exe
/// (RVA 0x8466B10), and the rules from the pool table and the texts of the game.
/// </summary>
internal static class ForkLotterySystem
{
    public const int RequestFn = 673, ReplyFn = 305;
    // EForkLotteryMsgCToS and EForkLotteryMsgSToC: the same numbers both ways.
    const int Lottery = 0, Guarantee = 1, HistorySize = 2, HistoryPage = 3, SelectPool = 4;
    /// <summary>Game text: an S in 6 purchases of 10 Forks at most. The 80 of the promoted one is in the table.</summary>
    const int SLimit = 60, ALimit = 10;
    const int Reason = 27; // the one of the ten-roll of the boards; not captured here

    public static Outcome? Handle(GameDataManager data, PlayerProfile player, int channel, int function, RpcReader args, DateTimeOffset now, Random random) =>
        channel == 4 && function == RequestFn ? Handle(data, player, args, now, new GachaSystem.Lot(random)) : null;

    internal static Outcome Handle(GameDataManager data, PlayerProfile player, RpcReader args, DateTimeOffset now, GachaSystem.Lot lot)
    {
        int type = args.Enum(3);
        var values = GachaSystem.Values(args);
        var gacha = GachaSystem.State(player);
        var state = gacha.Forks ?? new GachaForks();
        switch (type)
        {
            case Lottery: return Buy(data, player, GachaSystem.Name(values, 0), state, now, lot);
            case Guarantee:
                return data.Lottery.Forks.TryGetValue(GachaSystem.Name(values, 0), out var asked)
                    ? new Outcome(player, "Fork guarantee", [GuaranteeMessage(asked, state)]) : Outcome.Refuse("unknown Fork lottery");
            case HistorySize: return new Outcome(player, "Fork history", [Reply(HistorySize, Wrapper.Int32(GachaSystem.Pages(History(gacha).Count)))]);
            case HistoryPage:
            {
                int page = GachaSystem.Int(values, 0);
                var rows = History(gacha).Skip((Math.Max(1, page) - 1) * GachaSystem.PageSize).Take(GachaSystem.PageSize).ToList();
                return new Outcome(player, $"Fork history page {page}", [Reply(HistoryPage, Wrapper.Int32(page), new Wrapper(36, GachaSystem.Join(rows, r =>
                    new Bytes().Text(r.ItemId).Text(r.Pool).Raw(BitConverter.GetBytes(r.Ticks))), "FForkLotteryRecordData"))]);
            }
            case SelectPool:
            {
                string pool = GachaSystem.Name(values, 0), chosen = GachaSystem.Name(values, 1);
                if (!data.Lottery.Forks.ContainsKey(pool) || !data.Lottery.Forks.ContainsKey(chosen)) return Outcome.Refuse($"unknown Fork lottery {pool}/{chosen}");
                return new Outcome(player with { Gacha = gacha with { Forks = state with { Selected = chosen } } }, $"Fork lottery {chosen} chosen",
                    [Reply(SelectPool, Wrapper.Name(pool), Wrapper.Name(chosen))]);
            }
            default: return Outcome.Refuse($"Fork lottery request {type} is not known");
        }
    }

    static Outcome Buy(GameDataManager data, PlayerProfile player, string id, GachaForks state, DateTimeOffset now, GachaSystem.Lot lot)
    {
        if (!data.Lottery.Forks.TryGetValue(id, out var pool)) return Outcome.Refuse($"unknown Fork lottery {id}");
        if (GachaSystem.Pay(player, [pool.LimitCurrency, pool.Currency], pool.Price) is not { } after) return Outcome.Refuse("not enough Fork lottery keys");

        var forks = new List<(string Id, bool IsNew)>();
        var extra = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < pool.Count; i++)
        {
            (string fork, string quality, state) = Take(data, pool, state, lot);
            forks.Add((fork, !GachaSystem.HasFork(after, fork)));
            var gained = new List<RewardSystem.Reward> { new(fork, 1) };
            foreach (var item in pool.Extra.GetValueOrDefault(quality) ?? [])
            {
                extra[item.ItemId] = extra.GetValueOrDefault(item.ItemId) + item.Amount;
                gained.Add(new(item.ItemId, item.Amount));
            }
            after = RewardSystem.Apply(data, after, gained);
        }
        var gacha = GachaSystem.State(player);
        after = after with { Gacha = gacha with { Forks = state, History = GachaSystem.Remember(gacha.History,
            [.. forks.Select(f => new GachaPull(true, f.Id, 0, 0, [], pool.Id, "None", now.LocalDateTime.Ticks))], now) } };

        var messages = new List<Outgoing>
        {
            Reply(Lottery, new Wrapper(36, GachaSystem.Join(forks, f => new Bytes().Text(f.Id).Int(1).Byte(f.IsNew ? (byte)1 : (byte)0)), "FForkLotteryAwardInfo"),
                Awards([.. extra.Select(e => (e.Key, e.Value))]), Wrapper.Name(pool.Id), Wrapper.Name(state.Selected ?? "None")),
            GuaranteeMessage(pool, state),
        };
        ProgressionSystem.AddStacks(messages, player, after, Reason);
        return new Outcome(after, $"{pool.Id}: {string.Join(", ", forks.Select(f => f.Id))}", messages);
    }

    /// <summary>
    /// One Fork. Every group of the drop is a quality. The counters give an A at least every 10 Forks, an S every 60 and the
    /// promoted S every 80: together they give the probabilities that the game publishes (checked by gacha-check).
    /// </summary>
    internal static (string Fork, string Quality, GachaForks State) Take(GameDataManager data, ForkPool pool, GachaForks state, GachaSystem.Lot lot)
    {
        string Quality(DropGroupRow row) => data.Progression.Items.GetValueOrDefault(data.DropSequences[row.SequenceId][0].ItemId)?.Quality ?? "";
        var rows = data.DropGroups[pool.Drop];
        var next = state with { SinceA = state.SinceA + 1, SinceS = state.SinceS + 1, SinceUp = state.SinceUp + 1, Total = state.Total + 1 };
        bool up = next.SinceUp >= pool.UpGuarantee;
        var row = up || next.SinceS >= SLimit ? rows.First(r => Quality(r) == "ORANGE")
            : rows[lot.Pick([.. rows.Select(r => (r.SequenceId, r.Weight))])];
        if (Quality(row) == "BLUE" && next.SinceA >= ALimit) row = rows.First(r => Quality(r) == "PURPLE");
        var options = data.DropSequences[row.SequenceId].Where(s => !up || pool.Up.Contains(s.ItemId, StringComparer.OrdinalIgnoreCase)).ToList();
        string fork = GachaSystem.Canonical(data, options[lot.Pick([.. options.Select(o => (o.ItemId, (double)o.Weight))])].ItemId);
        string quality = Quality(row);
        if (quality == "PURPLE") next = next with { SinceA = 0 };
        if (quality == "ORANGE") next = next with { SinceS = 0 };
        if (pool.Up.Contains(fork, StringComparer.OrdinalIgnoreCase)) next = next with { SinceUp = 0 };
        return (fork, quality, next);
    }

    /// <summary>Purchases left for an S, an A and the promoted S; the client shows the numbers as they come.</summary>
    static StateRpc GuaranteeMessage(ForkPool pool, GachaForks state)
    {
        int Left(int limit, int since) => Math.Max(1, (limit - since + pool.Count - 1) / pool.Count);
        return Reply(Guarantee, Wrapper.Int32(Left(SLimit, state.SinceS)), Wrapper.Int32(1), Wrapper.Int32(Left(pool.UpGuarantee, state.SinceUp)));
    }

    static List<GachaPull> History(PlayerGacha gacha) => [.. (gacha.History ?? []).Where(p => p.Fork).Reverse()];

    /// <summary>TArray of FAwardInfo {UniqueID, ItemID, Amount, bHiddenAmount, bIsReplaceItem, ExtraItemNetInfo, AwardItemType}; the two structures go empty.</summary>
    internal static Wrapper Awards(IReadOnlyList<(string Id, long Amount)> items) => new(36, GachaSystem.Join(items, i => new Bytes().Text("None").Text(i.Id)
        .Raw(BitConverter.GetBytes(i.Amount)).Byte(0).Byte(0).Text("None").Text("EItemType::ITEM_TYPE_NONE")), "FAwardInfo");

    static StateRpc Reply(int type, params Wrapper[] values) => new(ReplyFn, w =>
    {
        w.Raw.WriteBit(type != 0);
        if (type != 0) w.Raw.WriteBits((ulong)type, 3);
        w.Wrappers(values);
    });
}
