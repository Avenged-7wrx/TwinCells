// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;

namespace TwinCells.Platform.Haptics;

// Values are the catalogue row numbers shared by the action hooks and PCM/motor consumers.
internal enum CatalogueCue : byte
{
    None, Jump = 2, AirJump = 3, Roll = 5, Ledge = 6, DoorOpen = 7, DoorKick = 8, DoorBreak = 9,
    LiftStart = 10, LiftChain = 11, LiftStop = 12, Teleport = 13, Chest = 14,
    Gold = 15, Cell = 16, Item = 17, Scroll = 18, Parry = 23, Stomp = 25,
    Flask = 33, Fall = 34, Dive = 35, Climb = 36, Water = 37,
    Fire = 38, Poison = 39, Thaw = 40, Shock = 41, Curse = 42,
    EnemyBlock = 43, Shield = 44, Elite = 45, Flame = 46, Charge = 47, Ready = 48, Warning = 49,
    BossReady = 50, Trap = 51, BreakFloor = 52, Thunderclap = 53, Invest = 54, Forge = 55, Splat = 56, Partner = 57, Rescued = 58,
    // Internal phases share their parent's rate and ownership.
    HealRise = 64, DiveStart, ClimbMetal, ClimbWood, Wet, Wood, Vine, CurseKill, CurseEnd, BossFinish,
    Arc, Thunder, Chain, Whip, BossPhase, BossDeath, ClockBell, BankStop, Purchase, Alive, Count
}

internal static class CatalogueHaptics
{
    internal static int Interval(CatalogueCue cue) => cue switch
    {
        CatalogueCue.Jump => 100, CatalogueCue.AirJump => 85, CatalogueCue.Roll => 160, CatalogueCue.Ledge => 130,
        CatalogueCue.DoorOpen => 140, CatalogueCue.DoorKick => 130, CatalogueCue.DoorBreak => 120,
        CatalogueCue.LiftStart or CatalogueCue.LiftStop => 250, CatalogueCue.LiftChain => 125,
        CatalogueCue.Teleport => 600, CatalogueCue.Gold => 90,
        CatalogueCue.Item => 150, CatalogueCue.Scroll => 450, CatalogueCue.Parry => 75, CatalogueCue.Stomp => 180,
        CatalogueCue.Flask => 500, CatalogueCue.Dive => 110, CatalogueCue.Climb => 105,
        CatalogueCue.BreakFloor or CatalogueCue.Vine => 130,
        CatalogueCue.Poison => 140, CatalogueCue.Thaw => 150, CatalogueCue.Shock => 145,
        CatalogueCue.CurseKill or CatalogueCue.CurseEnd => 110,
        CatalogueCue.EnemyBlock => 55, CatalogueCue.Shield => 75, CatalogueCue.Elite => 220,
        CatalogueCue.BossReady or CatalogueCue.BossPhase or CatalogueCue.BossDeath => 250,
        CatalogueCue.Partner => 600,
        CatalogueCue.Forge or CatalogueCue.Purchase => 180,
        CatalogueCue.Thunderclap => 2000, CatalogueCue.ClockBell => 800, CatalogueCue.BankStop => 250,
        _ => 0
    };

    internal static MotorPulse Motor(CatalogueCue cue, float weight, bool echo = false)
    {
        (int low, int high, uint ms) = cue switch
        {
            CatalogueCue.Jump => (19,13,30u), CatalogueCue.AirJump => (8,24,27u), CatalogueCue.Roll => (18,10,55u),
            CatalogueCue.Ledge => (13,25,26u), CatalogueCue.DoorOpen => (16,19,36u),
            CatalogueCue.DoorKick => (42,27,48u), CatalogueCue.DoorBreak => (52,36,57u),
            CatalogueCue.LiftStart => (29,12,65u), CatalogueCue.LiftChain => (8,16,18u),
            CatalogueCue.LiftStop => (32,19,56u),
            CatalogueCue.Teleport => (13,25,60u), CatalogueCue.Chest => (18,22,41u),
            CatalogueCue.Gold => (3,14,17u), CatalogueCue.Cell => (7,20,26u), CatalogueCue.Item => (14,22,34u),
            CatalogueCue.Scroll when echo => (10,28,29u), CatalogueCue.Scroll => (15,24,32u),
            CatalogueCue.Parry => (27,50,36u), CatalogueCue.Stomp => (64,30,90u),
            CatalogueCue.Flask => (14,6,75u), CatalogueCue.Dive => (66,26,100u),
            CatalogueCue.Poison => (14,4,55u), CatalogueCue.CurseKill or CatalogueCue.CurseEnd => (12,10,40u),
            CatalogueCue.EnemyBlock => (25,8,45u), CatalogueCue.Shield => (46,21,75u),
            CatalogueCue.Elite or CatalogueCue.BossFinish => (64,23,100u),
            CatalogueCue.BossReady => (22,5,85u), CatalogueCue.BossPhase => (29,10,85u),
            CatalogueCue.Partner => (41,15,75u),
            CatalogueCue.Forge => (26,19,55u),
            CatalogueCue.Splat => (28,9,75u), CatalogueCue.Alive => (15,17,65u),
            CatalogueCue.BossDeath => (44,12,100u),
            CatalogueCue.BreakFloor => (62,25,95u),
            _ => (0,0,0u)
        };
        return new((ushort)Math.Round(low * 655.35 * weight), (ushort)Math.Round(high * 655.35 * weight), ms);
    }

    private readonly record struct Note(double From, double To, double Peak, int Attack, int Decay, int Start = 0, int Hold = 0);

    // Called by the render thread's mixer initializer before the first block. The callback sees only finished waves.
    internal static MotionMixer.Wave?[] MakeWaves()
    {
        var waves = new MotionMixer.Wave?[(int)CatalogueCue.Count];
        void Set(CatalogueCue cue, params Note[] notes)
        {
            int length = 0;
            foreach (var n in notes) length = Math.Max(length, (n.Start + n.Attack + n.Decay + n.Hold) * 48);
            var data = new float[length];
            foreach (var n in notes)
            {
                int count = (n.Attack + n.Decay + n.Hold) * 48;
                double phase = 0, sum = 0, window = 0;
                int start = n.Start * 48;
                double Envelope(int i)
                {
                    double attack = i / (48d * n.Attack);
                    if (cue == CatalogueCue.HealRise) attack = Math.Min(i / 240d, (.06+.16*attack)/.22);
                    return Math.Min(Math.Min(1,attack), (count-1-i)/(48d*n.Decay));
                }
                for (int i = 0; i < count; i++)
                {
                    double env = Envelope(i);
                    double sample = env * n.Peak * Math.Sin(phase);
                    data[start + i] += (float)sample;
                    window += env;
                    sum += sample;
                    double delta = cue == CatalogueCue.Fall ? (n.To-n.From)*Math.Min(1,i/48000d) :
                        (n.To - n.From) * i / (count - 1);
                    phase += 2 * Math.PI / 48000 * (n.From + delta);
                }
                for (int i = 0; i < count; i++) data[start + i] -= (float)(Envelope(i) * sum / window);
            }
            waves[(int)cue] = new MotionMixer.Wave(data);
        }
        Set(CatalogueCue.Jump, new Note(75,120,.20,4,30));
        Set(CatalogueCue.AirJump, new(165,215,.19,2,26), new(165,215,.076,2,26,32));
        Set(CatalogueCue.Roll, new Note(95,55,.18,8,54));
        Set(CatalogueCue.Ledge, new(180,180,.23,2,19), new(85,85,.1035,2,14,21));
        Set(CatalogueCue.DoorOpen, new(105,105,.17,4,32), new(190,190,.07,2,8));
        Set(CatalogueCue.DoorKick, new Note(70,70,.42,2,47));
        Set(CatalogueCue.DoorBreak, new(55,55,.48,2,55), new(205,205,.18,1,12,12), new(205,205,.10,1,12,27));
        Set(CatalogueCue.LiftStart, new Note(46,72,.25,12,58));
        Set(CatalogueCue.LiftChain, new(145,145,.11,2,17), new(205,205,.035,2,13));
        Set(CatalogueCue.LiftStop, new(50,50,.29,3,55), new(170,170,.10,2,22,18));
        Set(CatalogueCue.Teleport, new Note(90,200,.21,10,16,Hold:39));
        Set(CatalogueCue.Chest, new(120,120,.17,4,32), new(195,195,.12,2,13,36));
        Set(CatalogueCue.Gold, new Note(220,220,.09,2,14));
        Set(CatalogueCue.Cell, new Note(160,205,.15,3,27));
        Set(CatalogueCue.Item, new(130,130,.19,4,30), new(130,130,.076,4,25,36));
        Set(CatalogueCue.Scroll, new(125,125,.23,4,28), new(190,190,.23,4,28,45));
        Set(CatalogueCue.Fire, new(52,52,.025,4,5,Hold:491),
            new(183,205,.089,2,6,6), new(195,182,.11,2,7,67), new(208,178,.07,2,9,147),
            new(212,186,.12,2,8,194), new(197,208,.094,2,6,271), new(177,211,.08,2,11,352),
            new(206,184,.099,2,8,399), new(180,198,.087,2,6,468));
        Set(CatalogueCue.Poison, new Note(46,36,.20,10,55,Hold:20));
        Set(CatalogueCue.Thaw, new(205,127,.29,1,42,Hold:12), new(100,100,.11,1,23,17));
        Set(CatalogueCue.Shock, new(210,155,.24,1,11), new(210,155,.20,1,13,19,10));
        Set(CatalogueCue.Curse, new(42,42,.09,8,37,Hold:15), new(38,38,.045,8,37,94,15));
        Set(CatalogueCue.CurseKill, new Note(171,97,.23,1,32,Hold:12));
        Set(CatalogueCue.CurseEnd, new Note(171,97,.30,1,32,Hold:12));
        Set(CatalogueCue.Ready, new Note(181,181,.17,2,18,Hold:6));
        Set(CatalogueCue.EnemyBlock, new Note(88,62,.30,2,42,Hold:8));
        Set(CatalogueCue.Shield, new Note(64,48,.48,7,62,Hold:27));
        Set(CatalogueCue.Elite, new Note(78,39,.63,3,192,60,30));
        Set(CatalogueCue.BossFinish, new Note(72,29,.76,4,540,85,71));
        Set(CatalogueCue.BossReady, new Note(36,54,.35,80,205,Hold:275));
        Set(CatalogueCue.BossPhase, new(42,65,.45,45,138,Hold:107), new(65,39,.33,49,215,226));
        Set(CatalogueCue.BossDeath, new Note(63,29,.65,5,570,Hold:125));
        Set(CatalogueCue.Trap, new Note(188,114,.18,2,39,Hold:19));
        Set(CatalogueCue.Invest, new(150,160,.12,2,18,Hold:6), new(161,170,.12,2,18,65,Hold:7), new(172,182,.12,2,18,130,Hold:8));
        Set(CatalogueCue.Forge, new(102,102,.31,2,32,Hold:16), new(154,154,.23,2,32,85,Hold:11));
        Set(CatalogueCue.Purchase, new Note(201,140,.20,2,39,Hold:13));
        Set(CatalogueCue.Warning, new Note(143,143,.085,2,16,Hold:5));
        Set(CatalogueCue.Partner, new Note(86,46,.40,4,52,Hold:29));
        Set(CatalogueCue.Rescued, new(58,58,.18,9,38,Hold:18), new(83,83,.28,10,43,85,Hold:22),
            new(123,123,.44,14,77,180,Hold:34));
        Set(CatalogueCue.Splat, new(75,47,.36,4,71,Hold:15), new(185,163,.08,2,17));
        Set(CatalogueCue.Alive, new Note(55,126,.26,42,71,Hold:92));
        Set(CatalogueCue.Thunderclap, new Note(31,45,.14,64,265,Hold:51));
        Set(CatalogueCue.ClockBell, new Note(130,89,.12,5,114,Hold:31));
        Set(CatalogueCue.BankStop, new(50,50,.29,3,55), new(130,89,.12,5,114,Hold:31));
        Set(CatalogueCue.Flame, new Note(83,112,.22,35,42,Hold:923));
        Set(CatalogueCue.Arc, new Note(145,190,.27,14,33,Hold:953));
        Set(CatalogueCue.Thunder, new Note(145,190,.23,14,33,Hold:953));
        Set(CatalogueCue.Chain, new Note(91,128,.22,20,38,Hold:942));
        Set(CatalogueCue.Whip, new Note(165,105,.24,3,38,Hold:14));
        Set(CatalogueCue.Charge, new Note(72,133,.30,24,30,Hold:946));
        Set(CatalogueCue.Parry, new(210,210,.44,1,24), new(92,92,.18,2,22,25));
        Set(CatalogueCue.Stomp, new(43,43,.62,4,96), new(86,86,.18,3,37));
        Set(CatalogueCue.Flask, new(105,105,.12,4,21,Hold:5), new(92,92,.11,4,21,55,11), new(80,80,.08,4,21,108,17));
        Set(CatalogueCue.HealRise, new Note(46,85,.22,705,45));
        Set(CatalogueCue.Fall, new Note(36,58,.11,65,20,Hold:2915));
        Set(CatalogueCue.DiveStart, new Note(68,40,.095,5,23,Hold:12));
        Set(CatalogueCue.Dive, new(83,38,.66,3,115,Hold:27), new(110,110,.14,2,16));
        Set(CatalogueCue.Climb, new Note(96,96,.14,3,21,Hold:13));
        Set(CatalogueCue.ClimbMetal, new Note(156,156,.15,3,21,Hold:2));
        Set(CatalogueCue.ClimbWood, new Note(113,113,.14,3,21,Hold:9));
        Set(CatalogueCue.Water, new(90,65,.18,4,34,Hold:14), new(145,145,.045,2,12));
        Set(CatalogueCue.Wet, new Note(75,60,.14,5,29,Hold:9));
        Set(CatalogueCue.Wood, new Note(88,88,.10,4,24,Hold:6));
        Set(CatalogueCue.BreakFloor, new(74,35,.66,3,115,Hold:32), new(117,117,.13,2,17,22));
        Set(CatalogueCue.Vine, new Note(82,138,.25,26,83,Hold:126));
        return waves;
    }
}
