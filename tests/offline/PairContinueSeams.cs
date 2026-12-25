using TwinCells.Pairs;

namespace TwinCells.Tests.Offline;

// The entry points that PairContinueTests.cs reaches through. A red run against 4633dfb9 compiles the same regression
// bodies with a replacement of this one file that maps each entry point to that build's behaviour (it had none of them).
public static partial class PairTests
{
    // PairNativeIO.CaptureDepartingGuest: the guest leaves a shared floor.
    private static void LeaveFloor(PairSession guest, PairSummary floor, HeroRecord hero) =>
        guest.Store.KeepDeparture(guest.CoopId!,floor.Seed,floor.Run,floor.Level,hero);
    // PairNativeIO.StoreFrozenHero: the guest leaves a Shared Loot run before the host has asked for the hero of this cut.
    private static void LeaveCut(PairSession guest, Guid cut, PairSummary floor, HeroRecord hero) =>
        guest.Store.KeepDeparture(guest.CoopId!,floor.Seed,floor.Run,"",hero,cut);
    // PairNativeIO.StoreFrozenHero: what this PC still holds of that hero when its player leaves.
    private static bool LeaveFrozen(PairSession guest, Guid cut)
    {
        if (guest.FrozenHero(cut,out var world,out int seed,out int run) is not { } hero) return false;
        guest.Store.KeepDeparture(world,seed,run,"",hero,cut);
        return true;
    }
    // PairNativeIO.AdvanceConfirmation: the partner's hero stands in the world.
    private static void PartnerArrives(PairSession s) => s.PartnerLoadEnded();
    // PairNativeIO.GetGame: the next native world starts.
    private static void EnterWorld(PairSession guest) { guest.Store.ForgetDeparture(); guest.Store.RebaseRefusal(); }
    // PairNativeIO.LoadFailed on the refusing PC, LobbySession.PartnerLoadRefused on the other one.
    private static void RefuseLoad(PairSession s) { s.CountLoadRefusal(); s.CountLoadRefusal(); s.NativeLoadFailed = true; }
    private static PairManifest? EarlierOffer(PairView v) => v.Earlier;
    private static void StepBack(PairExchange x) => x.StepBack();
}
