// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System.Runtime.InteropServices;
using dc;
using dc.haxe.io;
using dc.hxbit;
using dc.tool;
using DeadCellsMultiplayerMod;
using HaxeProxy.Runtime;
using ModCore.Utilities;
using Serializable = Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;

namespace TwinCells.Story;

// Equivalent to the S_User and S_UserAndGameData branches of V35 Save.genSave/readSave.
// No game singleton, live hero, native pickup, unlock signal or User.onReload is invoked.
internal sealed class V35StoryUsers : IStoryUserChunks
{
    [ThreadStatic] private static int depth;
    internal static bool Detached => depth != 0;
    public int Signature => Save.Class.HSIGN;
    public int Format => Save.Class.CURRENT_FORMAT;

    internal static byte[] Copy(Bytes bytes)
    {
        if (bytes == null || bytes.length <= 0) throw new InvalidDataException("Empty native profile");
        var copy=new byte[bytes.length];
        Marshal.Copy(bytes.b,copy,0,copy.Length);
        return copy;
    }

    private static T Local<T>(Func<T> operation)
    {
        depth++;
        try { return GameDataSync.WithLocalStorySerializer(operation); }
        finally { depth--; }
    }

    public byte[] CreateProfile() => Local(()=>Copy(Save.Class.genSave.Invoke(new User(),false)));

    private static (User User, GameData? Run) Decode(byte[] chunk,bool withRun)
    {
        var bytes=Bytes.Class.alloc.Invoke(chunk.Length);
        Marshal.Copy(chunk,0,bytes.b,chunk.Length);
        var s=new Serializer { refs=new dc.haxe.ds.IntMap() };
        int offset=0;
        s.beginLoad(bytes,ref offset);
        var user=s.getRef(User.Class,User.Class.__clid) as User ?? throw new InvalidDataException("Missing native User");
        GameData? run=withRun ? s.getRef(GameData.Class,GameData.Class.__clid) as GameData ??
            throw new InvalidDataException("Missing native GameData") : null;
        s.endLoad();
        return (user,run);
    }

    public StoryProgress Read(byte[] chunk,bool withGameData) => Local(()=>Fields(Decode(chunk,withGameData).User));
    public byte[] Write(byte[] chunk,bool withGameData,StoryProgress target) => Local(()=>
    {
        var (user,run)=Decode(chunk,withGameData);
        var before=Fields(user);
        var meta=user.itemMeta;
        foreach (var item in Enum.GetValues<StoryItem>())
        {
            int bit=StoryProgress.Bit(item);
            if ((target.Items & ~before.Items & bit)!=0) meta.permanentItems.push(item.ToString().AsHaxeString());
        }
        if (target.BossCellHead && !before.BossCellHead)
        {
            var key="BossCellHead".AsHaxeString();
            var progress=meta.hasRevealedItem(key) ? meta.getItemProgress(key) : null;
            if (progress==null) { progress=new ItemProgress(key); meta.itemProgress.push(progress); }
            progress.unlocked=true;
        }
        var story=user.story;
        void Set(string key,int? old,int? value)
        {
            if (value.HasValue && old!=value) story.counters.set(key.AsHaxeString(),value.Value);
        }
        Set("kingKilled",before.KingKilled,target.KingKilled);
        Set("collectorMet",before.CollectorMet,target.CollectorMet);
        Set("collectorKilled",before.CollectorKilled,target.CollectorKilled);
        Set("giantKilled",before.GiantKilled,target.GiantKilled);
        Set("kickedBackByBerserk",before.KickedBackByBerserk,target.KickedBackByBerserk);
        Set("sawGiantDisapeared",before.SawGiantDisapeared,target.SawGiantDisapeared);
        Set("cavernDoorOpened",before.CavernDoorOpened,target.CavernDoorOpened);
        if (target.SewerCreature is int sewer && before.SewerCreature!=sewer) story.setNpcProgress(new NpcId.SewerCreature(),sewer);
        if (target.TickPriest is int priest && before.TickPriest!=priest) story.setNpcProgress(new NpcId.TickPriest(),priest);
        var s=new Serializer();
        s.beginSave();
        s.addKnownRef((Serializable)user);
        if (run!=null) s.addKnownRef((Serializable)run);
        return Copy(s.endSave(default(Ref<int>)));
    });

    private static StoryProgress Fields(User user)
    {
        var meta=user.itemMeta ?? throw new InvalidDataException("Missing native item metadata");
        var story=user.story ?? throw new InvalidDataException("Missing native story metadata");
        int items=0;
        foreach (var item in Enum.GetValues<StoryItem>())
            if (item!=StoryItem.None && meta.hasPermanentItem(item.ToString().AsHaxeString())) items|=StoryProgress.Bit(item);
        int? Get(string name)
        {
            var key=name.AsHaxeString();
            return story.counters.exists(key) ? System.Convert.ToInt32((object)story.counters.get(key)) : null;
        }
        return new(items,meta.hasUnlockedItem("BossCellHead".AsHaxeString()),Get("kingKilled"),Get("collectorMet"),
            Get("collectorKilled"),Get("giantKilled"),Get("kickedBackByBerserk"),story.getNpcProgress(new NpcId.SewerCreature()),
            story.getNpcProgress(new NpcId.TickPriest()),Get("sawGiantDisapeared"),Get("cavernDoorOpened"));
    }
}
