using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace TwinCells.Pairs;

internal static class PairFiles
{
    private static readonly JsonSerializerOptions Strict = new() { RespectRequiredConstructorParameters = true };
    internal static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    internal static bool IsHash(string? value) => value?.Length == 64 && value.All(c => char.IsAsciiHexDigitLower(c));
    internal static T Decode<T>(byte[] bytes) where T : class =>
        JsonSerializer.Deserialize<T>(bytes, Strict) ?? throw new InvalidDataException("Empty pair document");
    internal static T Decode<T>(JsonElement element) where T : class =>
        element.Deserialize<T>(Strict) ?? throw new InvalidDataException("Empty pair document");

    internal static FileStream Lock(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    internal static byte[] Read(string path, int limit)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 || stream.Length > limit) throw new InvalidDataException("Pair component outside size limit");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static void WriteNew(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    internal static void Atomic(string path, byte[] bytes, bool replace = true)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { WriteNew(temporary, bytes); Move(temporary, path, replace); }
        finally { File.Delete(temporary); }
    }

    private const int ReplaceExisting = 1, WriteThrough = 8;
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string replacement, int flags);

    // A file rename on the same volume that returns only after it reached the disk, so a power cut after an ACK cannot
    // fall back to the previous HEAD pointer, WAITING pointer or durable receipt. Directory renames (staged objects)
    // keep Directory.Move: Windows refuses write-through for them, and a lost object rename only makes recovery fall
    // back to the previous ticket. A missing source or path maps to FileNotFound/DirectoryNotFound; any other failure
    // is an IOException.
    internal static void Move(string from, string to, bool replace = false)
    {
        if (!OperatingSystem.IsWindows() || Directory.Exists(from))
        {
            if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to, replace);
            return;
        }
        if (MoveFileEx(Extended(from), Extended(to), WriteThrough | (replace ? ReplaceExisting : 0))) return;
        int error = Marshal.GetLastPInvokeError();
        throw error switch {
            2 => new FileNotFoundException("Pair move source missing", from),
            3 => new DirectoryNotFoundException("Pair move path missing: " + from),
            _ => new IOException("Pair move failed (" + error + "): " + to, unchecked((int)0x80070000) | error)
        };
    }

    // Pair paths can exceed MAX_PATH; the raw Win32 call needs the extended-length form that .NET adds by itself.
    private static string Extended(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }
}
