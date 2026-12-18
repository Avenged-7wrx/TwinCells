using dc.en;
using dc.hxbit;
using dc.pr;
using dc.tool;
using HaxeProxy.Runtime;
using Hashlink.Proxy;
using Hashlink.Proxy.Objects;
using Hashlink.Proxy.Values;
using Hashlink.Reflection.Types;
using GhostKing = DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing;
using ArrayObj = dc.hl.types.ArrayObj;
using Serializable = Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_;

namespace TwinCells.Pairs;

// The pinned addKnownRef/addAnyRef both write addObjRef BEFORE consulting refs. Seeding
// that table at this boundary keeps a real native body with explicit, rebindable world edges.
internal static class NativeHeroBody
{
    private sealed class CaptureScope(Game game, Serializer writer, HashSet<IntPtr> owned)
    {
        internal readonly Game Game = game;
        internal readonly Serializer Writer = writer;
        internal readonly HashSet<IntPtr> Owned = owned;
        internal readonly Dictionary<int,WorldRef> Anchors = new();
    }
    [ThreadStatic] private static CaptureScope? capture;
    [ThreadStatic] internal static HashSet<IntPtr>? SharedGuard;
    [ThreadStatic] internal static HashSet<IntPtr>? ReplicaPrivate;
    [ThreadStatic] internal static Dictionary<IntPtr,WorldRef>? ContextRefs;
    [ThreadStatic] internal static Dictionary<int,HaxeObject>? LoadedRefs;
    [ThreadStatic] internal static WorldRef[]? ExpectedRefs;
    [ThreadStatic] private static HaxeObject? parent;
    [ThreadStatic] private static HaxeObject? referring;
    [ThreadStatic] private static bool inGameChunk;
    [ThreadStatic] private static List<(HaxeObject Object,int Id)>? trace;
    internal static readonly bool TraceRefusals = Environment.GetEnvironmentVariable("COOP_PROBE") == "1";
    internal static bool Replica(object? value)
    {
        if (value is GhostKing) return true;
        if (value is not dc.Entity e) return false;
        foreach (var king in DeadCellsMultiplayerMod.ModEntry.clients)
            if (king!=null && king.HashlinkPointer==e.HashlinkPointer) return true;
        return false;
    }

    internal static HashSet<IntPtr>? ReplicaComponents()
    {
        HashSet<IntPtr>? found=null;
        void Add(HaxeObject? value) { if(value!=null) (found??=new()).Add(value.HashlinkPointer); }
        foreach (var ghost in DeadCellsMultiplayerMod.ModEntry.clients)
        {
            if(ghost==null) continue;
            Add(ghost.inventory); Add(ghost.cd); Add(ghost.head); Add(ghost.kingWeaponsManager);
            var items=ghost.inventory?.items;
            for(int i=0;items!=null && i<items.length;i++) if(items.getDyn(i) is InventItem item) Add(item);
        }
        return found;
    }

    // Targets/tracking/parent slots are typed Entity on the pin. After Continue each seat
    // has a different local hero. Bind such a slot to the shared Hero placeholder. Other
    // occurrences must go through a known list projection or the strict refusal below.
    private static bool TargetSlot(HaxeObject? owner,HaxeObject obj)
    {
        if (owner==null || !Replica(obj)) return false;
        // Only Entity-valued fields read by serialize in the pinned bytecode.
        foreach (var name in TargetFields)
            if (owner.GetType().GetProperty(name) is { } p && p.PropertyType==typeof(dc.Entity) &&
                p.GetValue(owner) is dc.Entity target && Same(obj,target)) return true;
        return false;
    }
    private static readonly string[] TargetFields=("aTarget currentTarget e focused focusedPet grabbed ignoredItem item " +
        "lastTriggerer magnetedTo nemesisTarget owner parent revealer shieldTarget snappedEnt source target tJumpTarget tracked").Split(' ');

    internal static ArrayObj? WithoutReplicas(ArrayObj? list)
    {
        ArrayObj? filtered=null;
        for (int i=0;list!=null && i<list.length;i++)
        {
            var value=list.getDyn(i);
            if (Replica(value) || value is MobThreat row && Replica(row.e))
            {
                if (filtered!=null) continue;
                filtered=(ArrayObj)ModCore.Utilities.ArrayUtils.CreateDyn().array;
                for (int j=0;j<i;j++) filtered.push(list.getDyn(j));
            }
            else filtered?.push(value);
        }
        return filtered ?? list;
    }

    internal static void WriteLevel(Hook_Level.orig_serialize orig,Level level,Serializer s)
    {
        if (!NativeProjection.Writing) { orig(level,s); return; }
        var saved=level.savedEntities;
        try { level.savedEntities=WithoutReplicas(saved)!; orig(level,s); }
        finally { level.savedEntities=saved; }
    }
    internal static void WriteTeam(Hook_Team.orig_serialize orig,Team team,Serializer s)
    {
        if (!NativeProjection.Writing) { orig(team,s); return; }
        var members=team.members;
        try { team.members=WithoutReplicas(members)!; orig(team,s); }
        finally { team.members=members; }
    }
    internal static void WriteMob(Hook_Mob.orig_serialize orig,Mob mob,Serializer s)
    {
        if (!NativeProjection.Writing) { orig(mob,s); return; }
        var threats=mob.threatList;
        try { mob.threatList=WithoutReplicas(threats)!; orig(mob,s); }
        finally { mob.threatList=threats; }
    }

    internal static void Known(Hook_Serializer.orig_addKnownRef orig, Serializer s, Serializable value)
    {
        if (value == null || !NativeProjection.Writing) { orig(s,value!); return; }
        var old=parent; var before=referring;
        var gameChunk=inGameChunk;
        var obj=value.AsObject<HaxeObject>();
        if (TargetSlot(old,obj)) { orig(s,NativeProjection.Source!.hero.ToVirtual<Serializable>()); return; }
        if (old==null) inGameChunk=obj is Game;
        if (TraceRefusals) (trace ??= new()).Add((obj,value.__uid));
        try { referring=old; parent=obj; orig(s,value); }
        finally { if (TraceRefusals) trace!.RemoveAt(trace.Count-1); referring=before; parent=old; inGameChunk=gameChunk; }
    }

    internal static void Any(Hook_Serializer.orig_addAnyRef orig, Serializer s, Serializable value)
    {
        if (value == null || !NativeProjection.Writing) { orig(s,value!); return; }
        var old=parent; var before=referring;
        var obj=value.AsObject<HaxeObject>();
        if (TargetSlot(old,obj)) { orig(s,NativeProjection.Source!.hero.ToVirtual<Serializable>()); return; }
        if (TraceRefusals) (trace ??= new()).Add((obj,value.__uid));
        try { referring=old; parent=obj; orig(s,value); }
        finally { if (TraceRefusals) trace!.RemoveAt(trace.Count-1); referring=before; parent=old; }
    }

    internal static void ReadContext(Hook_Serializer.orig_endLoad orig,Serializer s)
    {
        // Save.readSave reads User, Game, and backup in separate hxbit tables.
        // Only the Game table can supply public components for a full-world body.
        if (NativeProjection.Reading && ExpectedRefs is { Length:>0 } expected && LoadedRefs != null &&
            References(s).Any(pair=>pair.Value.AsObject<HaxeObject>() is Game))
            foreach (var link in expected)
            {
                var raw=s.refs.get(link.Uid);
                var obj=raw is Serializable serial ? serial.AsObject<HaxeObject>() : raw as HaxeObject;
                if (!PublicComponent(obj) || obj?.GetType().FullName != link.Type) continue;
                if (LoadedRefs.TryGetValue(link.Uid,out var prior) && !Same(prior,obj))
                    throw new InvalidDataException("Ambiguous shared component UID");
                LoadedRefs[link.Uid]=obj!;
            }
        orig(s);
    }

    private static bool PublicComponent(HaxeObject? obj) => obj is InventItem or dc.Power or CPoint or
        dc.level.Room or dc.level.LevelMap or dc.Viewport;

    internal static void Reference(Hook_Serializer.orig_addObjRef orig, Serializer s, Serializable value)
    {
        var scope = capture;
        if (value == null || (scope == null && SharedGuard == null)) { orig(s,value!); return; }
        var obj = value.AsObject<HaxeObject>();
        if (SharedGuard != null && (Replica(obj) || ReplicaPrivate?.Contains(obj.HashlinkPointer)==true))
            throw Refusal("Partner replica in shared pair world",obj,value.__uid);
        if (SharedGuard?.Contains(obj.HashlinkPointer) == true)
        {
            // These are independently serialized world values (e.g. Pet.item, Bullet.itemAmmoRef,
            // Power.item and the level's active powers). Reuse their native identity when the
            // original owner's private body is decoded. Never publish an Inventory or hero manager.
            bool contextual = obj switch {
                // Every native Item-bearing field in the pinned world schema belongs
                // to a Power, an Entity (also grenades, ammo and floor fixtures), or
                // the paired/alternate item of an already matched item. The body's
                // private Inventory and its list remain outside the world stream.
                InventItem => referring is dc.Power or dc.Entity ||
                    referring is InventItem previous && ContextRefs?.ContainsKey(previous.HashlinkPointer)==true,
                dc.Power or CPoint or dc.level.Room or dc.level.LevelMap or dc.Viewport => true,
                _ => false };
            if (!inGameChunk || ContextRefs==null || !contextual)
                throw Refusal("World refers directly to a private hero component",obj,value.__uid);
            if (value.__uid == 0 || ContextRefs.Count >= 2048 && !ContextRefs.ContainsKey(obj.HashlinkPointer))
                throw new InvalidDataException("Invalid shared component UID");
            ContextRefs[obj.HashlinkPointer]=new(value.__uid,"component",Type:obj.GetType().FullName);
        }
        orig(s,value);
        if (scope == null || scope.Writer.HashlinkPointer != s.HashlinkPointer) return;
        var id = value.__uid;
        if (scope.Anchors.ContainsKey(id) || scope.Owned.Contains(obj.HashlinkPointer)) return;
        var anchor = ContextRefs?.GetValueOrDefault(obj.HashlinkPointer) ?? Describe(scope.Game,obj,id);
        if (anchor == null) { scope.Owned.Add(obj.HashlinkPointer); return; }
        if (id == 0 || scope.Anchors.Count >= 2048) throw new InvalidDataException("Invalid hero world reference");
        scope.Anchors.Add(id,anchor);
        s.refs.set(id,value);
    }

    private static bool Same(HaxeObject a, HaxeObject? b) => a.HashlinkPointer == b?.HashlinkPointer;

    private static InvalidDataException Refusal(string reason,HaxeObject obj,int uid)
    {
        if (TraceRefusals) PairRefTrace.Report(reason,trace,obj,uid,NativeProjection.Source,SharedGuard);
        return new(reason);
    }
    private static string LevelId(Level level) => level.map?.id?.ToString() ?? throw new InvalidDataException("Missing level identity");

    private static string Branch(Level level)
    {
        CoopBranchVisibilityPatch.TokenFor(level,out var key);
        return key ?? throw new InvalidDataException("Missing pair room identity");
    }

    private static WorldRef InLevel(int id, string kind, Level level) =>
        new(id,kind,LevelId(level),MapSeed:level.map.seed,Branch:Branch(level),LevelUid:level.__uid);

    // These are fixed map fixtures. Their room, class and tile survive independent
    // native construction on the peer or a data-only restore. Moving actors require
    // the serialized entity identity in the shared world image.
    private static bool FixedTile(dc.Entity e) => e is dc.en.inter.TreasureChest or dc.en.inter.Exit or
        dc.en.inter.ZDoor or dc.en.inter.EntranceTeleporter;

    private static WorldRef? Describe(Game g,HaxeObject obj,int id)
    {
        if (Same(obj,g.hero)) return new(id,"self");
        if (Same(obj,g)) return new(id,"game");
        if (Same(obj,g.user)) return new(id,"user");
        if (Same(obj,g.data)) return new(id,"data");
        if (obj is Level level) return InLevel(id,"level",level);
        // Entity._team leads to the members and opposing teams of the whole floor.
        // Level owns these instances even when the Hero is the first writer to visit them.
        if (obj is Team team)
        {
            WorldRef? TeamOn(Level? owner)
            {
                if (owner == null) return null;
                string? slot = Same(team,owner.teamHero) ? "hero" : Same(team,owner.teamMob) ? "mob" :
                    Same(team,owner.teamProp) ? "prop" : null;
                return slot == null ? null : InLevel(id,"team",owner) with { Type=slot };
            }
            if (TeamOn(g.hero._level) is { } current) return current;
            for (int i=0; i<(g.subLevels?.length ?? 0); i++)
                if (TeamOn(g.subLevels!.getDyn(i) as Level) is { } retained) return retained;
            throw new InvalidDataException("Unbound pair team");
        }
        if (obj is Hero or DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing)
            throw new InvalidDataException("Foreign hero world");
        if (obj is dc.Entity actor && actor._level is { } owner)
        {
            // Inline private actors (e.g. attached effects) travel with the hero. An actor
            // also present in the level must be linked to that world's existing instance.
            bool Listed(dc.hl.types.ArrayObj? entries)
            {
                for (int i=0; entries != null && i<entries.length; i++)
                    if (entries.getDyn(i) is dc.Entity item && Same(item,actor)) return true;
                return false;
            }
            if (Listed(owner.entities) || Listed(owner.savedEntities))
                {
                    var link = InLevel(id,"actor",owner) with {
                        Type=actor.GetType().FullName, EntityId=actor.lastUniqId, ActorUid=actor.__uid };
                    if (FixedTile(actor)) link = link with { CellX=actor.cx,CellY=actor.cy };
                    if (!Same(actor,Resolve(g,link))) throw new InvalidDataException("Ambiguous shared actor");
                    return link;
                }
        }
        if (obj is Game or dc.User or GameData or Hero) throw new InvalidDataException("Foreign hero world");
        return null;
    }

    private static HaxeObject? Resolve(Game g, WorldRef link, bool allowMissingFocus = false)
    {
        bool optionalActor = allowMissingFocus && link.Kind == "actor";
        switch (link.Kind)
        {
            case "component":
                return LoadedRefs?.GetValueOrDefault(link.Uid) is { } component && component.GetType().FullName==link.Type
                    ? component : throw new InvalidDataException("Missing shared component "+link.Uid);
            case "self": return g.hero;
            case "game": return g;
            case "user": return g.user;
            case "data": return g.data;
        }
        Level? level = null, exact = null;
        bool several = false;
        void Consider(Level? l)
        {
            if (l?.map?.id?.ToString() != link.Level || l == null ||
                link.MapSeed.HasValue && (l.map.seed != link.MapSeed || Branch(l) != link.Branch)) return;
            if (link.LevelUid is not (null or 0) && l.__uid == link.LevelUid)
            {
                if (exact != null && !Same(l,exact)) throw new InvalidDataException("Duplicate pair level UID");
                exact = l;
            }
            if (level != null && !Same(l,level)) several = true;
            level = l;
        }
        Consider(g.curLevel);
        for (int i=0; i<(g.subLevels?.length ?? 0); i++) Consider(g.subLevels!.getDyn(i) as Level);
        if (several) level = exact ?? throw new InvalidDataException("Ambiguous pair level");
        if (level == null)
            return optionalActor ? null : throw new InvalidDataException("Missing hero level " + link.Level);
        if (link.Kind == "level") return level;
        if (link.Kind == "team")
            return (link.Type switch { "hero" => level.teamHero, "mob" => level.teamMob, "prop" => level.teamProp, _ => null })
                ?? throw new InvalidDataException("Missing pair team");
        dc.Entity? found = null;
        void Search(dc.hl.types.ArrayObj? entries)
        {
            for (int i=0; i<(entries?.length ?? 0); i++)
                if (entries!.getDyn(i) is dc.Entity e && e is not (Hero or DeadCellsMultiplayerMod.Ghost.GhostBase.GhostKing) &&
                    Same(level,e._level) && e.GetType().FullName == link.Type &&
                    (link.CellX.HasValue ? FixedTile(e) && e.cx == link.CellX && e.cy == link.CellY :
                        e.lastUniqId == link.EntityId && (link.ActorUid == null || e.__uid == link.ActorUid)))
                {
                    if (found != null && !Same(found,e)) throw new InvalidDataException("Ambiguous pair actor");
                    found = e;
                }
        }
        Search(level.entities);
        // Save.readSave returns before Level.initReload populates the live entity list.
        Search(level.savedEntities);
        if (found == null && optionalActor)
            return null;
        return found ?? throw new InvalidDataException("Missing hero world actor");
    }

    // The native hero recomputes proximity focus. Personal bodies must also work in
    // the other seat's world, where even saveable actors can have different IDs.
    internal static dc.Entity? FocusForSave(dc.Entity? focus, bool personalCapture = false) =>
        !personalCapture && focus != null && focus.shouldSave() ? focus : null;

    internal static SavedHeroBody Pack(Game game, HashSet<IntPtr> owned)
    {
        var writer = new Serializer();
        writer.beginSave();
        var scope = new CaptureScope(game,writer,owned);
        if (capture != null) throw new InvalidOperationException("Nested personal capture");
        var hero = game.hero;
        var focus = hero.focused;
        var parent = hero.parent;
        var lastHit = hero.lastHitHero;
        var followers=hero.sideKicks;
        var linked=hero.entitiesLinked;
        capture = scope;
        try
        {
            hero.sideKicks=WithoutReplicas(followers)!;
            hero.entitiesLinked=WithoutReplicas(linked)!;
            hero.focused=FocusForSave(focus, personalCapture:true)!;
            if (Replica(parent) || parent is Hero && !Same(parent,hero)) hero.parent=null!;
            if (lastHit != null && !Same(lastHit,hero)) hero.lastHitHero=null!;
            hero.serialize(writer);
        }
        finally { capture = null; hero.focused=focus; hero.parent=parent; hero.lastHitHero=lastHit;
            hero.sideKicks=followers; hero.entitiesLinked=linked; }
        if (!owned.Contains(game.hero.inventory.HashlinkPointer))
            throw new InvalidDataException("Pinned Hero serializer did not visit its inventory");
        return new(NativeHero.CopyBytes(writer.endSave(Ref<int>.Null),PairStore.HeroLimit),scope.Anchors.Values.ToArray());
    }

    internal static void Unpack(Game game, SavedHeroBody body)
    {
        var reader = new Serializer();
        var bytes = NativeHero.NativeBytes(body.Hxbit);
        reader.beginLoad(bytes,Ref<int>.Null);
        try
        {
            var external = new HashSet<int>();
            dc.Entity? missingFocus = null;
            foreach (var link in body.Anchors)
            {
                if (!external.Add(link.Uid)) throw new InvalidDataException("Duplicate hero world reference");
                var target = Resolve(game,link,allowMissingFocus:true);
                if (target == null)
                {
                    // B11 wrote Hero.focused as an ordinary actor anchor. Only a
                    // single reference, decoded into that exact slot, is optional.
                    if (missingFocus != null || !SoleReference(body.Hxbit,link.Uid))
                        throw new InvalidDataException("Missing hero world actor");
                    // The external UID has no type in the body. Supply an inert Entity
                    // marker and accept it only if the reader put it in Hero.focused.
                    var empty = dc.Type.Class.createEmptyInstance.Invoke(dc.en.inter.ItemDrop.Class);
                    target = missingFocus = empty as dc.en.inter.ItemDrop ?? HaxeProxyUtils.AsHaxe<dc.en.inter.ItemDrop>((HashlinkObj)empty);
                }
                reader.refs.set(link.Uid,target.ToVirtual<Serializable>());
            }
            game.hero.unserialize(reader);
            if (reader.inPos != bytes.length) throw new InvalidDataException("Trailing native hero state");
            if (missingFocus != null)
            {
                if (!Same(missingFocus,game.hero.focused)) throw new InvalidDataException("Missing hero world actor");
                game.hero.focused=null!;
            }
            // Only detached objects get new process-local identities. Preserve every alias,
            // including the skills' references into inventory, and the shared world IDs.
            var remap = new Serializer {remapObjs = new dc.haxe.ds.ObjectMap()};
            foreach (var (id,value) in References(reader))
            {
                if (external.Contains(id)) continue;
                remap.remap(value);
                if (value.AsObject<HaxeObject>() is InventItem item) item.permanentId = game.data.getNextItemPermanentId();
            }
        }
        finally { reader.endLoad(); }
    }

    // On v35 addObjRef encodes a large UID as 0x80 followed by a little-endian
    // int. A coincidental second byte match conservatively refuses migration.
    private static bool SoleReference(ReadOnlySpan<byte> body,int uid)
    {
        if (uid < 128) return false;
        Span<byte> word=stackalloc byte[5];
        word[0]=0x80;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(word[1..],uid);
        int first=body.IndexOf(word);
        return first>=0 && body[(first+1)..].IndexOf(word)<0;
    }

    private static IEnumerable<KeyValuePair<int,Serializable>> References(Serializer reader)
    {
        var keys = reader.refs.keys();
        while (keys.hasNext.Invoke())
        {
            int id = keys.next.Invoke();
            var obj = reader.refs.get(id);
            yield return new(id,obj as Serializable ?? ((HaxeObject)obj).ToVirtual<Serializable>());
        }
    }
}

// Called only by the two fail-closed guards, while the actual writer stack and its
// temporary projections are still live. Read only fields from the hxbit schema.
internal static class PairRefTrace
{
    private static IEnumerable<(string Edge,object? Value)> Fields(HaxeObject row)
    {
        var names=row.ToVirtual<Serializable>().getSerializeSchema.Invoke().fieldsNames;
        for (int i=0;i<names.length;i++)
        {
            string? name=((object?)names.getDyn(i))?.ToString();
            if (name!=null && row.GetType().GetProperty(name) is { } field && field.GetIndexParameters().Length==0)
                yield return ("."+name,field.GetValue(row));
        }
    }

    private static IEnumerable<(string Edge,object? Value)> Entries(object? value)
    {
        if (value is ArrayObj a)
            for (int i=0;i<a.length;i++) yield return ("["+i+"]",a.getDyn(i));
        else if (value is dc.haxe.ds.IntMap ints)
        {
            var k=ints.keys();
            while(k.hasNext.Invoke()) { var key=k.next.Invoke(); yield return ("["+key+"]",ints.get(key)); }
        }
        else if (value is dc.haxe.ds.StringMap strings)
        {
            var k=strings.keys();
            while(k.hasNext.Invoke()) { var key=k.next.Invoke(); yield return ("["+System.Text.Json.JsonSerializer.Serialize(key.ToString())+"]",strings.get(key)); }
        }
        else if (value is dc.haxe.ds.ObjectMap map)
        {
            var k=map.keys();
            int i=0;
            while(k.hasNext.Invoke()) { var key=k.next.Invoke(); yield return ("[key "+i+"]",key); yield return ("[value "+i+"]",map.get(key)); i++; }
        }
        else
        {
            var raw=value is HaxeProxyBase proxy ? proxy.HashlinkObj : value as HashlinkObj;
            if (raw is HashlinkVirtual view && view.Type is HashlinkVirtualType layout)
                foreach (var field in layout.Fields) yield return ("."+field.Name,((IHashlinkFieldObject)view).GetFieldValue(field.Name));
            else if (raw is HashlinkEnum choice)
                for(int i=0;i<choice.CurrentConstruct.ParamsCount;i++) yield return ("."+choice.CurrentConstruct.Name+"["+i+"]",choice[i]);
            else if (raw is HashlinkArray native)
                for(int i=0;i<native.Count;i++) yield return ("["+i+"]",native[i]);
        }
    }

    private static string? Through(object? value,HaxeObject target,string path,HashSet<IntPtr> seen,int depth)
    {
        if(value==null) return null;
        var raw=value as HashlinkObj;
        var ptr=value is HaxeProxyBase p ? p.HashlinkPointer : raw?.HashlinkPointer;
        if(ptr==target.HashlinkPointer || raw is HashlinkVirtual v && v.GetValue()?.HashlinkPointer==target.HashlinkPointer) return path;
        if(depth>=32 || ptr==null || !seen.Add(ptr.Value)) return null;
        foreach(var entry in Entries(value))
            if(Through(entry.Value,target,path+entry.Edge,seen,depth+1) is { } found) return found;
        return null;
    }

    private static string Edge(HaxeObject from,HaxeObject to)
    {
        foreach(var field in Fields(from))
            if(Through(field.Value,to,field.Edge,new(),0) is { } found) return found;
        return ".<unresolved>";
    }

    private static string Role(HaxeObject obj,Game? game,HashSet<IntPtr>? owned)
    {
        if(obj.HashlinkPointer==game?.hero?.HashlinkPointer) return "local-hero";
        if(NativeHeroBody.Replica(obj)) return "partner-replica";
        if(owned?.Contains(obj.HashlinkPointer)==true) return "local-component";
        if(NativeHeroBody.ReplicaPrivate?.Contains(obj.HashlinkPointer)==true) return "partner-component";
        return obj switch { Mob=>"mob", Level=>"floor", Team=>"team", dc.Entity=>"actor", _=>"world" };
    }

    internal static void Report(string reason,List<(HaxeObject Object,int Id)>? stack,HaxeObject target,int id,Game? game,HashSet<IntPtr>? owned)
    {
        if(!NativeHeroBody.TraceRefusals) return;
        try
        {
            var frames=stack?.ToList() ?? new();
            if(frames.Count==0 || frames[^1].Object.HashlinkPointer!=target.HashlinkPointer) frames.Add((target,id));
            var path=new System.Text.StringBuilder(frames[0].Object switch { Game=>"world.mainGame",dc.User=>"world.user",GameData=>"world.mainGameData",_=>"world" });
            for(int i=0;i<frames.Count;i++)
            {
                var (obj,uid)=frames[i];
                if(i!=0) path.Append(Edge(frames[i-1].Object,obj));
                path.Append($"({obj.GetType().FullName} uid={uid} ptr=0x{obj.HashlinkPointer:X} role={Role(obj,game,owned)})");
            }
            (DeadCellsMultiplayerMod.LobbySession._log ?? Serilog.Log.Logger).Warning("[PAIR][RefTrace] reason={Reason:l} path={Path:l}",reason,path.ToString());
        }
        catch(Exception ex) { (DeadCellsMultiplayerMod.LobbySession._log ?? Serilog.Log.Logger).Warning("[PAIR][RefTrace] reason={Reason:l} uid={Uid} type={Type:l} traceError={Error:l}",reason,id,target.GetType().FullName,ex.Message); }
    }
}
