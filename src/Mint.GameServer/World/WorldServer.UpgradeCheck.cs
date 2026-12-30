using System.Net;
using System.Net.Sockets;
using Mint.Database;
using Mint.GameServer.Data;
using Mint.GameServer.Systems;
using Mint.Protocol.World;

namespace Mint.GameServer.World;

public sealed partial class WorldServer
{
    /// <summary>Offline check of upgrades and shops: client request -> stored account -> packets to a loopback socket.</summary>
    internal static async Task<bool> RunUpgradeCheckAsync(GameDataManager data, Action<string> log)
    {
        string path = Path.Combine(Path.GetTempPath(), $"mint-upgrade-{Guid.NewGuid():N}.json");
        using var sink = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var failures = new List<string>();
        void Expect(bool ok, string what) { if (!ok) failures.Add(what); }
        try
        {
            PlayerDatabase Open() => new("0,0,0|0,0,0|1,1,1", "/Game/X.X_C", path, starter: RewardSystem.DefaultStarter);
            var options = new WorldReplicationOptions { GameData = data, Database = Open() };
            options.SetPlayerUid("check");
            var lines = new List<string>();
            var server = new WorldServer(0, lines.Add, options) { _udp = udp };
            string hero = RewardSystem.DefaultStarter.CharacterId, ability = data.CharacterAbilities[hero][0].SkillId;
            var stages = data.Progression.Breakthroughs;
            string pack = data.Progression.Characters[hero].BreakthroughPack;
            options.GetPlayerProfile();

            // Enough of everything these requests cost, except where a refusal is expected.
            var stock = new List<RewardSystem.Reward>
            {
                new("CharacterUpMaterial_lv1", 1), new("CharacterUpMaterial_lv2", 24), new("WeaponUpMaterial_lv1", 1), new("WeaponUpMaterial_lv3", 1),
                new("Gold", 5_000_000), new("Fons", 1000), new("fork_PaperPlane", 1),
            };
            stock.AddRange(stages[$"{pack}_1"].Cost.Where(c => !c.ItemId.Equals("gold", StringComparison.OrdinalIgnoreCase)).Select(c => new RewardSystem.Reward(c.ItemId, c.Amount)));
            options.Database.Update("check", p => RewardSystem.Apply(data, p, stock));

            PlayerProfile Player() => options.GetPlayerProfile()!;
            PlayerCharacter Hero() => Player().Characters!.Single(c => c.CharacterId == hero);
            long Has(string id) => Player().Items!.FirstOrDefault(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0;
            uint Serial(string id) => Player().Items!.First(i => i.ItemId.Equals(id, StringComparison.OrdinalIgnoreCase)).Serial;

            var session = new WorldSession((IPEndPoint)sink.Client.LocalEndPoint!, new ControlSessionState(1, 1, 1, new byte[16]), 1)
            {
                Roster = options.GetOwnedCharacters(), Formations = options.GetFormations(), ActivePawnGuid = 6,
                FormationPawns = [new FormationPawnEntry(5, 6, hero, 1, 1)],
            };
            session.PawnSubobjects[6] = (1000, 1002, 1004);
            var router = new WorldRpcRouter(lines.Add, onRequest: server.HandleRequestAsync);
            int sequence = 0;
            async Task<int> Call(int function, Action<RpcWriter> args, int copies = 1)
            {
                byte[] packet = ClientRpcCheck.BuildRequest(4, ++sequence, function, CharacterSystem.PlayerStateFunctionCount, args);
                for (int i = 0; i < copies; i++) await router.DispatchPacketAsync(session, packet);
                await Task.Delay(15);
                int sent = 0;
                while (sink.Available > 0) { sent++; Expect((await sink.ReceiveAsync()).Buffer.Length <= 1200, $"packet size fn={function}"); }
                return sent;
            }
            Action<RpcWriter> Feed(uint solt, uint serial, bool wide, params (string Id, long Amount)[] cards) => w =>
                w.ItemId(solt, serial).Materials(cards.Select(c => (InventorySystem.StackSolt, Serial(c.Id), c.Amount)).ToList(), wide);

            // Same operation as the official capture: 101000 exp takes level 1 to the limit (20) and the rest is lost.
            long gold = Has("Gold");
            Expect(await Call(ProgressionSystem.CharacterUpgradeFn, Feed(1, 1, true, ("CharacterUpMaterial_lv1", 1), ("CharacterUpMaterial_lv2", 20)), copies: 3) > 4, "upgrade messages");
            Expect(Hero() is { Level: 20, Exp: 0 } && Has("Gold") == gold - 25250 && Has("CharacterUpMaterial_lv2") == 4, $"character upgrade {Hero().Level}/{Hero().Exp}");
            Expect(options.GetCharacterStats(hero).Hp > 1250, "attributes after upgrade");
            Expect(await Call(ProgressionSystem.CharacterUpgradeFn, Feed(1, 1, true, ("CharacterUpMaterial_lv2", 1))) == 0 && Has("CharacterUpMaterial_lv2") == 4, "upgrade above the limit");
            Expect(await Call(ProgressionSystem.CharacterBreakthroughFn, w => w.ItemId(1, 1)) == 0 && Hero().BreakthroughLevel == 0, "breakthrough without world level");
            options.Database.Update("check", p => p with { RoleLevel = 10 });
            Expect(await Call(ProgressionSystem.CharacterBreakthroughFn, w => w.ItemId(1, 1)) > 2 && Hero().BreakthroughLevel == 1, "breakthrough");
            Expect(await Call(ProgressionSystem.BreakthroughRewardFn, w => w.ItemId(1, 1).Int32(1)) >= 3 && Has("DiceNormal") == 1, "breakthrough reward");
            Expect(await Call(ProgressionSystem.BreakthroughRewardFn, w => w.ItemId(1, 1).Int32(1)) == 0 && Has("DiceNormal") == 1, "reward claimed twice");
            await Call(ProgressionSystem.CharacterUpgradeFn, Feed(1, 1, true, ("CharacterUpMaterial_lv2", 1)));
            Expect(Hero() is { Level: 20, Exp: 5000 }, "partial level");
            Expect(await Call(ProgressionSystem.CharacterUpgradeFn, Feed(1, 1, true, ("CharacterUpMaterial_lv2", 99))) == 0 && Has("CharacterUpMaterial_lv2") == 3, "more cards than owned");

            // 10500 exp: level 12 and 1970 left, as in the capture.
            await Call(ProgressionSystem.ForkStrengthenFn, Feed(InventorySystem.ForkSolt, 1, false, ("WeaponUpMaterial_lv1", 1), ("WeaponUpMaterial_lv3", 1)));
            Expect(Player().Forks!.Single(f => f.Serial == 1) is { Level: 12, Exp: 1970 }, "Fork upgrade");
            uint spare = Player().Forks!.Single(f => f.Serial != 1).Serial;
            Expect(await Call(ProgressionSystem.ForkStarFn, w => w.ItemId(InventorySystem.ForkSolt, 1).Materials([(InventorySystem.ForkSolt, 1u, 1L)], false)) == 0, "Fork consumed by itself");
            Expect(await Call(ProgressionSystem.ForkChangeFn, w => w.ItemId(1, 1).ItemId(InventorySystem.ForkSolt, spare)) >= 3 &&
                options.GetFork(hero)!.Serial == spare && Player().Forks!.Single(f => f.Serial == 1).CharacterId is null, "Fork change");

            // Abilities need the breakthrough of their row and its materials.
            Expect(await Call(ProgressionSystem.AbilityUpgradeFn, w => w.ItemId(1, 1).Name(ability)) == 0, "ability without breakthrough");
            var row = data.Progression.Abilities[(hero, ability)][1];
            options.Database.Update("check", p => RewardSystem.Apply(data, p with { Characters = [p.Characters![0] with { BreakthroughLevel = 6 }] },
                row.Cost.Select(c => new RewardSystem.Reward(c.ItemId, c.Amount)).ToList()));
            Expect(await Call(ProgressionSystem.AbilityUpgradeFn, w => w.ItemId(1, 1).Name(ability)) >= 2 && Hero().AbilityLevel(ability) == 2, "ability upgrade");
            Expect(row.Cost.Count(c => Has(c.ItemId) == 0) == row.Cost.Count - 1, "ability cost");

            // City and passive abilities start unlearned (E-27).
            foreach (string learned in data.Progression.Abilities.Keys.Where(k => k.Character == hero && k.Ability != ability && (PlayerCharacter.IsCityAbility(k.Ability) || PlayerCharacter.IsPassiveAbility(k.Ability))).Select(k => k.Ability))
            {
                var first = data.Progression.Abilities[(hero, learned)][0];
                Expect(Hero().AbilityLevel(learned) == 0, $"{learned} starts at 0");
                options.Database.Update("check", p => RewardSystem.Apply(data, p, first.Cost.Select(c => new RewardSystem.Reward(c.ItemId, c.Amount)).ToList()));
                Expect(await Call(ProgressionSystem.AbilityUpgradeFn, w => w.ItemId(1, 1).Name(learned)) >= 2 && Hero().AbilityLevel(learned) == 1, $"{learned} learned");
            }
            Expect(Hero().Abilities!.Keys.Count(PlayerCharacter.IsPassiveAbility) == 2 && Hero().Abilities!.Keys.Any(PlayerCharacter.IsCityAbility), "city and passive abilities");

            // Awakening unlocks the effects in order.
            Expect(await Call(ProgressionSystem.CharacterAwakenFn, w => w.ItemId(1, 1).Name("Effect1")) == 0, "awakening without items");
            options.Database.Update("check", p => RewardSystem.Apply(data, p, data.Progression.Characters[hero].AwakenCost.Select(c => new RewardSystem.Reward(c.ItemId, c.Amount)).ToList()));
            Expect(await Call(ProgressionSystem.CharacterAwakenFn, w => w.ItemId(1, 1).Name("Effect6")) == 0, "awakening out of order");
            Expect(await Call(ProgressionSystem.CharacterAwakenFn, w => w.ItemId(1, 1).Name("Effect1")) >= 4 && Hero().AwakenLevel == 1, "awakening");

            // Shop: 300 Fons buy a pack that opens into 1000 gold; the second request exceeds the balance.
            gold = Has("Gold");
            Action<RpcWriter> Buy(string shop, string good, long amount) => w => w.Name(shop).Name(good).Int64(amount).Bool(true).Default();
            Expect(await Call(ShopSystem.BuyFn, Buy("FonsLimitTimeShop8", "FonsLimitTimeShop1_186", 1), copies: 2) >= 4 && Has("Fons") == 700 && Has("Gold") == gold + 1000, $"purchase Fons={Has("Fons")} gold={Has("Gold") - gold}");
            Expect(await Call(ShopSystem.BuyFn, Buy("FonsLimitTimeShop8", "FonsLimitTimeShop1_186", 3)) == 0 && Has("Fons") == 700, "purchase without balance");
            Expect(await Call(ShopSystem.BuyFn, Buy("ItemShop", "FonsLimitTimeShop1_186", 1)) == 0, "good of another shop");
            Expect(await Call(ShopSystem.BuyFn, Buy("FonsLimitTimeShop8", "FonsLimitTimeShop1_186", -1)) == 0 && Has("Fons") == 700, "negative amount");
            options.Database.Update("check", p => RewardSystem.Apply(data, p, [new("Dice_ticket_02", 1000)]));
            Expect(await Call(ShopSystem.BuyFn, Buy("LostPieceShop", "LostPieceShop_20", 7)) > 0 && Has("Dice_ticket_02") == 979, "limited good");
            Expect(await Call(ShopSystem.BuyFn, Buy("LostPieceShop", "LostPieceShop_20", 1)) == 0 && Has("Dice_ticket_02") == 979, "weekly limit");
            Expect(await Call(ShopSystem.QueryLimitsFn, _ => { }) == 1, "bought amounts");
            Expect(ShopSystem.PeriodStart("Weekly", DateTimeOffset.Parse("2026-12-27T10:00Z")) == DateTimeOffset.Parse("2026-12-21T00:00Z").ToUnixTimeSeconds(), "week start");

            var before = Player();
            options.Database = Open();
            Expect(Differences(before, Player()) == "", $"account after reopening: {Differences(before, Player())}");
            if (failures.Count > 0) foreach (string line in lines.TakeLast(30)) log($"    {line}");
        }
        finally { File.Delete(path); }
        foreach (string failure in failures) log($"  {failure}");
        log($"{(failures.Count == 0 ? "PASS" : "FAIL")} upgrades, abilities, awakening, Forks and shops (with refusals and repeated packets)");
        return failures.Count == 0;
    }

    /// <summary>Format check: rebuilds official messages from their decoded values. Lines: function|bits|hex|values.</summary>
    internal static bool RunMessageCompare(string file, Action<string> log)
    {
        int ok = 0, total = 0;
        foreach (string line in File.ReadLines(file))
        {
            var p = line.Split('|');
            var v = p[3].Split(',');
            uint U(int i) => uint.Parse(v[i]);
            int I(int i) => int.Parse(v[i]);
            var w = new BitWriter();
            var a = new RpcWriter(w);
            switch (p[0])
            {
                case "243" or "306": a.ItemId(U(0), U(1)).Int32(I(2)).Int32(I(3)).Int32(I(4)).Int32(I(5)).EmptyArray(); break;
                case "241": a.ItemId(U(0), U(1)).Int32(I(2)).Int32(I(3)); break;
                case "238": a.ItemId(U(0), U(1)).Int32(I(2)).Name(v[3]).Awards([(v[4], I(5))]); break;
                case "254": ProgressionSystem.Popup([new(v[0], I(1))]).Args(a); break;
                case "436": a.Name(v[0]).Name(v[1]).Int64(I(2)).Bool(v[3] == "1"); break;
                default: continue;
            }
            total++;
            bool same = w.Position == int.Parse(p[1]) && Convert.ToHexString(w.ToRawBytes()).Equals(p[2], StringComparison.OrdinalIgnoreCase);
            if (same) ok++; else log($"  {p[0]}: {w.Position} bits instead of {p[1]}\n    {Convert.ToHexString(w.ToRawBytes())}\n    {p[2]}");
        }
        log($"{(ok == total ? "PASS" : "FAIL")} {ok}/{total} official messages rebuilt bit by bit");
        return ok == total;
    }
}
