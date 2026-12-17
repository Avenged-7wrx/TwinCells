using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace TwinCells.Pairs;

internal static partial class PairFiles
{
    // Implemented by the offline crash test only. Calls disappear from the mod.
    static partial void DiskStep(string operation, string path);
    static partial void DiskMove(string from, string to);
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

    internal static void WriteNew(string path, byte[] bytes, bool durable = false)
    {
        // Avoid flushing tiny resident NTFS records. Reserve one block without
        // padding the image, also for the ticket that becomes HEAD. Durable
        // writes still use a normal handle and an explicit device flush.
        const int block = 4096;
        bool small = bytes.Length <= block && OperatingSystem.IsWindows();
        bool through = small && !durable;
        using (var stream = small
            ? new FileStream(path, new FileStreamOptions {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                BufferSize = 1, PreallocationSize = block, Options = through ? FileOptions.WriteThrough : FileOptions.None })
            : new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            DiskStep("create",path);
            stream.Write(bytes);
            if (!through) stream.Flush(flushToDisk: true);
        }
        // The offline recorder must be able to reopen this exclusive handle's file.
        DiskStep(through ? "write-through" : "write",path);
        if (!through) DiskStep("flush",path);
    }

    internal static void Atomic(string path, byte[] bytes, bool replace = true, bool durable = false)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { WriteNew(temporary, bytes, durable); Move(temporary, path, replace); }
        catch { File.Delete(temporary); throw; }
    }

    internal static void Barrier(string path)
    {
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            file.Flush(flushToDisk: true);
        DiskStep("flush",path);
    }

    internal static bool Torn(Exception ex) => ex is InvalidDataException or JsonException or EndOfStreamException;

    internal static void QuarantineFile(string root, string path, string name, string extension = "")
    {
        var folder = Directory.CreateDirectory(Path.Combine(root,"quarantine"));
        Move(path,Path.Combine(folder.FullName,name+"-"+Guid.NewGuid().ToString("N")+extension));
    }

    private const int ReplaceExisting = 1, WriteThrough = 8;
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existing, string replacement, int flags);

    // Keep write-through for file renames. Publication also flushes the installed
    // pointer explicitly before acknowledging it, independent of rename semantics.
    internal static void Move(string from, string to, bool replace = false)
    {
        if (!OperatingSystem.IsWindows() || Directory.Exists(from))
        {
            if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to, replace);
            DiskMove(from,to);
            DiskStep("rename",to);
            return;
        }
        if (MoveFileEx(Extended(from), Extended(to), WriteThrough | (replace ? ReplaceExisting : 0)))
        {
            DiskMove(from,to);
            DiskStep("rename",to);
            return;
        }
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
