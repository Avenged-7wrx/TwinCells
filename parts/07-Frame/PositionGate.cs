using System;

// Compatibility switch for the producer now owned by NetNode. No patch is installed.
public static class PositionGate
{
    public const string Owner = "CoopFrameFix.PositionGate.20261110";
    public static bool Ready { get; private set; }
    public static bool Disabled { get; private set; }
    public static string InitializationError => null;

    public static void Install()
    {
        Disabled = Environment.GetEnvironmentVariable("COOP_FRAME_POSGATE_DISABLE") == "1";
        NetNode.LimitPositionOffers = !Disabled;
        Ready = true;
    }
}
