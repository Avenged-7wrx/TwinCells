// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
//
// The extension tail of a protocol 113 HELLO or WELCOME (docs/protocol-113.md, "Extension tail"). Pure rules only: the
// connections keep their negotiated sets in legacy/server/server.NetNode.Extensions.cs.
using System.Text;

namespace TwinCells.Network;

[Flags]
internal enum Extension113
{
    None = 0,
    Move2 = 1,
    HitRes1 = 2,
    Recoil1 = 4,
    Cc1 = 8,
    LiftReq1 = 16,
    Cue1 = 32,
    Vel1 = 64,
    Pose60 = 128,
    Rooms1 = 256,
    JoinWait1 = 512,
    RunClock1 = 1024
}

internal static class Extensions113
{
    /// <summary>Largest HELLO or WELCOME, line feed included.</summary>
    internal const int MaxFrameBytes = 512;

    // Wire order. An extension can only need rows above it, and `Base`, a CSF token of the same line. +csfelev1 needs the
    // check: two players who both switched the elevator module off connect without it.
    internal static readonly (Extension113 Id, string Token, bool Required, Extension113 Needs, string Base)[] Table =
    [
        (Extension113.Move2, "+move2", true, Extension113.None, ""),
        (Extension113.HitRes1, "+hitres1", true, Extension113.Move2, ""),
        (Extension113.Recoil1, "+recoil1", true, Extension113.HitRes1, ""),
        (Extension113.Cc1, "+cc1", true, Extension113.Recoil1, ""),
        (Extension113.LiftReq1, "+liftreq1", false, Extension113.None, "+csfelev1"),
        (Extension113.Cue1, "+cue1", false, Extension113.Cc1, ""),
        (Extension113.Vel1, "+vel1", false, Extension113.None, ""),
        (Extension113.Pose60, "+pose60", false, Extension113.Vel1, ""),
        (Extension113.Rooms1, "+rooms1", false, Extension113.None, ""),
        (Extension113.JoinWait1, "+joinwait1", false, Extension113.None, ""),
        (Extension113.RunClock1, "+runclock1", false, Extension113.None, "")
    ];

    private static int s_ready;

    /// <summary>
    /// Turns one extension on for the sessions created after this call. Call it once the handlers are installed, before
    /// the first session. Nothing is advertised without it.
    /// </summary>
    internal static void MarkReady(Extension113 extension) => Interlocked.Or(ref s_ready, (int)extension);

    /// <summary>For a handler that switches itself off. Sessions created later no longer offer it.</summary>
    internal static void Withdraw(Extension113 extension) => Interlocked.And(ref s_ready, ~(int)extension);

    /// <summary>
    /// What a new session offers after its own WELCOME, the longer of the two lines. A token waits for its
    /// prerequisites. A tail that does not fit the frame is not offered at all, so neither line is ever cut.
    /// </summary>
    internal static Extension113 Offer(Func<string> welcome)
    {
        var ready = (Extension113)Volatile.Read(ref s_ready);
        if (ready == Extension113.None) return ready;
        var line = welcome();
        var offer = Extension113.None;
        foreach (var row in Table)
            if ((ready & row.Id) != 0 && (offer & row.Needs) == row.Needs && line.Contains(row.Base)) offer |= row.Id;
        return Encoding.UTF8.GetByteCount(Append(line, offer)) <= MaxFrameBytes ? offer : Extension113.None;
    }

    internal static string Append(string line, Extension113 offer)
    {
        if (offer == Extension113.None) return line;
        var text = new StringBuilder(line.TrimEnd('\r', '\n'));
        foreach (var row in Table)
            if ((offer & row.Id) != 0) text.Append(row.Token);
        return text.Append('\n').ToString();
    }

    /// <summary>The tokens of a set in wire order, for the log.</summary>
    internal static string Tokens(Extension113 set) =>
        set == Extension113.None ? "-" : Append(string.Empty, set).TrimEnd('\n');

    /// <summary>
    /// Removes a complete tail and returns its set. Any other ending (a partial, unknown, repeated or misordered token,
    /// an oversized frame) leaves the whole line alone, and the exact build check behind this one refuses it.
    /// </summary>
    internal static Extension113 Strip(ref string line)
    {
        if (string.IsNullOrEmpty(line)) return Extension113.None;
        var rest = line.AsSpan().TrimEnd("\r\n");
        if (Encoding.UTF8.GetByteCount(rest) >= MaxFrameBytes) return Extension113.None;
        var found = Extension113.None;
        int above = Table.Length;
        for (int plus; (plus = rest.LastIndexOf('+')) >= 0; rest = rest[..plus])
        {
            int row = Table.Length - 1;
            while (row >= 0 && !rest[plus..].SequenceEqual(Table[row].Token)) row--;
            if (row < 0) break;
            if (row >= above) return Extension113.None;
            above = row;
            found |= Table[row].Id;
        }
        if (found != Extension113.None) line = rest.ToString();
        return found;
    }

    /// <summary>
    /// Why this pair of offers cannot play together, or null. `core` is the peer's line without its tail. `shown` is the
    /// one difference to print beside the peer's build.
    /// </summary>
    internal static string? Refusal(Extension113 local, Extension113 remote, string core, out string shown)
    {
        shown = "";
        foreach (var row in Table)
        {
            bool theirs = (remote & row.Id) != 0;
            string reason;
            if (theirs && ((remote & row.Needs) != row.Needs || !core.Contains(row.Base)))
                reason = "an extension came without its prerequisite: ";
            else if (row.Required && theirs != ((local & row.Id) != 0))
                reason = theirs ? "this build lacks the required extension " : "the peer lacks the required extension ";
            else continue;
            // No words here: this lands inside a localised sentence.
            shown = theirs ? row.Token : " (-" + row.Token[1..] + ")";
            return reason + row.Token;
        }
        return null;
    }
}
