using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TwinCells.Story;

namespace TwinCells.Tests.Offline;

// The file envelope, SHA-1, chunk order, compression, atomic files, journal and
// projection use production code. Only hxbit object construction runs on a substitute heap.
public static class StoryDiskFixture
{
    internal sealed record Heap(StoryProgress Story,string Weapon,int Cells,string Blueprint,int Seed,string Unrelated);
    internal sealed class Users : IStoryUserChunks
    {
        public int Signature=>298757598; // V35 tool.$Save.HSIGN, f#38002 op50370
        public int Format=>1;
        public byte[] CreateProfile()=>Image("empty",0,null);
        public StoryProgress Read(byte[] data,bool run)=>Unheap(data).Story;
        public byte[] Write(byte[] data,bool run,StoryProgress target)=>
            JsonSerializer.SerializeToUtf8Bytes(Unheap(data) with {Story=target});
    }
    internal static readonly V35StoryImage Codec=new(new Users());
    internal static readonly StoryProgress Empty=new();
    internal static readonly Guid Session=new("11111111-2222-3333-4444-555555555555");
    internal const string Local="lan:11111111111111111111111111111111", Other="lan:22222222222222222222222222222222";
    internal static Heap Unheap(byte[] data)=>JsonSerializer.Deserialize<Heap>(data)!;
    internal static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    internal static byte[] Image(string weapon,int cells,StoryProgress? run,StoryProgress? story=null)
    {
        var user=new Heap(story??Empty,weapon,cells,"bp-"+weapon,719,"unreviewed-"+weapon);
        var pieces=new SortedDictionary<int,byte[]> {
            [0]=JsonSerializer.SerializeToUtf8Bytes(user),[3]=BitConverter.GetBytes(1467812345L),
            [7]=BitConverter.GetBytes(35),[8]=new byte[]{3}
        };
        if (run!=null)
        {
            pieces[1]=Encoding.UTF8.GetBytes("opaque world / "+weapon+" / "+cells);
            pieces[2]=JsonSerializer.SerializeToUtf8Bytes(user with {Story=run,Seed=911});
        }
        byte[] header=new byte[59];
        BinaryPrimitives.WriteInt32LittleEndian(header,new Users().Signature);
        header[4]=1;
        Encoding.ASCII.GetBytes("2024-08-19").CopyTo(header,45);
        int flags=64|32;
        foreach (int i in pieces.Keys) flags|=1<<i;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(55),flags);
        using var buffer=new MemoryStream();
        buffer.Write(header);
        using (var z=new ZLibStream(buffer,CompressionLevel.Optimal,true))
            foreach (var piece in pieces.Values) { z.Write(BitConverter.GetBytes(piece.Length)); z.Write(piece); }
        var result=buffer.ToArray();
        SHA1.HashData(result).CopyTo(result,5);
        return result;
    }

    // Independent reader used for field/digest assertions, including opaque chunks.
    internal static Dictionary<int,byte[]> Chunks(byte[] image)
    {
        var copy=(byte[])image.Clone();
        var sum=copy[5..25]; Array.Clear(copy,5,20);
        Require(SHA1.HashData(copy).SequenceEqual(sum),"native checksum");
        using var input=new MemoryStream(copy[59..]);
        using var zip=new ZLibStream(input,CompressionMode.Decompress);
        using var r=new BinaryReader(zip);
        int flags=BitConverter.ToInt32(copy,55);
        var pieces=new Dictionary<int,byte[]>();
        foreach(int i in new[]{0,1,2,3,7,8})
            if((flags&(1<<i))!=0) pieces[i]=r.ReadBytes(r.ReadInt32());
        Require(zip.ReadByte()==-1,"trailing native payload");
        return pieces;
    }

    internal static void Require(bool ok,string message) { if (!ok) throw new Exception(message); }
    internal static void Fails(Action body,string message)
    {
        try { body(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException) { return; }
        throw new Exception("Allowed "+message);
    }
    internal static string Dir(string root,string who="pc")=>Directory.CreateDirectory(Path.Combine(root,who,"MSave")).FullName;
    internal static string Live(string folder,int slot=0)=>Path.Combine(folder,"user_"+slot+".dat");
    internal static StoryFact Award(StoryPlayer p,int n=1)=>new(p,
        new("lineage",Session,1,1,1,n,n,StoryKind.Commit,0),n,new(StoryRoute.Vine,StoryItem.LadderKey,"vine",0),
        Other,n,0,0,Empty,new(StoryProgress.Bit(StoryItem.LadderKey)));

    public static void CrashWriter(string folder,string where)
    {
        var point=Enum.Parse<StoryWritePoint>(where);
        bool armed=false;
        var slot=new ManualStorySlot(folder,0,Codec,p=>
        {
            if (armed && p==point)
            {
                File.WriteAllText(Path.Combine(folder,"reached"),where);
                Process.GetCurrentProcess().Kill();
                throw new Exception("kill returned");
            }
        });
        var store=slot.Select(Local,false);
        armed=true;
        store.Append(StoryCursor.Empty,Award(store.Player));
        store.Checkpoint();
        throw new Exception("Writer missed crash point "+where);
    }
    public static void ColdAfterKill(string folder,string where)
    {
        Require(File.ReadAllText(Path.Combine(folder,"reached"))==where,"wrong writer exit");
        bool committed=where!=nameof(StoryWritePoint.BeforeReceipt);
        var slot=new ManualStorySlot(folder,0,Codec);
        var history=slot.RecoverExisting()!;
        Require(history.Saved==history.Durable && history.Saved.Number==(committed?1:0),"cold revision");
        var fields=Codec.Inspect(File.ReadAllBytes(Live(folder)));
        Require(fields.Profile.Items==(committed?1:0),"cold payout field");
        var bytes=File.ReadAllBytes(Live(folder));
        slot.RecoverExisting();
        Require(bytes.SequenceEqual(File.ReadAllBytes(Live(folder))),"repeat read wrote native file");
    }
}
