using Mint.GameServer.Data;
using Mint.Protocol.World;

namespace Mint.GameServer.Systems;

/// <summary>
/// Own gauge of a character (F-266). The rules and the figures come from the client's code, where only the server runs them, and from
/// its tables; what is deduced says so. All times are seconds of the fight, which stop with the game.
/// </summary>
internal abstract class Gauge(GaugeTables.Row row)
{
    /// <summary>What the character is at this moment.</summary>
    /// <param name="Effects">Active awakening effects, one bit each: the player chooses which ones (E-63).</param>
    internal readonly record struct Self(int Level, int Effects, bool Playing)
    {
        public bool Has(int effect) => (Effects >> (effect - 1) & 1) != 0;
    }
    /// <summary>An effect that the gauge puts on its character, or takes away.</summary>
    internal readonly record struct Want(string Effect, bool Remove = false);
    protected readonly record struct Field(uint Handle, ulong Value, int Bits);

    readonly List<Want> _wants = [];
    readonly Dictionary<uint, ulong> _sent = [];

    public GaugeTables.Row Row => row;
    public Self Is { get; set; }
    protected double Now { get; private set; }
    protected bool Fighting { get; private set; }

    /// <summary>One group of hits of the character on enemies: names of its attacks, once each.</summary>
    public virtual void Hit(string attack) { }
    /// <summary>What each hit of the character took away.</summary>
    public virtual void Dealt(string attack, float damage) { }
    /// <summary>Hits of anybody of the team on an enemy.</summary>
    public virtual void TeamHit(string attack, string author, string enemy) { }
    /// <summary>An effect began or ended on the character.</summary>
    public virtual void Effect(string name, bool given) { }
    public virtual void Began(string ability) { }
    public virtual void Section(string ability, string section) { }
    public virtual void Ended(string ability) { }
    /// <summary>A moment of its animations that the client reports.</summary>
    public virtual void Moment(string moment) { }
    public virtual void Hurt() { }
    public virtual void Killed(int count) { }
    public virtual void Reacted(int reaction) { }
    public virtual void Dodged() { }
    /// <summary>Energy that its ultimate would receive.</summary>
    public virtual void Charged(float energy) { }
    /// <summary>Another character of the team fell.</summary>
    public virtual void MateFell() { }
    protected virtual void Fight(bool on) { }
    /// <summary>It enters or leaves the control of the player.</summary>
    public virtual void Swapped() { }
    protected virtual void Pass(double seconds) { }
    public virtual void Reset() { }
    /// <summary>Order of a lesson.</summary>
    public virtual bool Call(string function, float value) => false;
    /// <summary>The client asks the object itself for something.</summary>
    public virtual void Ask(int function, int value) { }
    /// <summary>Fields of the object, plus one (UE reads a call with that limit); 0 if it takes no calls.</summary>
    public virtual int FunctionCount => 0;
    /// <summary>Number of its call that has no parameter, or -1.</summary>
    public virtual int PlainFunction => -1;
    protected abstract IEnumerable<Field> Fields();

    public void Tick(double now)
    {
        double seconds = now - Now;
        Now = now;
        if (seconds is > 0 and < 2) Pass(seconds);
    }
    public void SetFight(bool on)
    {
        if (on == Fighting) return;
        Fighting = on;
        Fight(on);
    }

    public IReadOnlyList<Want> TakeWants() { Want[] all = [.. _wants]; _wants.Clear(); return all; }
    protected void Give(string effect) { _wants.RemoveAll(w => w.Effect == effect); _wants.Add(new(effect)); }
    protected void Drop(string effect) { _wants.RemoveAll(w => w.Effect == effect); _wants.Add(new(effect, true)); }

    /// <summary>Fields that changed since the last time, in the order of the object.</summary>
    /// <param name="all">Also those that are still as the client creates them: it learns the number of the object.</param>
    public IReadOnlyList<(uint Handle, Action<BitWriter> Write)> TakeChanges(bool all = false)
    {
        var changes = new List<(uint, Action<BitWriter>)>();
        foreach (var field in Fields().OrderBy(f => f.Handle))
        {
            if (!all && _sent.GetValueOrDefault(field.Handle) == field.Value) continue;
            _sent[field.Handle] = field.Value;
            changes.Add((field.Handle, w => { if (field.Bits == 32) w.WriteUInt32((uint)field.Value); else for (int i = 0; i < field.Bits; i++) w.WriteBit((field.Value >> i & 1) != 0); }));
        }
        return changes;
    }
    protected static Field Real(uint handle, float value) => new(handle, BitConverter.SingleToUInt32Bits(value), 32);
    protected static Field Whole(uint handle, int value) => new(handle, (uint)value, 32);
    protected static Field Flag(uint handle, bool value) => new(handle, value ? 1u : 0, 1);
    /// <summary>An enum takes as many bits as its last value plus one needs: two for one of two names (E-39, read by the client itself).</summary>
    protected static Field Bits(uint handle, int value, int bits) => new(handle, (uint)value, bits);
    protected static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    public static Gauge? Create(GaugeTables tables, string characterId) => tables.Of(characterId) is not { } row ? null : characterId switch
    {
        "1004" => new Blood(row),
        "1020" => new Stacks(row, 6, 3, 1),   // 4 and 2 more (HanielLogicObj)
        "1036" => new Magic(row),
        "1042" => new Potential(row),
        "1044" => new Cheer(row),
        "1052" => new Time(row),
        "1057" => new Rhythm(row),
        "1071" => new Stacks(row, 100, 5, 2), // ChaosLogicObj
        "1072" => new Frequency(row),
        "1073" => new Coins(row),
        "1074" => new Frames(row),
        "1075" => new Moon(row),
        "1076" => new Rage(row),
        "1078" => new Charge(row),
        _ => null,
    };

    /// <summary>Iroi: the moon that she fills, and that her ultimate drains (seen in the capture of 27/12, bit by bit).</summary>
    internal sealed class Moon(GaugeTables.Row row) : Gauge(row)
    {
        const float Most = 100, Drain = 8, MateFalls = 20;
        const double UltimateBegins = 3.65; // seconds after the ability begins, in the only official one
        float _moon; bool _ultimate; long _begins;
        void Add(float value) { if (!(_ultimate && value > 0)) _moon = Math.Clamp(_moon + value, 0, Most); }
        public override void Hit(string attack) => Add(Row.Of("Gains", attack));
        public override void Effect(string name, bool given) { if (given) Add(Row.Of("Gains", name)); }
        public override void Section(string ability, string section)
        {
            if (Same(ability, "GA_Oneiroi_Melee") && !_ultimate && Row.Of("Costs", section) is > 0 and var cost && _moon >= cost) Add(-cost);
        }
        // The animation runs while the fight is stopped: this wait is of the wall clock.
        public override void Began(string ability) { if (Same(ability, "GA_Oneiroi_UltraSkill")) _begins = Environment.TickCount64 + (long)(UltimateBegins * 1000); }
        public override void MateFell() => Add(MateFalls);
        protected override void Fight(bool on) { if (!on) Reset(); }
        public override void Reset() { _moon = 0; _ultimate = false; _begins = 0; }
        protected override void Pass(double seconds)
        {
            if (_begins != 0 && Environment.TickCount64 >= _begins) { _begins = 0; _ultimate = true; }
            if (!_ultimate) return;
            _moon = Math.Max(0, _moon - Drain * (float)seconds);
            if (_moon <= 0) _ultimate = false;
        }
        internal bool Ultimate => _ultimate;
        internal void Skip() { if (_begins != 0) _begins = 1; }
        protected override IEnumerable<Field> Fields() => [Real(1, _moon), Flag(2, false), Flag(3, _ultimate)];
    }

    /// <summary>Linko: frequency with the robot; throwing it spends everything.</summary>
    internal sealed class Frequency(GaugeTables.Row row) : Gauge(row)
    {
        float _value;
        void Add(float value) => _value = Math.Clamp(_value + value, 0, 100);
        public override void Hit(string attack)
        {
            Add(Row.Of("Gains", attack));
            if (!Is.Playing && Same(attack, "GE_Player_Radio072_Skill4_Damage")) Give("Buff_Player_Radio072_SkillEffect");
        }
        public override void Ended(string ability)
        {
            if (!Same(ability, "GA_Radio072_Skill_Throw_XiaoZhen")) return;
            Add(Row.Of("Gains", "Clean"));
            if (!Is.Playing) Give("Buff_PlayerRadio072_UnControllState");
        }
        public override void Reset() => _value = 0;
        protected override IEnumerable<Field> Fields() => [Real(1, _value)];
    }

    /// <summary>Akane: rhythm. Full, her skill becomes another one.</summary>
    internal sealed class Rhythm(GaugeTables.Row row) : Gauge(row)
    {
        const int Most = 30;
        const string Better = "Buff_Akane_Skill_insteadSkill";
        int _value;
        void Set(int value)
        {
            int before = _value;
            _value = Math.Clamp(value, 0, Most);
            if (_value == Most && before != Most) Give(Better); else if (_value != Most && before == Most) Drop(Better);
        }
        public override void Hit(string attack) => Set(_value + (int)Row.Of("Gains", attack));
        public override void Began(string ability) { if (Same(ability, "GA_Akane_Skill_instead")) Set(0); }
        public override void Ended(string ability) { if (Is.Has(6) && Same(ability, "GA_Akane_UltraSkill_End")) Set(_value + 10); }
        protected override void Fight(bool on) { if (on && Is.Has(3)) Set(Most); }
        public override void Reset() => Set(0);
        protected override IEnumerable<Field> Fields() => [Whole(1, _value)];
    }

    /// <summary>The bird: potential that the transformation spends, and the help that she gives from outside.</summary>
    internal sealed class Potential(GaugeTables.Row row) : Gauge(row)
    {
        const float Most = 60, HelpEvery = 2;
        const int MostHelp = 5;
        const string Transform = "Buff_BlackBird042_UltraSkill_Transform";
        float _value; int _help; bool _changed; double _helped = double.MinValue;
        readonly HashSet<string> _marked = [];
        void Add(float value, bool force = false) { if (force || !(_changed && value > 0)) _value = Math.Clamp(_value + value, 0, Most); }
        public override void Hit(string attack) => Add(Row.Of("Gains", attack));
        public override void Effect(string name, bool given)
        {
            if (Same(name, Transform)) _changed = given;
            else if (given) Add(Row.Of("Gains", name));
        }
        // The awakening adds it by force once she has changed.
        public override void Began(string ability)
        {
            if (Same(ability, "GA_BlackBird_Skill")) { _help = 0; _marked.Clear(); }
            else if (Same(ability, "GA_BlackBird_UltraSkill") && Is.Has(3)) Add(20, force: true);
        }
        public override void TeamHit(string attack, string author, string enemy)
        {
            if (author == Row.CharacterId) { if (attack.Contains("_Skill", StringComparison.OrdinalIgnoreCase) && !attack.Contains("Assist", StringComparison.OrdinalIgnoreCase)) _marked.Add(enemy); }
            else if (!Is.Playing && _help < MostHelp && _marked.Contains(enemy) && Now - _helped >= HelpEvery) { _helped = Now; _help++; }
        }
        protected override void Fight(bool on) { if (!on) { _marked.Clear(); _help = 0; } }
        public override void Ask(int function, int value) { if (function == PlainFunction && _changed) Drop(Transform); }
        public override int FunctionCount => 5; // bIsTransforming, CurrentAssistPotentialCount, CurrentPotential, ServerExitBlackbirdTransform
        public override int PlainFunction => 3;
        public override void Reset() { _value = 0; _help = 0; _changed = false; _marked.Clear(); }
        protected override IEnumerable<Field> Fields() => [Whole(1, _help), Real(2, _value), Flag(3, _changed)];
    }

    /// <summary>Eri: the cheers of her public. They go down when nothing happens, but not below the stage that they reached.</summary>
    internal sealed class Cheer(GaugeTables.Row row) : Gauge(row)
    {
        const float Most = 120, Stage = 40, Loses = 12, Reaction = 20, Public = 3, Burn = 4, Song = 40;
        const double Waits = 2.5, SpotlightSeconds = 25;
        const string Audience = "GE_Player_Eri044_Spread_Damage";
        const int MostPublic = 5, Scorch = 4; // the reaction of INCANTATION and CHAOS
        float _value; double _last = double.MinValue / 2, _dealt = double.MinValue / 2, _taken = double.MinValue / 2, _burned = double.MinValue / 2, _light = double.MinValue / 2;
        bool _sings;
        readonly List<string> _public = [];
        void Set(float value) { _value = Math.Clamp(value, 0, Most); _last = Now; }
        void Every(ref double last, float value) { if (Now - last < 1) return; last = Now; Set(_value + value); }
        public override void Hit(string attack)
        {
            if (Same(attack, Audience)) Every(ref _dealt, Public);
        }
        public override void TeamHit(string attack, string author, string enemy)
        {
            if (attack.StartsWith($"GE_Reaction{Scorch}_", StringComparison.OrdinalIgnoreCase)) Every(ref _burned, Burn);
            else if (_public.Contains(enemy) && !Same(attack, Audience)) Every(ref _taken, Public);
            // Her skills call the enemies that they reach to the public.
            if (author == Row.CharacterId && attack.Contains("Skill", StringComparison.OrdinalIgnoreCase) && !_public.Contains(enemy)) { _public.Add(enemy); if (_public.Count > MostPublic) _public.RemoveAt(0); }
        }
        public override void Reacted(int reaction) => Set(_value + Reaction);
        public override void Began(string ability)
        {
            if (Same(ability, "GA_Eri044_Skill")) _sings = true;
            else if (Same(ability, "GA_Eri044_UltraSkill")) _light = Now;
        }
        void Sing() { if (_sings) { _sings = false; Set(_value + Song); } }
        public override void Moment(string moment) { if (moment.EndsWith("Player.Skill.7", StringComparison.OrdinalIgnoreCase)) Sing(); }
        public override void Ended(string ability) { if (Same(ability, "GA_Eri044_Skill")) Sing(); }
        public override bool Call(string function, float value)
        {
            if (function != "SetCheerValue") return false;
            Set(value);
            return true;
        }
        protected override void Pass(double seconds)
        {
            if (_value > 0 && Now - _last >= Waits) _value = Math.Max(MathF.Floor(_value / Stage) * Stage, _value - Loses * (float)seconds);
        }
        protected override void Fight(bool on) { if (!on) Reset(); }
        public override void Reset() { _value = 0; _public.Clear(); _sings = false; _light = double.MinValue / 2; }
        /// <summary>
        /// FEllieSpotlightState writes itself (client 0x6E52BD0): uint32 QRequestId, bActive and bHasDeathProtection, 34 bits (E-51).
        /// The client drops it if the number is not the one of its own request (0x79908A0): 0, because Mint does not send NextQRequestId.
        /// </summary>
        static Field Spotlight(uint handle, uint request, bool active) => new(handle, request | (active ? 1ul << 32 : 0), 34);
        protected override IEnumerable<Field> Fields() => [Real(2, _value), Spotlight(3, 0, Now - _light < SpotlightSeconds)];
    }

    /// <summary>Exe: frames for the clones, and a mark from the first rank to the sixth.</summary>
    internal sealed class Frames(GaugeTables.Row row) : Gauge(row)
    {
        const float Most = 100, Clone = 10, Hurts = 50, DodgeScore = 100, ParryScore = 200, ReactionScore = 200;
        const string CloneAttack = "GE_Player_Exe_CloneAtk_Damage";
        static readonly float[] Ranks = [0, 100, 300, 500, 3000, 5000];
        float _frames, _score; double _hurt = double.MinValue / 2, _cloned = double.MinValue / 2, _hit = double.MinValue / 2;
        internal int Rank => Array.FindLastIndex(Ranks, r => _score >= r);
        float Step(string list) => Row.Steps.TryGetValue(list, out var steps) ? steps[Math.Min(Rank, steps.Count - 1)] : 1;
        void AddFrames(float value) => _frames = Math.Clamp(_frames + value, 0, Most);
        void AddScore(float value) => _score = Math.Clamp(_score + (value > 0 && Is.Has(6) ? value * 1.5f : value), 0, Ranks[^1]);
        public override void Hit(string attack)
        {
            // Each clone pays when it appears; the server only knows it by its attack.
            if (Same(attack, CloneAttack) && Now - _cloned >= 1) { _cloned = Now; AddFrames(-Clone); }
            AddFrames(Row.Of("Gains", attack) * Step("Rank"));
            AddScore(Row.Of("Score", attack));
            _hit = Now;
        }
        public override void Effect(string name, bool given) { if (given && Same(name, "Buff_Exe_Score_Parry")) AddScore(ParryScore); }
        public override void Dodged() => AddScore(DodgeScore);
        public override void Reacted(int reaction) { if (reaction == 4) AddScore(ReactionScore); }
        public override void Hurt() { if (Now - _hurt >= 1) { _hurt = Now; AddScore(-Hurts); } }
        public override bool Call(string function, float value)
        {
            if (function != "ModifyExeFrame") return false;
            AddFrames(value);
            return true;
        }
        protected override void Pass(double seconds) { if (_score > 0 && Now > _hit) AddScore(-Step("Decay") * (float)seconds); }
        protected override void Fight(bool on) { if (!on) Reset(); }
        public override void Reset() { _frames = 0; _score = 0; }
        protected override IEnumerable<Field> Fields() => [Real(1, _frames), Real(2, _score)];
    }

    /// <summary>Haniel and Chaos: their client asks for each change.</summary>
    internal sealed class Stacks(GaugeTables.Row row, int most, int functions, int change) : Gauge(row)
    {
        int _value;
        public override int FunctionCount => functions;
        public override void Ask(int function, int value) { if (function == change) _value = (int)Math.Clamp((long)_value + value, 0, most); }
        public override void Reset() => _value = 0;
        protected override IEnumerable<Field> Fields() => [Whole(1, _value)];
    }

    /// <summary>Jin: time that comes back by itself and that his skills spend.</summary>
    internal sealed class Time(GaugeTables.Row row) : Gauge(row)
    {
        const float Most = 120, Returns = 6, Runs = 10, SkillCost = 60, UltimateCost = 120, KillReturns = 10;
        const int Kills = 3;
        float _time = Most, _used; bool _slow, _stopped; int _killed;
        void Spend(float cost) { _time = Math.Max(0, _time - cost); _used = Math.Min(Most, Math.Max(_used, cost)); }
        public override void Began(string ability)
        {
            if (Same(ability, "GA_Jin_Skill")) Spend(SkillCost);
            else if (Same(ability, "GA_Jin_UltraSkill")) { Spend(UltimateCost); _stopped = true; }
        }
        // His branch puts all that is left at play, and gives back what it does not spend.
        public override void Section(string ability, string section)
        {
            if (!Same(ability, "GA_Jin_Melee")) return;
            if (section.StartsWith("Branch", StringComparison.OrdinalIgnoreCase)) Bet(); else GiveBack();
        }
        // The client may also tell the exact moment.
        public override void Moment(string moment)
        {
            if (moment.EndsWith("Jin.TimeSlomo", StringComparison.OrdinalIgnoreCase)) Bet();
            else if (moment.EndsWith("Jin.TimeSlomoEnd", StringComparison.OrdinalIgnoreCase)) GiveBack();
        }
        void Bet() { if (_slow || _stopped || _time <= 0 || _used >= 0.0001f) return; (_used, _time) = (_time, 0); _slow = true; }
        void GiveBack() { if (!_slow) return; _slow = false; _time = Math.Min(Most, _time + _used); _used = 0; }
        public override void Ended(string ability)
        {
            if (Same(ability, "GA_Jin_Melee")) GiveBack();
            else if (Same(ability, "GA_Jin_UltraSkill")) { _stopped = false; _used = 0; }
        }
        public override void Killed(int count)
        {
            if (!Is.Has(4)) return;
            _killed += count;
            for (; _killed >= Kills; _killed -= Kills) _time = Math.Min(Most, _time + KillReturns);
        }
        protected override void Pass(double seconds)
        {
            if (_used > 0) _used = Math.Max(0, _used - Runs * (_slow && !Is.Playing ? 2 : 1) * (float)seconds);
            if (_slow && _used <= 0) _slow = false;
            if (!_slow) _time = Math.Min(Most, _time + Returns * (float)seconds);
        }
        public override void Reset() { _time = Most; _used = 0; _slow = _stopped = false; _killed = 0; }
        protected override IEnumerable<Field> Fields() => [Real(1, _time), Real(2, _used)];
    }

    /// <summary>Shinku: the energy that he receives fills one bar, and another one while he is furious.</summary>
    internal sealed class Rage(GaugeTables.Row row) : Gauge(row)
    {
        const float Ultimate = 60, Skill = 12;
        float _ultimate, _skill; bool _furious;
        public override void Charged(float energy)
        {
            if (_furious) _skill = Math.Clamp(_skill + energy, 0, Skill); else _ultimate = Math.Clamp(_ultimate + energy, 0, Ultimate);
        }
        public override void Effect(string name, bool given)
        {
            if (!Same(name, "Buff_Shinku_Rage") || given == _furious) return;
            _furious = given;
            _ultimate = _skill = 0;
        }
        public override void Began(string ability) { if (Same(ability, "GA_Shinku_Skill_Rage")) _skill = 0; }
        public override void Reset() { _ultimate = _skill = 0; _furious = false; }
        protected override IEnumerable<Field> Fields() => [Real(1, _ultimate), Real(2, _skill)];
    }

    /// <summary>Nitsa: charge that opens three improved skills, one after the other.</summary>
    internal sealed class Charge(GaugeTables.Row row) : Gauge(row)
    {
        const float Most = 100;
        const int None = 0, First = 1, Third = 3, Startup = 4, Standby = 5;
        const string Into = "Buff_Nitsa_SuperSkill_into", Combo = "Buff_Nitsa_SuperSkill", IntoSkill = "GA_Nitsa_Super_Skill_Into", Skill = "GA_Nitsa_Super_Skill";
        float _charge; int _stage, _sequence; readonly bool[] _done = new bool[3];
        internal int Stage => _stage;
        bool CanCharge => _stage == None || _stage == Standby && !_done.All(d => d);
        void Enter(int stage)
        {
            if (stage == _stage) return;
            _stage = stage;
            if (stage == First) _charge = 0;
            if (stage == Startup) Give(Into); else Drop(Into);
            if (stage is >= First and <= Third) Give(Combo); else Drop(Combo);
        }
        void Add(float value)
        {
            if (!CanCharge || value == 0) return;
            _charge = Math.Clamp(_charge + value, 0, Most);
            if (_charge < Most) return;
            if (_stage == Standby) { Enter(First); return; }
            _sequence++;
            Array.Clear(_done);
            Enter(Startup);
        }
        void Advance(int finished)
        {
            if (_stage != finished) return;
            if (finished is >= First and <= Third) _done[finished - 1] = true;
            Enter(finished switch { Startup => First, Third => Standby, _ => finished + 1 });
        }
        void End() { _charge = 0; Array.Clear(_done); Enter(None); }
        public override void Hit(string attack) => Add(Row.Of("Gains", attack));
        public override void Ended(string ability)
        {
            if (Same(ability, IntoSkill)) Advance(Startup);
            else if (ability.StartsWith(Skill, StringComparison.OrdinalIgnoreCase) && _stage is >= First and <= Third) Advance(_stage);
        }
        // The attack that spends the three pieces, or the ultimate that takes them away.
        public override void Effect(string name, bool given) { if (given && (Same(name, "Buff_Nitsa_ClearBlue") || Same(name, "Buff_Nitsa_Clear_SuiPian"))) End(); }
        public override void Swapped() { if (_stage is not (None or Startup)) Enter(Standby); }
        protected override void Fight(bool on) { if (!on) End(); }
        public override void Reset() => End();
        public override bool Call(string function, float value)
        {
            if (function == "EndEmpoweredSkill") End(); else if (function == "AddOrRemoveCharge") Add(value); else return false;
            return true;
        }
        protected override IEnumerable<Field> Fields() =>
            [Real(1, _charge), Bits(2, _stage, 3), Bits(3, _done[0] ? 1 : 0, 2), Bits(4, _done[1] ? 1 : 0, 2), Bits(5, _done[2] ? 1 : 0, 2), Whole(6, _sequence)];
    }

    /// <summary>Chiichan: coins of the fight, her own and borrowed.</summary>
    internal sealed class Coins(GaugeTables.Row row) : Gauge(row)
    {
        const double Every = 0.5;
        float _coins, _loan; double _paid;
        bool Loans => false; // the interest of the loan is 0 and her costs are 0 in the tables: she never borrows
        float Most => Row.At("CoinMax", Is.Level) * (Is.Has(1) ? 1.1f : 1);
        void Add(float value, bool better = true)
        {
            if (better) value *= 1 + (Is.Has(4) ? 0.2f : 0) + (Loans && Is.Has(3) ? 0.5f : 0);
            float back = Math.Min(_loan, value);
            _loan -= back;
            _coins = Math.Clamp(_coins + value - back, 0, Most);
        }
        public override void Hit(string attack) { if (Row.At(attack, Is.Level) is > 0 and var coins) Add(coins); }
        public override void Killed(int count) { if (Row.At("Kill", Is.Level) is > 0 and var coins) Add(coins * count); }
        protected override void Fight(bool on) { _coins = on && Is.Has(5) ? Most : 0; _loan = 0; }
        protected override void Pass(double seconds)
        {
            if (!_trading || (_paid += seconds) < Every) return;
            _paid = 0;
            Add(_coins * 0.1f, better: false);
        }
        bool _trading;
        public override void Effect(string name, bool given) { if (Same(name, "Buff_Chiichan073_UltraSkill_BigA")) { _trading = given; _paid = 0; } }
        public override void Reset() { _coins = _loan = 0; _trading = false; }
        protected override IEnumerable<Field> Fields() => [Real(1, _coins), Real(2, _loan), Real(3, Row.At("LoanMax", Is.Level)), Real(4, Most)];
    }

    /// <summary>Zankou: whether he is the magician (12 of 12 official messages, equal to his effect).</summary>
    internal sealed class Magic(GaugeTables.Row row) : Gauge(row)
    {
        bool _magic;
        public override void Effect(string name, bool given) { if (Same(name, "Buff_Zankou_MagicDur")) _magic = given; }
        public override void Reset() => _magic = false;
        protected override IEnumerable<Field> Fields() => [Flag(2, _magic)];
    }

    /// <summary>Lacrimosa: damage of the blood; it goes back to nothing every three seconds (77 official messages, 12 of 14 rounds).</summary>
    internal sealed class Blood(GaugeTables.Row row) : Gauge(row)
    {
        const double Round = 3;
        float _damage; double _passed;
        public override void Dealt(string attack, float damage) { if (attack.StartsWith("GE_Player_Lacrimosa_Blood_Damage", StringComparison.OrdinalIgnoreCase)) _damage += damage; }
        protected override void Pass(double seconds) { if ((_passed += seconds) < Round) return; _passed %= Round; _damage = 0; }
        protected override void Fight(bool on) { _passed = 0; if (!on) _damage = 0; }
        public override void Reset() => _damage = 0;
        protected override IEnumerable<Field> Fields() => [Real(1, _damage)];
    }
}
