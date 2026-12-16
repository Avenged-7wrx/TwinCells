// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;

namespace TwinCells.Platform.Haptics;

// Values are the catalogue row numbers shared by the action hooks and PCM/motor consumers.
internal enum CatalogueCue : byte
{
    None, Jump = 2, AirJump = 3, Roll = 5, Ledge = 6, DoorOpen = 7, DoorKick = 8, DoorBreak = 9,
    LiftStart = 10, LiftChain = 11, LiftStop = 12, Teleport = 13, Chest = 14
}

internal static class CatalogueHaptics
{
    internal static int Interval(CatalogueCue cue) => cue switch
    {
        CatalogueCue.Jump => 100, CatalogueCue.AirJump => 85, CatalogueCue.Roll => 160, CatalogueCue.Ledge => 130,
        CatalogueCue.DoorOpen => 140, CatalogueCue.DoorKick => 130, CatalogueCue.DoorBreak => 120,
        CatalogueCue.LiftStart or CatalogueCue.LiftStop => 250, CatalogueCue.LiftChain => 125,
        CatalogueCue.Teleport => 600,
        _ => 0
    };

    internal static MotorPulse Motor(CatalogueCue cue, float weight)
    {
        (int low, int high, uint ms) = cue switch
        {
            CatalogueCue.Jump => (19,13,30u), CatalogueCue.AirJump => (8,24,27u), CatalogueCue.Roll => (18,10,55u),
            CatalogueCue.Ledge => (13,25,26u), CatalogueCue.DoorOpen => (16,19,36u),
            CatalogueCue.DoorKick => (42,27,48u), CatalogueCue.DoorBreak => (52,36,57u),
            CatalogueCue.LiftStart => (29,12,65u), CatalogueCue.LiftChain => (8,16,18u),
            CatalogueCue.LiftStop => (32,19,56u),
            CatalogueCue.Teleport => (13,25,60u), CatalogueCue.Chest => (18,22,41u),
            _ => (0,0,0u)
        };
        return new((ushort)Math.Round(low * 655.35 * weight), (ushort)Math.Round(high * 655.35 * weight), ms);
    }

    private readonly record struct Note(double From, double To, double Peak, int Attack, int Decay, int Start = 0, int Hold = 0);

    // Called by the render thread's mixer initializer before the first block. The callback sees only finished waves.
    internal static MotionMixer.Wave?[] MakeWaves()
    {
        var waves = new MotionMixer.Wave?[(int)CatalogueCue.Chest + 1];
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
                double Envelope(int i) => Math.Min(Math.Min(1, i / (48d * n.Attack)), (count - 1 - i) / (48d * n.Decay));
                for (int i = 0; i < count; i++)
                {
                    double env = Envelope(i);
                    double sample = env * n.Peak * Math.Sin(phase);
                    data[start + i] += (float)sample;
                    window += env;
                    sum += sample;
                    phase += 2 * Math.PI / 48000 * (n.From + (n.To - n.From) * i / (count - 1));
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
        return waves;
    }
}
