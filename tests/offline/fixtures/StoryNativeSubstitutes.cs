// Substitute only the V35 VM/proxy boundary. Compile the real native materialiser
// and menu coordinator against these shapes in a process with no game or network.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using TwinCells.Story;

namespace HaxeProxy.Runtime { public struct Ref<T> {} }
namespace ModCore.Utilities
{
    internal static class Strings { internal static dc.String AsHaxeString(this string text)=>new(text); }
}
namespace Hashlink.Virtuals
{
    internal sealed record virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_(object Value);
}
namespace dc
{
    using Serializable=Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;
    internal sealed record String(string Text);
    internal sealed class Main {}
    internal static class Hook_Main { internal delegate bool orig_onExit(Main main); }
    internal class NpcId { internal sealed class SewerCreature:NpcId {} internal sealed class TickPriest:NpcId {} }
    internal sealed class User
    {
        internal class ClassId { internal int __clid=>1; }
        internal static ClassId Class {get;}=new();
        internal tool.Meta itemMeta {get;}=new();
        internal tool.Story story {get;}=new();
        public string Weapon {get;set;}="empty";
        public int Cells {get;set;}
        public static explicit operator Serializable(User u)=>new(u);
    }
}
namespace dc.tool
{
    using Serializable=Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;
    internal sealed class GameData
    {
        internal class ClassId { internal int __clid=>2; }
        internal static ClassId Class {get;}=new();
        public string Blueprint {get;set;}="";
        public static explicit operator Serializable(GameData d)=>new(d);
    }
    internal sealed class Array<T> : List<T> { internal void push(T value)=>Add(value); }
    internal sealed class ItemProgress(dc.String id)
    {
        internal dc.String Id=>id;
        internal bool unlocked;
    }
    internal sealed class Meta
    {
        internal Array<dc.String> permanentItems=new();
        internal Array<ItemProgress> itemProgress=new();
        internal bool hasRevealedItem(dc.String id)=>itemProgress.Any(p=>p.Id==id);
        internal ItemProgress getItemProgress(dc.String id)=>itemProgress.Single(p=>p.Id==id);
        internal bool hasPermanentItem(dc.String id)=>permanentItems.Contains(id);
        internal bool hasUnlockedItem(dc.String id)=>hasRevealedItem(id) && getItemProgress(id).unlocked;
    }
    internal sealed class Counters : Dictionary<string,int>
    {
        internal object get(dc.String key)=>this[key.Text];
        internal bool exists(dc.String key)=>ContainsKey(key.Text);
        internal void set(dc.String key,object value)=>this[key.Text]=(int)value;
    }
    internal sealed class Story
    {
        internal readonly Counters counters=new();
        internal readonly Dictionary<string,int> Npcs=new();
        internal int? getNpcProgress(dc.NpcId id)=>Npcs.GetValueOrDefault(id.GetType().Name);
        internal void setNpcProgress(dc.NpcId id,int value)=>Npcs[id.GetType().Name]=value;
    }
    internal class Save
    {
        internal static Save Class {get;}=new();
        internal int HSIGN=>298757598;
        internal int CURRENT_FORMAT=>1;
        internal Func<dc.User,bool,dc.haxe.io.Bytes> genSave=(_,_)=>throw new Exception("Unexpected world serialization");
    }
}
namespace dc.haxe.ds {internal sealed class IntMap {}}
namespace dc.haxe.io
{
    internal sealed class Bytes
    {
        private readonly byte[] data;
        private GCHandle pinned;
        internal int length=>data.Length;
        internal IntPtr b=>pinned.AddrOfPinnedObject();
        internal static Bytes Class {get;}=new(0);
        internal Func<int,Bytes> alloc=>size=>new(size);
        private Bytes(int size) { data=new byte[size]; pinned=GCHandle.Alloc(data,GCHandleType.Pinned); }
        ~Bytes() { if (pinned.IsAllocated) pinned.Free(); }
        internal static Bytes From(byte[] raw){var value=new Bytes(raw.Length);raw.CopyTo(value.data,0);return value;}
    }
}
namespace dc.hxbit
{
    using Bytes=dc.haxe.io.Bytes;
    using Serializable=Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;
    internal sealed record Document(string Weapon,int Cells,string? Blueprint,string[] Items,Dictionary<string,bool> Progress,
        Dictionary<string,int> Counters,Dictionary<string,int> Npcs);
    internal sealed class Serializer
    {
        internal dc.haxe.ds.IntMap? refs;
        private dc.User? user;
        private dc.tool.GameData? run;
        private int index;
        internal static int Loads,Saves;
        internal void beginLoad(Bytes buffer,ref int offset)
        {
            if (refs==null || offset!=0 || !V35StoryUsers.Detached) throw new Exception("Native load scope");
            DeadCellsMultiplayerMod.GameDataSync.RequireLocalStorySerializer();
            Loads++;
            var d=JsonSerializer.Deserialize<Document>(V35StoryUsers.Copy(buffer))!;
            user=new(){Weapon=d.Weapon,Cells=d.Cells};
            foreach(var key in d.Items) user.itemMeta.permanentItems.Add(new(key));
            foreach(var e in d.Progress) user.itemMeta.itemProgress.Add(new(new(e.Key)){unlocked=e.Value});
            foreach(var e in d.Counters) user.story.counters.Add(e.Key,e.Value);
            foreach(var e in d.Npcs) user.story.Npcs.Add(e.Key,e.Value);
            run=d.Blueprint==null?null:new(){Blueprint=d.Blueprint};
        }
        internal object getRef(object type,int id)
        {
            if(index++==0 && type==dc.User.Class && id==1) return user!;
            if(index==2 && type==dc.tool.GameData.Class && id==2 && run!=null) return run;
            throw new Exception("Wrong native reference or order");
        }
        internal void endLoad(){ if(index!=(run==null?1:2)) throw new Exception("Lost native reference"); }
        internal void beginSave()
        {
            DeadCellsMultiplayerMod.GameDataSync.RequireLocalStorySerializer();
            if(!V35StoryUsers.Detached) throw new Exception("Live user serialized");
            Saves++;
        }
        internal void addKnownRef(Serializable value)
        {
            if(index++==0) user=(dc.User)value.Value; else run=(dc.tool.GameData)value.Value;
        }
        internal Bytes endSave(HaxeProxy.Runtime.Ref<int> position)=>Bytes.From(Encode(user!,run));
        internal static byte[] Encode(dc.User u,dc.tool.GameData? d)=>JsonSerializer.SerializeToUtf8Bytes(
            new Document(u.Weapon,u.Cells,d?.Blueprint,u.itemMeta.permanentItems.Select(s=>s.Text).ToArray(),
                u.itemMeta.itemProgress.ToDictionary(i=>i.Id.Text,i=>i.unlocked),u.story.counters,u.story.Npcs));
    }
}
namespace DeadCellsMultiplayerMod
{
    internal static class GameDataSync
    {
        internal static bool Remote=true;
        internal sealed class Scope(bool previous):IDisposable { public void Dispose()=>Remote=previous; }
        internal static Scope BeginLocalSerializerSaveScope(string reason){var s=new Scope(Remote);Remote=false;return s;}
        internal static T WithLocalStorySerializer<T>(Func<T> operation)
        {
            using var scope = BeginLocalSerializerSaveScope("Story.MSave");
            return operation();
        }
        internal static void RequireLocalStorySerializer(){if(Remote)throw new IOException("Foreign serializer");}
    }
    internal static class MUser
    {
        internal static string? Lineage="lineage";
        internal static string? GetCoopIdForSlot(int slot)=>Lineage;
        internal static string? GetCurrentCoopId()=>Lineage;
        internal static void ClearCoopId(int slot)=>Lineage=null;
    }
    internal static class LobbySession
    {
        internal const string MultiplayerSaveFolderName="MSave";
        internal static string MSave="";
        internal static bool Coop=true;
        internal static bool ShouldUseMultiplayerSaveStore()=>Coop;
        internal static int ResolveSaveSlotNumber(int? value)=>value??0;
        internal static string GetAbsoluteSavePath(string relative)=>MSave;
        internal sealed class Log { internal void Warning(string format,string message) {} }
        internal static Log? _log=null;
    }
}
namespace DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI
{
    internal static class MultiplayerUI { internal static void PushSystemMessage(string message) {} }
}
namespace TwinCells.UI { internal static class GameLanguage { internal static bool IsRussian() => false; } }
namespace TwinCells.Pairs
{
    internal static class PairMode { internal static bool Enabled => false; internal static PairSession? Bound => null; }
    internal sealed class PairSession { internal bool StoryBarrier() => true; }
}
