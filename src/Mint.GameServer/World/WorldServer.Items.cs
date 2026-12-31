using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;

namespace Mint.GameServer.World;

/// <summary>Items whose effect is on the characters in the world: food and costumes (F-321).</summary>
public sealed partial class WorldServer
{
    /// <summary>The character named by the request, or the one being played.</summary>
    string? Eater(WorldSession session, PlayerProfile player, IReadOnlyList<Wrapper> parameters) =>
        session.FormationPawns.Select(p => p.CharacterId).FirstOrDefault(id => parameters.Any(p => p.Word == id))
        ?? session.FormationPawns.Select(p => p.CharacterId).FirstOrDefault(id => id == player.ActiveCharacterId) ?? session.FormationPawns.FirstOrDefault()?.CharacterId;

    Outcome? UseOnCharacter(WorldSession session, GameDataManager data, PlayerProfile player, PlayerItem item, long amount, IReadOnlyList<Wrapper> parameters)
    {
        if (data.Progression.Items.GetValueOrDefault(item.ItemId) is not { Uses: { Count: > 0 } uses } info) return null;
        var (heals, meals, costume) = (uses.Where(u => u.Kind == ItemUseKind.Heal).ToList(), uses.Where(u => u.Kind == ItemUseKind.Meal).ToList(), uses.FirstOrDefault(u => u.Kind == ItemUseKind.Costume));
        if (heals.Count == 0 && meals.Count == 0 && costume is null) return null;
        if (Eater(session, player, parameters) is not { } eater) return Outcome.Refuse($"{item.ItemId}: nobody in the world");
        double clock = FightClock(session);
        if (session.ItemReady.TryGetValue(item.ItemId, out double at) && clock < at) return Outcome.Refuse($"{item.ItemId} can be used in {at - clock:0.0} s");
        if (amount < 1 || amount > item.Amount || amount > 1 && heals.Count == 0) return Outcome.Refuse($"{item.ItemId} x{amount}");
        float max = _replicationOptions.GetCharacterStats(eater).Hp, health = session.Battle.HealthOf(eater, max);
        // Characters stop at 1 of health and never fall, so food that brings them back has nobody to help.
        if (info.Revives) return Outcome.Refuse($"{item.ItemId}: nobody has fallen");
        if (meals.Count == 0 && costume is null && health >= max) return Outcome.Refuse($"{item.ItemId}: {eater} is not hurt");
        var paid = info.Spent ? RewardSystem.Spend(player, [new(item.ItemId, amount)]) : player;
        if (paid is null) return Outcome.Refuse($"{item.ItemId} x{amount}");
        var messages = new List<Outgoing> { ItemUseSystem.Used(item, amount, parameters) };
        ProgressionSystem.AddStacks(messages, player, paid, QuickBarSystem.UseReason);
        if (info.Cooldown > 0)
        {
            session.ItemReady[item.ItemId] = clock + info.Cooldown;
            if (paid.Items!.FirstOrDefault(i => i.Serial == item.Serial) is { } left) messages.Add(new ItemNotice(QuickBarSystem.CooldownNotice, new CoolingItem(left, clock + info.Cooldown), Wrapper.Double(clock + info.Cooldown)));
        }
        _ = ApplyUseAsync(session, eater, heals.Sum(h => h.Add + h.Mult * max) * amount, meals, costume);
        return new Outcome(paid, $"{item.ItemId} x{amount} used by {eater}", messages);
    }

    async Task ApplyUseAsync(WorldSession session, string eater, float heal, IReadOnlyList<ItemUse> meals, ItemUse? costume)
    {
        try
        {
            if (heal > 0) await HealAsync(session, eater, heal);
            foreach (var meal in meals)
            {
                _replicationOptions.Meals.Eat(meal, Environment.TickCount64);
                _ = DigestAsync(session, eater, meal);
            }
            if (costume is null || session.FormationPawns.FirstOrDefault(p => p.CharacterId == eater) is not { } pawn) return;
            bool on = session.Abilities.Values.FirstOrDefault(a => a.Pawn == pawn.ActorGuid)?.BuffOf(costume.Target) is null;
            await ChangeParkEffectsAsync(session, pawn.ActorGuid, [costume.Target], give: on);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] item: {ex.GetType().Name}: {ex.Message}"); }
    }

    async Task HealAsync(WorldSession session, string characterId, float points)
    {
        float max = _replicationOptions.GetCharacterStats(characterId).Hp, health = Math.Min(max, session.Battle.HealthOf(characterId, max) + points);
        session.Battle.SetHealth(characterId, health, max);
        await SendHealthAsync(session, characterId, health);
    }

    /// <summary>What a meal does while it lasts. It counts real time, also with the game stopped (CalcOfflineTime).</summary>
    async Task DigestAsync(WorldSession session, string eater, ItemUse meal)
    {
        try
        {
            bool recover = meal.Target == "Rec", stats = meal.Target is "Atk" or "Def" or "CritBase" or "CritDamageBase";
            if (stats) await RefreshPartyStatsAsync(session, CancellationToken.None);
            var wait = TimeSpan.FromSeconds(recover && meal.Period > 0 ? meal.Period : 0.5);
            while (IsConnected(session) && _replicationOptions.Meals.Has(meal, Environment.TickCount64))
            {
                await Task.Delay(wait);
                if (recover && IsConnected(session)) await HealAsync(session, eater, meal.Add);
            }
            if (stats && IsConnected(session)) await RefreshPartyStatsAsync(session, CancellationToken.None);
        }
        catch (Exception ex) { log($"[{session.Endpoint}] meal: {ex.GetType().Name}: {ex.Message}"); }
    }

    /// <summary>A fight ends the costumes of the park (BUFF_ENTER_BATTLE of their own effects).</summary>
    async Task TakeOffCostumesAsync(WorldSession session)
    {
        if (_replicationOptions.GameData is not { } data) return;
        foreach (var state in session.Abilities.Values)
            if (data.Progression.Costumes.Where(c => state.BuffOf(c) is not null).ToList() is { Count: > 0 } worn) await ChangeParkEffectsAsync(session, state.Pawn, worn, give: false);
    }
}
