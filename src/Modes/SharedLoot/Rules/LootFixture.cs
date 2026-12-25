using System.Globalization;

namespace TwinCells.Modes.SharedLoot;

// Something in the level that pays money once: both PCs have a copy of it and know it by its kind and its cell.
// Detail: the hits a gold pile or a camp fire has left, the item of a gem that has lain in the room from the start, or the mark of a
// wall that a player with BetterSecrets has broken.
internal readonly record struct LootFixture(char Kind,int X,int Y,string Detail)
{
    internal const char Nugget = 'N', Wall = 'W', Ground = 'H', Pile = 'G', Cursed = 'K', Gem = 'J', Fire = 'F';
    internal const string Better = "B";

    internal string Source => FormattableString.Invariant($"{Kind}{X}.{Y}");
    internal string Name => Detail.Length == 0 ? Source : Source + "Q" + Detail;
    internal bool HasHits => Kind is Pile or Fire;
    internal int Left => HasHits ? int.Parse(Detail,NumberStyles.None,CultureInfo.InvariantCulture) : 0;

    // The producer of coins and gem items (LootSpawn.Producer) is the place alone.
    internal static bool IsSource(string? text) => text is { Length:>0 } && !text.Contains('Q') &&
        TryRead(text[0] == Pile ? text + "Q0" : text,out _);

    internal static bool TryRead(ReadOnlySpan<char> text,out LootFixture fixture)
    {
        fixture = default;
        if (text.Length is < 4 or > 96 || text[0] is not (Nugget or Wall or Ground or Pile or Cursed or Gem or Fire)) return false;
        int dot = text.IndexOf('.'), detail = text.IndexOf('Q');
        if (dot < 2 || detail >= 0 && detail < dot + 2) return false;
        var extra = detail < 0 ? default : text[(detail+1)..];
        if (!Cell(text[1..dot],out int x) || !Cell(text[(dot+1)..(detail < 0 ? text.Length : detail)],out int y) ||
            !(text[0] switch
            {
                Pile or Fire => extra.Length is 1 or 2 && extra.IndexOfAnyExceptInRange('0','9') < 0,
                Gem => extra.Length is > 0 and <= 64 && extra.IndexOfAnyExcept(Letters) < 0,
                Wall or Ground when detail >= 0 => extra is Better,
                _ => detail < 0
            })) return false;
        fixture = new(text[0],x,y,extra.ToString());
        return true;
    }

    private static readonly System.Buffers.SearchValues<char> Letters =
        System.Buffers.SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz");
    private static bool Cell(ReadOnlySpan<char> text,out int cell) =>
        int.TryParse(text,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out cell) && cell is >= -32768 and <= 32768;
}
