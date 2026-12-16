// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace TwinCells.Story;

// Only these two V35 data chunks contain the User selected by Save.readSave.
// All other chunks, including S_Game and its hero, are opaque bytes.
internal interface IStoryUserChunks
{
    int Signature { get; }
    int Format { get; }
    byte[] CreateProfile();
    StoryProgress Read(byte[] chunk, bool withGameData);
    byte[] Write(byte[] chunk, bool withGameData, StoryProgress target);
}

internal sealed class V35StoryImage(IStoryUserChunks users) : IStoryImageCodec
{
    private const int HeaderSize=59, FlagOffset=55, MaxPayload=256*1024*1024;
    private const int DataFlags=0b110001111; // user, game, user+gameData, date, version number, DLC mask
    private sealed record Image(byte[] Header, byte[]?[] Chunks);
    public byte[] EmptyProfile() => users.CreateProfile();
    // Called after Inspect has verified the header and its checksum.
    internal static bool ContainsRun(byte[] image) =>
        (BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(FlagOffset)) & 6) != 0;

    private Image Unpack(byte[] bytes)
    {
        if (bytes.Length<=HeaderSize || BinaryPrimitives.ReadInt32LittleEndian(bytes)!=users.Signature ||
            bytes[4]!=users.Format) throw new InvalidDataException("Invalid V35 MSave header");
        byte[] header=bytes[..HeaderSize];
        var signature=header.AsSpan(5,20).ToArray();
        header.AsSpan(5,20).Clear();
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha.AppendData(header);
        sha.AppendData(bytes.AsSpan(HeaderSize));
        if (!sha.GetHashAndReset().AsSpan().SequenceEqual(signature)) throw new InvalidDataException("Invalid V35 MSave checksum");
        int flags=BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(FlagOffset));
        if ((flags & 1)==0 || (flags & ~511)!=0) throw new InvalidDataException("Unknown V35 MSave flags");
        using var input=new MemoryStream(bytes,HeaderSize,bytes.Length-HeaderSize,false);
        using var zip=new ZLibStream(input,CompressionMode.Decompress);
        var chunks=new byte[]?[9];
        int total=0;
        Span<byte> size=stackalloc byte[4];
        try
        {
            for (int i=0;i<chunks.Length;i++)
            {
                if ((flags & DataFlags & (1<<i))==0) continue;
                zip.ReadExactly(size);
                int length=BinaryPrimitives.ReadInt32LittleEndian(size);
                if (length<0 || length>MaxPayload-total) throw new InvalidDataException("Invalid V35 chunk length");
                byte[] chunk=new byte[length];
                zip.ReadExactly(chunk);
                chunks[i]=chunk;
                total+=length;
            }
            if (zip.ReadByte()!=-1) throw new InvalidDataException("Unexpected V35 chunk data");
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Incomplete V35 chunk",ex); }
        return new(header,chunks);
    }

    private static byte[] Pack(Image image)
    {
        using var output=new MemoryStream();
        output.Write(image.Header);
        using (var zip=new ZLibStream(output,CompressionLevel.Optimal,true))
        {
            Span<byte> size=stackalloc byte[4];
            foreach (var chunk in image.Chunks)
            {
                if (chunk==null) continue;
                BinaryPrimitives.WriteInt32LittleEndian(size,chunk.Length);
                zip.Write(size);
                zip.Write(chunk);
            }
        }
        var result=output.ToArray();
        SHA1.HashData(result).CopyTo(result,5);
        return result;
    }

    public StoryFields Inspect(byte[] image)
    {
        var c=Unpack(image).Chunks;
        return new(users.Read(c[0]!,false),c[2] is { } run ? users.Read(run,true) : null);
    }

    public byte[] Project(byte[] bytes, StoryFields target)
    {
        var image=Unpack(bytes);
        var c=image.Chunks;
        if ((c[2]==null)!=(target.RunProfile==null)) throw new InvalidDataException("Detached run identity changed");
        if (users.Read(c[0]!,false)!=target.Profile) c[0]=users.Write(c[0]!,false,target.Profile);
        if (c[2] is { } run && users.Read(run,true)!=target.RunProfile) c[2]=users.Write(run,true,target.RunProfile!);
        return Pack(image);
    }
}
