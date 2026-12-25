using TwinCells.Difficulty;

// parts/10-Lobby/LobbyText.cs needs the game. Outside Spanish it passes these on to the rules, and so does this one. Test-Lobby2 covers Spanish.
internal static class LobbyText
{
    internal static string DifficultyName(CoopDifficulty level, bool russian) => CoopDifficultyRules.SavedName(level, russian);
    internal static string DifficultyText(string key, bool russian, params object[] args) => CoopDifficultyRules.Text(key, russian, args);
}
