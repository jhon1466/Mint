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
    /// <param name="Passive2">Its second passive is learned.</param>
    /// <param name="Current">Who the player controls.</param>
    internal readonly record struct Self(int Level, int Effects, bool Playing, bool Passive2 = false, string Current = "", int Awaken = 0)
    {
        public bool Has(int effect) => (Effects >> (effect - 1) & 1) != 0;
    }
    /// <summary>An effect that the gauge puts on its character, or takes away.</summary>
    /// <param name="More">One time more of an effect that it may already have.</param>
    /// <param name="Value">Figure of an effect whose table leaves it at zero: the object sets it.</param>
    /// <param name="Seconds">What is left of it, when it goes from one character to another.</param>
    /// <param name="Enemy">Key of the enemy that receives it instead of a character (F-367).</param>
    internal readonly record struct Want(string Effect, bool Remove = false, bool More = false, To To = To.Own, float? Value = null, float? Seconds = null, string? Enemy = null);
    /// <summary>Who receives an effect.</summary>
    internal enum To { Own, Team, Playing }
    /// <summary>Something that the object does apart from effects. Health is a part of the most that each one can have; with <paramref name="ByAttack"/>, a part of the attack of the owner.</summary>
    internal enum Good { Health, Energy, Ring }
    internal readonly record struct Deed(Good What, float Amount, To To = To.Own, bool ByAttack = false);
    readonly List<Deed> _deeds = [];
    public IReadOnlyList<Deed> TakeDeeds() { Deed[] all = [.. _deeds]; _deeds.Clear(); return all; }
    protected void Do(Good what, float amount, To to = To.Own, bool byAttack = false) => _deeds.Add(new(what, amount, to, byAttack));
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
    /// <summary>Another character of the team uses an ability.</summary>
    public virtual void MateBegan(string ability) { }
    /// <summary>The ability with which a character helps another one.</summary>
    protected static bool IsSupport(string ability) => ability.EndsWith("_QTE", StringComparison.OrdinalIgnoreCase);
    public virtual void Section(string ability, string section) { }
    public virtual void Ended(string ability) { }
    /// <summary>A moment of its animations that the client reports.</summary>
    public virtual void Moment(string moment) { }
    public virtual void Hurt() { }
    public virtual void Killed(int count) { }
    /// <summary>Part of its health that anybody of the team lost.</summary>
    public virtual void TeamHurt(float part) { }
    /// <summary>An enemy lost its balance.</summary>
    public virtual void Unbalanced(string enemy) { }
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
    protected void Again(string effect) => _wants.Add(new(effect, More: true));
    protected void Put(string effect, To to = To.Own, float? value = null, float? seconds = null) => _wants.Add(new(effect, More: true, To: to, Value: value, Seconds: seconds));
    protected void Mark(string effect, string enemy) => _wants.Add(new(effect, More: true, Enemy: enemy));
    protected void Unmark(string effect, string enemy) => _wants.Add(new(effect, Remove: true, Enemy: enemy));
    protected void DropAll(string effect) => _wants.Add(new(effect, true, To: To.Team));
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

    /// <summary>Characters whose object keeps rules but has nothing to show (F-366).</summary>
    public static readonly string[] Silent = ["1021", "1023", "1039", "1054", "1090"];
    static GaugeTables.Row? Blank(string characterId) => Silent.Contains(characterId)
        ? new(characterId, "", new Dictionary<string, IReadOnlyDictionary<string, float>>(), new Dictionary<string, IReadOnlyList<float>>(), new Dictionary<string, IReadOnlyList<(float, float)>>()) : null;

    public static Gauge? Create(GaugeTables tables, string characterId) => (tables.Of(characterId) ?? Blank(characterId)) is not { } row ? null : characterId switch
    {
        "1004" => new Blood(row),
        "1020" => new Earphones(row, 6, 3, 1),   // 4 and 2 more (HanielLogicObj)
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
        "1021" => new Keys(row),
        "1023" => new Words(row),
        "1039" => new Curse(row),
        "1054" => new Echoes(row),
        "1090" => new Power(row),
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
        // With her skill or her ultimate in force, the support of another one leaves these on who it hits (client 0x7987690).
        const double Apart = 0.3; // what the shortest of them lasts
        static readonly string[] BySkill = ["Buff_Player_Radio072_SkillQTEHit", "Buff_Radio072_Passive3_1", "Buff_PlayerRadio072_Skill_Player_level5_2", "Buff_Radio072_CantAddPower_E_Trigger", "Buff_Player_Radio072_TriggerSkillLTE_AOE", "Buff_Radio072_Daffodill"];
        static readonly string[] ByUltimate = ["Buff_Radio072_Passive3_1", "Buff_Player_Radio072_TriggerUltraLTE_AOE", "Buff_Player_Radio072_SkillQTEHit", "Buff_Radio072_CantAddPower_Q_Trigger", "Buff_Radio072_Daffodill"];
        bool _skill, _ultimate;
        readonly Dictionary<string, double> _tuned = [];
        public override void Effect(string name, bool given)
        {
            if (Same(name, "Buff_Player_Radio072_SkillEffect")) _skill = given;
            else if (Same(name, "Buff_PlayerRadio072_UltralSkill_UISlot")) _ultimate = given;
        }
        public override void TeamHit(string attack, string author, string enemy)
        {
            if (!_skill && !_ultimate || author == Row.CharacterId || !attack.Contains("_QTE", StringComparison.OrdinalIgnoreCase) || Now - _tuned.GetValueOrDefault(enemy, double.MinValue / 2) < Apart) return;
            _tuned[enemy] = Now;
            if (_skill) foreach (string effect in BySkill) Mark(effect, enemy);
            if (_ultimate) foreach (string effect in ByUltimate) Mark(effect, enemy);
        }
        protected override void Fight(bool on) => _tuned.Clear();
        public override void Reset() { _value = 0; _skill = _ultimate = false; _tuned.Clear(); }
        protected override IEnumerable<Field> Fields() => [Real(1, _value)];
    }

    /// <summary>Akane: rhythm. Full, her skill becomes another one.</summary>
    internal sealed class Rhythm(GaugeTables.Row row) : Gauge(row)
    {
        const int Most = 30;
        const string Better = "Buff_Akane_Skill_insteadSkill", Tone = "Buff_Akane_Skill_SoundMark";
        int _value; string? _tone;
        /// <summary>One enemy at a time has her tone. That her skill puts it is deduced.</summary>
        public override void TeamHit(string attack, string author, string enemy)
        {
            if (author != Row.CharacterId || !Same(attack, "GE_Player_Akane_Skill_Damage")) return;
            if (_tone is not null && _tone != enemy) Unmark(Tone, _tone);
            _tone = enemy;
            Mark(Tone, enemy);
        }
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
        public override void Reset() { Set(0); _tone = null; }
        protected override IEnumerable<Field> Fields() => [Whole(1, _value)];
    }

    /// <summary>The bird: potential that the transformation spends, and the help that she gives from outside.</summary>
    internal sealed class Potential(GaugeTables.Row row) : Gauge(row)
    {
        const float Most = 60, HelpEvery = 2;
        const int MostHelp = 5;
        const string Transform = "Buff_BlackBird042_UltraSkill_Transform";
        float _value; int _help; bool _changed; double _helped = double.MinValue;
        const string Target = "Buff_BlackBird042_Skill_ChangeTarget", Bird = "Buff_BlackBird042_Skill_Bird", Peck = "GE_Player_BlackBird_SkillAssist_Damage";
        const double MarkSeconds = 15;
        readonly Dictionary<string, double> _marked = [];
        void Add(float value, bool force = false) { if (force || !(_changed && value > 0)) _value = Math.Clamp(_value + value, 0, Most); }
        const string Last = "GE_Player_BlackBird_Evolve_UltraSkill_Damage", TeamUp = "Buff_BlackBird042_Evolve_UltraSkill_AtkUP";
        double _last = double.MinValue / 2;
        public override void Hit(string attack)
        {
            Add(Row.Of("Gains", attack));
            // The last blow of her other form strengthens the team. Deduced from what the game says of it.
            if (!Same(attack, Last) || Now - _last < 1) return;
            _last = Now;
            Put(Is.Has(4) ? TeamUp + "_Level4" : TeamUp, To.Team);
            if (Is.Has(4)) Put("Buff_BlackBird042_Evolve_UltraSkill_DamUP_Level4", To.Team);
            if (Is.Has(6)) Put("Buff_BlackBird042_Level6_DamUP");
        }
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
            if (author == Row.CharacterId) { if (attack.Contains("_Skill", StringComparison.OrdinalIgnoreCase) && !attack.Contains("Assist", StringComparison.OrdinalIgnoreCase)) { _marked[enemy] = Now + MarkSeconds; Mark(Target, enemy); } }
            // The birds and their blow (client 0x7964220).
            else if (!Is.Playing && _help < MostHelp && _marked.GetValueOrDefault(enemy, double.MinValue) > Now && Now - _helped >= HelpEvery) { _helped = Now; _help++; Mark(Bird, enemy); Mark(Peck, enemy); }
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
        const string Listens = "Buff_Player_Eri044_AudienceTarget";
        const double ListensSeconds = 20;
        const int MostPublic = 5, Scorch = 4; // the reaction of INCANTATION and CHAOS
        float _value; double _last = double.MinValue / 2, _dealt = double.MinValue / 2, _taken = double.MinValue / 2, _burned = double.MinValue / 2, _light = double.MinValue / 2;
        const string Light = "Buff_Player_Eri044_Q_Spotlight", Stronger = "Buff_Player_Eri044_Awaken1_Spotlight_DamageUp", Armor = "Buff_Player_Eri044_Awaken4_Spotlight_SuperArmor";
        const int MostPasses = 3;
        static readonly float[] LightMag = [50, 75, 100, 125]; // DT_EriEffectFigure, by stage of her public
        string? _lit; int _passes; float _mag;
        IEnumerable<string> Lights() { yield return Light; if (Is.Has(1)) yield return Stronger; if (Is.Passive2) yield return Armor; }
        void Shine()
        {
            _lit = Is.Current;
            foreach (string effect in Lights()) Put(effect, To.Playing, effect == Light ? _mag : null, (float)(SpotlightSeconds - (Now - _light)));
        }
        void Darken() { if (_lit is null) return; _lit = null; foreach (string effect in new[] { Light, Stronger, Armor }) DropAll(effect); }
        bool _sings;
        readonly List<(string Enemy, double Until)> _public = [];
        void Set(float value) { _value = Math.Clamp(value, 0, Most); _last = Now; }
        void Every(ref double last, float value) { if (Now - last < 1) return; last = Now; Set(_value + value); }
        public override void Hit(string attack)
        {
            if (Same(attack, Audience)) Every(ref _dealt, Public);
        }
        public override void TeamHit(string attack, string author, string enemy)
        {
            _public.RemoveAll(p => p.Until <= Now);
            if (attack.StartsWith($"GE_Reaction{Scorch}_", StringComparison.OrdinalIgnoreCase)) Every(ref _burned, Burn);
            else if (_public.Any(p => p.Enemy == enemy) && !Same(attack, Audience)) Every(ref _taken, Public);
            // Her skills call the enemies that they reach to the public.
            if (author == Row.CharacterId && attack.Contains("Skill", StringComparison.OrdinalIgnoreCase) )
            {
                _public.RemoveAll(p => p.Enemy == enemy);
                _public.Add((enemy, Now + ListensSeconds));
                Mark(Listens, enemy);
                if (_public.Count > MostPublic) { Unmark(Listens, _public[0].Enemy); _public.RemoveAt(0); }
            }
        }
        public override void Reacted(int reaction) => Set(_value + Reaction);
        public override void Began(string ability)
        {
            if (Same(ability, "GA_Eri044_Skill")) _sings = true;
            else if (Same(ability, "GA_Eri044_UltraSkill")) { Darken(); _light = Now; _passes = 0; _mag = LightMag[Math.Min(LightMag.Length - 1, (int)(_value / Stage))]; Shine(); }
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
        // With the second awakening her light heals the team, more the better her public was.
        static readonly float[] LightHeals = [0.02f, 0.025f, 0.03f, 0.035f];
        const double HealEvery = 2;
        double _healed;
        protected override void Pass(double seconds)
        {
            if (_lit is not null && Is.Has(2) && Now - Math.Max(_healed, _light) >= HealEvery) { _healed = Now; Do(Good.Health, LightHeals[Math.Max(0, Array.IndexOf(LightMag, _mag))], To.Team); }
            // The light goes to whoever the player controls, three times.
            if (_lit is not null)
                if (Now - _light >= SpotlightSeconds) _lit = null;
                else if (_lit != Is.Current && _passes < MostPasses) { _passes++; Darken(); Shine(); }
            if (_value > 0 && Now - _last >= Waits) _value = Math.Max(MathF.Floor(_value / Stage) * Stage, _value - Loses * (float)seconds);
        }
        protected override void Fight(bool on) { if (!on) Reset(); }
        public override void Reset() { Darken(); _value = 0; _public.Clear(); _sings = false; _light = double.MinValue / 2; }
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
        const string Attack = "Buff_Exe_AtkUpL2", Chaos = "Buff_Exe_ChaosDmgUp_L1", Count = "Buff_Exe_DmgUpCount_Pas2", Summons = "Buff_Exe_DmgUp_Pas2";
        const int Strong = 3, CountMost = 2; const float SpentScore = 10;
        static readonly float[] AttackUp = [0.1f, 0.12f, 0.15f, 0.2f, 0.3f, 0.5f]; // DT_ExeEffectFigure, Exe_AtkUpL2_Rank*
        int _attack = -1, _count; bool _chaos;
        // The client does the same when the rank changes (0x7993940).
        void Ranked()
        {
            int attack = Is.Has(2) ? Rank : -1;
            if (attack != _attack) { _attack = attack; if (attack < 0) Drop(Attack); else Put(Attack, value: AttackUp[attack]); }
            bool chaos = Is.Has(1) && Rank >= Strong;
            if (chaos != _chaos) { _chaos = chaos; if (chaos) Give(Chaos); else Drop(Chaos); }
        }
        float _frames, _score; double _hurt = double.MinValue / 2, _cloned = double.MinValue / 2, _hit = double.MinValue / 2;
        internal int Rank => Array.FindLastIndex(Ranks, r => _score >= r);
        float Step(string list) => Row.Steps.TryGetValue(list, out var steps) ? steps[Math.Min(Rank, steps.Count - 1)] : 1;
        const float FrameHeals = 0.02f;
        void AddFrames(float value)
        {
            float had = _frames;
            _frames = Math.Clamp(_frames + value, 0, Most);
            if (_frames > had && Is.Has(6)) Do(Good.Health, (_frames - had) * FrameHeals, byAttack: true);
        }
        void AddScore(float value) => _score = Math.Clamp(_score + (value > 0 && Is.Awaken >= 6 ? value * 1.5f : value), 0, Ranks[^1]);
        public override void Hit(string attack)
        {
            // Each clone pays when it appears; the server only knows it by its attack.
            if (Same(attack, CloneAttack) && Now - _cloned >= 1) { _cloned = Now; AddFrames(-Clone); if (Is.Has(6)) AddScore(Clone * SpentScore); }
            // Two hits of a clone are one time more of its damage (0x7990DF0).
            if (Same(attack, CloneAttack) && Is.Passive2)
                if (++_count < CountMost) Again(Count);
                else { _count = 0; Drop(Count); Again(Summons); }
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
        protected override void Pass(double seconds) { if (_score > 0 && Now > _hit && !(Is.Awaken >= 3 && Fighting)) AddScore(-Step("Decay") * (float)seconds); Ranked(); }
        protected override void Fight(bool on) { if (!on) Reset(); }
        public override void Reset() { _frames = 0; _score = 0; if (_count > 0) Drop(Count); _count = 0; Drop(Summons); }
        protected override IEnumerable<Field> Fields() => [Real(1, _frames), Real(2, _score)];
    }

    /// <summary>Haniel and Chaos: their client asks for each change.</summary>
    internal class Stacks(GaugeTables.Row row, int most, int functions, int change) : Gauge(row)
    {
        int _value;
        public override int FunctionCount => functions;
        public override void Ask(int function, int value) { if (function == change) _value = (int)Math.Clamp((long)_value + value, 0, most); }
        public override void Reset() => _value = 0;
        protected override IEnumerable<Field> Fields() => [Whole(1, _value)];
    }

    /// <summary>Haniel: with her fourth awakening, a reaction during her ultimate strengthens her.</summary>
    internal sealed class Earphones(GaugeTables.Row row, int most, int functions, int change) : Stacks(row, most, functions, change)
    {
        const string Ultimate = "Buff_Haniel_Skill_UltraSkill", Up = "Buff_Haniel020_Level4_DamageUp";
        bool _on;
        public override void Effect(string name, bool given) { if (!Same(name, Ultimate)) return; _on = given; if (!given) Drop(Up); }
        public override void Reacted(int reaction) { if (_on && Is.Has(4)) Give(Up); }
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
            else if (Same(ability, "GA_Jin_UltraSkill")) { Spend(UltimateCost); _stopped = true; Put(Stopped); }
        }
        // Holding the attack stops the time at a moment of Jin_Branch2, and holding it again lets it go in Jin_Branch3; Branch1 is only a hit. The
        // client stops the time itself, and only if it still has all of it at that moment: to bet it sooner left him without the skill (E-143).
        const double Stops = 1.433, Resumes = 1.567, Later = 0.15;
        double _due; bool _begins;
        public override void Section(string ability, string section)
        {
            if (!Same(ability, "GA_Jin_Melee")) return;
            _begins = Same(section, "Branch2");
            _due = _begins ? Now + Stops + Later : Same(section, "Branch3") ? Now + Resumes + Later : 0;
        }
        // The client may also tell the exact moment.
        public override void Moment(string moment)
        {
            if (moment.EndsWith("Jin.TimeSlomo", StringComparison.OrdinalIgnoreCase)) { _due = 0; Bet(); }
            else if (moment.EndsWith("Jin.TimeSlomoEnd", StringComparison.OrdinalIgnoreCase)) { _due = 0; GiveBack(); }
        }
        void Bet() { if (_slow || _stopped || _time <= 0 || _used >= 0.0001f) return; (_used, _time) = (_time, 0); _slow = true; Put(Stopped); }
        // While the time is stopped; the tables add what each awakening gives. With the third one, what was spent comes back once a minute.
        const string Stopped = "Buff_Jin_GiveUlrSubAbility";
        const double ReturnRest = 60;
        double _returned = double.MinValue / 2;
        void Returned() { if (!Is.Has(3) || Now - _returned < ReturnRest) return; _returned = Now; _time = Most; }
        void GiveBack() { if (!_slow) return; _slow = false; _time = Math.Min(Most, _time + _used); _used = 0; }
        public override void Ended(string ability)
        {
            if (Same(ability, "GA_Jin_Melee")) _due = 0; // the time goes on stopped after the attack
            else if (Same(ability, "GA_Jin_UltraSkill")) { _stopped = false; _used = 0; Returned(); }
        }
        public override void Killed(int count)
        {
            if (!Is.Has(4)) return;
            _killed += count;
            for (; _killed >= Kills; _killed -= Kills) _time = Math.Min(Most, _time + KillReturns);
        }
        protected override void Pass(double seconds)
        {
            if (_due > 0 && Now >= _due) { _due = 0; if (_begins) Bet(); else GiveBack(); }
            if (_used > 0) _used = Math.Max(0, _used - Runs * (_slow && !Is.Playing ? 2 : 1) * (float)seconds);
            if (_slow && _used <= 0) { _slow = false; Returned(); }
            if (!_slow) _time = Math.Min(Most, _time + Returns * (float)seconds);
        }
        public override void Reset() { _time = Most; _used = 0; _due = 0; _slow = _stopped = false; _killed = 0; }
        protected override IEnumerable<Field> Fields() => [Real(1, _time), Real(2, _used)];
    }

    /// <summary>Shinku: the energy that he receives fills one bar, and another one while he is furious.</summary>
    internal sealed class Rage(GaugeTables.Row row) : Gauge(row)
    {
        const float Ultimate = 60, Skill = 12;
        /// <summary>"Menacing Gaze": the number next to her face. Her object gives it after two seconds without attacking (UnAttackDuration) and its period
        /// adds one a second, as a perfect dodge does, up to Shinku_Watch_Stack_L0 (16 with the fourth awakening). It fills in and out of a fight (E-143).
        /// Her strong hit spends it, and so does leaving the field, without the third awakening.</summary>
        const string Watch = "Buff_Shinku_Watch", WatchHit = "GE_Player_Shinku_Watch_Damage";
        const double Calm = 2, Period = 1; const int Most = 8, MostAwake = 16;
        double _calm, _period; int _watch;
        float _ultimate, _skill; bool _furious;
        void Gaze() { if (_watch >= (Is.Has(4) ? MostAwake : Most)) return; _watch++; Again(Watch); }
        void Blink() { _calm = _period = 0; if (_watch == 0) return; _watch = 0; Drop(Watch); }
        public override void Hit(string attack) { if (Same(attack, WatchHit)) Blink(); else _calm = 0; }
        public override void Dodged() { if (_watch > 0) Gaze(); }
        public override void Swapped() { if (!Is.Playing && !Is.Has(3)) Blink(); }
        protected override void Pass(double seconds)
        {
            if (!Is.Playing && !Is.Has(3)) return;
            if (_watch == 0) { if ((_calm += seconds) >= Calm) { _period = 0; Gaze(); } return; }
            for (_period += seconds; _period >= Period; _period -= Period) Gaze();
        }
        public override void Charged(float energy)
        {
            if (_furious) _skill = Math.Clamp(_skill + energy, 0, Skill); else _ultimate = Math.Clamp(_ultimate + energy, 0, Ultimate);
        }
        public override void Effect(string name, bool given)
        {
            if (!given && Same(name, Watch)) { _watch = 0; _calm = _period = 0; }
            if (!Same(name, "Buff_Shinku_Rage") || given == _furious) return;
            _furious = given;
            _ultimate = _skill = 0;
        }
        public override void Began(string ability)
        {
            if (Same(ability, "GA_Shinku_Skill_Rage")) _skill = 0;
            if (ability.Contains("Melee", StringComparison.OrdinalIgnoreCase) || ability.Contains("Skill", StringComparison.OrdinalIgnoreCase)) _calm = 0;
        }
        public override void Reset() { Blink(); _ultimate = _skill = 0; _furious = false; }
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
        const string Mind = "Buff_Nitsa078_Xinling", Soul = "Buff_Nitsa078_Hun", Gained = "Buff_Nitsa_Level4_DamageUp", Lent = "Buff_Nitsa_PsycheUp";
        /// <summary>One for the first piece that she spends, two for two, three for three (0x79ABA00).</summary>
        static readonly string[] Spent = ["Buff_Nitsa_GSkill_AtkUp", "Buff_Nitsa_GSkill_CritDamageUp", "Buff_Nitsa_DamageUpPsychicallyUp"];
        void Gain(string what, int times) { for (int i = 0; i < times; i++) { Again(what); if (Is.Has(4)) Again(Gained); } }
        void Spend()
        {
            int pieces = _done.Count(d => d);
            for (int i = 0; i < pieces; i++) Put(Spent[i]);
            Gain(Mind, pieces);
        }
        // While she rests, the support of another character spends her last piece (0x79B0270).
        public override void MateBegan(string ability)
        {
            int last = Array.FindLastIndex(_done, d => d);
            if (Is.Playing || !Fighting || last < 0 || !IsSupport(ability)) return;
            _done[last] = false;
            Put(Lent);
            Gain(Soul, 1);
            if (_enemy is { } enemy) { if (Is.Has(1)) Mark("Buff_Nitsa_Level1ResistPsyche", enemy); Mark("GE_Player_Nitsa_Blur_1_Damage", enemy); }
            if (!_done.Any(d => d)) End();
        }
        string? _enemy; // who the team fights
        public override void TeamHit(string attack, string author, string enemy) => _enemy = enemy;
        void Forget() { End(); Drop(Mind); Drop(Soul); _enemy = null; }
        public override void Hit(string attack) => Add(Row.Of("Gains", attack));
        public override void Ended(string ability)
        {
            if (Same(ability, IntoSkill)) Advance(Startup);
            else if (ability.StartsWith(Skill, StringComparison.OrdinalIgnoreCase) && _stage is >= First and <= Third) Advance(_stage);
        }
        // The attack that spends the three pieces, or the ultimate that takes them away.
        public override void Effect(string name, bool given)
        {
            if (!given) return;
            if (Same(name, "Buff_Nitsa_ClearBlue")) { Spend(); End(); }
            else if (Same(name, "Buff_Nitsa_Clear_SuiPian")) End();
        }
        public override void Swapped() { if (_stage is not (None or Startup)) Enter(Standby); }
        protected override void Fight(bool on) { if (!on) Forget(); else if (Is.Has(1)) Add(Most); }
        public override void Reset() => Forget();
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
        const string Strength = "Buff_Zankou_RealDamUp", Dots = "Buff_Zankou_MagicDotDamCritUp";
        bool _magic; bool? _told;
        public override void Effect(string name, bool given) { if (Same(name, "Buff_Zankou_MagicDur")) _magic = given; }
        // One effect for each of the two (0x79D58F0).
        protected override void Pass(double seconds)
        {
            if (_told == _magic) return;
            _told = _magic;
            Drop(_magic ? Strength : Dots);
            Give(_magic ? Dots : Strength);
        }
        public override void Reacted(int reaction) { if (Is.Has(2)) Give("Buff_Zankou_Lv2_ReactionCnt"); }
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

    /// <summary>Daffodill: the support of the others makes her next skill stronger (client 0x798B520, 0x798C010 and 0x798C500).</summary>
    internal sealed class Echoes(GaugeTables.Row row) : Gauge(row)
    {
        const string Count = "Buff_Daffodill_SkillCount", Up = "Buff_Daffodill_SkillDamUp", Skill = "GA_Daffodill_Skill";
        const int Most = 2;
        int _count;
        internal int Saved => _count;
        public override void MateBegan(string ability) { if (!IsSupport(ability)) return; _count = Math.Min(Most, _count + 1); Again(Count); }
        public override void Began(string ability)
        {
            if (!Same(ability, Skill) || _count == 0) return;
            for (int i = 0; i < _count; i++) Again(Up);
            _count = 0;
            Drop(Count);
        }
        public override void Ended(string ability) { if (Same(ability, Skill)) Drop(Up); }
        // What her ultimate marked pays when it loses its balance (client 0x798B750).
        const string Insight = "Buff_Daffodill_InsightTarget", Weak = "Buff_Daffodill_ResistChaosReduce", Burst = "GE_Player_Daffodill_ExtraUnbalance_Damage", Hunt = "GE_Player_Daffodill_UltraSkill";
        const double Sees = 45;
        readonly Dictionary<string, (int Times, double Until)> _seen = [];
        public override void TeamHit(string attack, string author, string enemy)
        {
            if (author != Row.CharacterId || !attack.StartsWith(Hunt, StringComparison.OrdinalIgnoreCase) || Now - _looked.GetValueOrDefault(enemy, double.MinValue / 2) < 1) return;
            _looked[enemy] = Now;
            var old = _seen.GetValueOrDefault(enemy);
            _seen[enemy] = (Math.Min(Is.Has(3) ? 2 : 1, (old.Until > Now ? old.Times : 0) + 1), Is.Has(3) ? double.MaxValue : Now + Sees);
        }
        readonly Dictionary<string, double> _looked = [];
        public override void Unbalanced(string enemy)
        {
            if (Is.Awaken >= 6) Mark(Weak, enemy);
            if (!_seen.TryGetValue(enemy, out var seen) || seen.Until <= Now) return;
            if (Is.Has(5)) for (int i = 0; i < seen.Times; i++) Mark(Burst, enemy);
            if (!Is.Has(3)) { _seen.Remove(enemy); Unmark(Insight, enemy); }
        }
        protected override void Fight(bool on) { if (!on) { _seen.Clear(); _looked.Clear(); } }
        public override void Reset() { _count = 0; Drop(Count); Drop(Up); }
        protected override IEnumerable<Field> Fields() => [];
    }

    /// <summary>Edgar: with his first awakening, the support of the others gives him a key (client 0x798B610).</summary>
    internal sealed class Keys(GaugeTables.Row row) : Gauge(row)
    {
        public override void MateBegan(string ability) { if (Is.Has(1) && IsSupport(ability)) Again("Buff_Edgar_TreatKey"); }
        // At six: each 3 % of health that anybody loses charges his ultimate, up to 20 until he uses it (client 0x798EB10).
        const float Part = 0.03f, MostCharge = 20;
        float _lost, _charged;
        public override void TeamHurt(float part)
        {
            if (Is.Awaken < 6) return;
            _lost += part;
            for (; _lost >= Part; _lost -= Part) if (_charged < MostCharge) { _charged++; Do(Good.Energy, 1); }
        }
        public override void Began(string ability) { if (Same(ability, "GA_Edgar_UltraSkill")) _charged = 0; }
        protected override IEnumerable<Field> Fields() => [];
    }

    /// <summary>Fadia: her ultimate gives her another attack until she does anything else (client 0x79C7890).</summary>
    internal sealed class Curse(GaugeTables.Row row) : Gauge(row)
    {
        const string Melee = "Buff_Fadia_GiveUltraMelee";
        static readonly string[] Ends = ["GA_Fadia_Appear", "GA_Fadia_Melee", "GA_Fadia_QTE", "GA_Fadia_Skill"];
        public override void Began(string ability)
        {
            if (Same(ability, "GA_Fadia_UltraSkill")) Put(Melee);
            else if (Ends.Any(e => Same(e, ability))) Drop(Melee);
        }
        /// <summary>Only the server puts her curse (client 0x79ACCC0). That it goes to those that her skill hits is deduced.</summary>
        public override void TeamHit(string attack, string author, string enemy)
        {
            if (author == Row.CharacterId && attack.StartsWith("GE_Player_Fadia_Skill", StringComparison.OrdinalIgnoreCase) && Now - _cursed.GetValueOrDefault(enemy, double.MinValue / 2) >= 1) { _cursed[enemy] = Now; Mark("Buff_Fadia_ZhouYin", enemy); }
        }
        readonly Dictionary<string, double> _cursed = [];
        protected override void Fight(bool on) => _cursed.Clear();
        protected override IEnumerable<Field> Fields() => [];
    }

    /// <summary>Cang: a word every three blows, and her skill spends what the first awakening saved (client 0x795FEC0).</summary>
    internal sealed class Words(GaugeTables.Row row) : Gauge(row)
    {
        const int Blows = 3;
        int _blows;
        public override void Hit(string attack)
        {
            if (!attack.StartsWith("GE_Player_Cang_Melee", StringComparison.OrdinalIgnoreCase) || !attack.EndsWith("_Damage", StringComparison.OrdinalIgnoreCase) || ++_blows < Blows) return;
            _blows = 0;
            Put("Buff_Cang_SpawnWordMelee");
            if (Is.Has(2)) Again("Buff_Cang023_Level2_AtkUP");
            if (_field && Is.Has(4)) Do(Good.Health, WordHeals);
        }
        const string Field_ = "Buff_CangUltraSkill_Field", Team = "Buff_Cang023_Level6_Extra_TeamAtkUP";
        const float WordHeals = 0.05f;
        bool _field;
        public override void Effect(string name, bool given)
        {
            if (!Same(name, Field_) || _field == given) return;
            _field = given;
            if (Is.Awaken < 6) return;
            if (given) Put(Team, To.Team); else DropAll(Team);
        }
        public override void Began(string ability) { if (Same(ability, "GA_Cang_Skill") || Same(ability, "GA_Cang_SkillA")) Drop("Buff_Cang023_Level1_SkillDamUP"); }
        protected override void Fight(bool on) => _blows = 0;
        protected override IEnumerable<Field> Fields() => [];
    }

    /// <summary>Elyms: each step of her authority saves strength for her next strong skill. The steps are of the client (0x7998A60); when it is spent is deduced.</summary>
    internal sealed class Power(GaugeTables.Row row) : Gauge(row)
    {
        const string Authority = "Buff_Elyms_Authority", Count = "Buff_Elyms_PowerE2DamUpCnt", Up = "Buff_Elyms_PowerE2DamUp", Skill = "GA_Elyms_Skill";
        const int Steps = 2, Most = 4, First = 1, Second = 3; // ElymsP1ToP2Stack and ElymsP2ToP3Lv2Stack
        const double CountSeconds = 15;
        int _step, _count; double _counted = double.MinValue / 2;
        public override void Effect(string name, bool given)
        {
            if (!Same(name, Authority)) return;
            if (!given) { _step = 0; return; }
            if (_step == Steps) return;
            _step++;
            int more = _step == 1 ? First : Is.Has(3) ? Second : 0;
            if (Now - _counted > CountSeconds) _count = 0;
            if (more > 0) _counted = Now;
            _count = Math.Min(Most, _count + more);
            for (int i = 0; i < more; i++) Again(Count);
        }
        public override void Began(string ability)
        {
            if (!Same(ability, Skill) || _step == 0 || _count == 0 || Now - _counted > CountSeconds) return;
            for (int i = 0; i < _count; i++) Again(Up);
            _count = 0;
            Drop(Count);
        }
        public override void Ended(string ability)
        {
            if (Same(ability, Skill)) Drop(Up);
            else if (ability.StartsWith("GA_Elyms_UltraSkill", StringComparison.OrdinalIgnoreCase)) { Put("Buff_Elyms_BackendManagement"); Drop(Authority); }
        }
        const double RingRest = 30;
        double _rung = double.MinValue / 2;
        protected override void Fight(bool on)
        {
            if (!on) Reset();
            else if (Is.Has(5) && Now - _rung >= RingRest) { _rung = Now; Do(Good.Ring, 100); }
        }
        public override void Reset() { _count = 0; Drop(Authority); Drop(Count); Drop(Up); }
        protected override IEnumerable<Field> Fields() => [];
    }
}
