using TwinCells.Platform;

// M1 GATE (migration design 1.5, 2.2 row 27; gap G2-B7-1 of offline verification; src/Platform/FaultGate.cs header): the
// per-hook fault gate of CoopPadFix (SRC PadFixRules.cs:269-288) as the reviewed subclass of the one FaultGate. Standard
// policy (8 consecutive or 64 total faults, as SRC's ConsecutiveLimit and TotalLimit). The C-side pad probe
// (CoopPadFixProbe.cs:126-141) reads every PadFixStatus value whose type is named PadFixGate, Faults through GetProperty and
// Tripped through GetField, so the type keeps its name and a public volatile bool FIELD Tripped, set once at the trip edge
// (OnTripped). SRC's members map to FaultGate's (G-PARITY GATE rows): Fail() -> FaultEdge() (true exactly once, at the
// trip), Name -> Owner, Faults, Ok(). A tripped hook only forwards to the game.
public sealed class PadFixGate : FaultGate
{
    public new volatile bool Tripped;
    public PadFixGate(string name) : base(name, FaultPolicies.Standard) { }
    protected override void OnTripped() => Tripped = true;
}
