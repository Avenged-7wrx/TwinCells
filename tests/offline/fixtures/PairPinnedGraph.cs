using System;
using System.IO;
using System.Text;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HashlinkNET.Bytecode;
using dc.hl.types;
using dc.pr;
using dc.en;
using dc.tool;
using HaxeProxy.Runtime;
using TwinCells.Pairs;
using Serializer=dc.hxbit.Serializer;

// A detached heap for the offline proxy fixture. The pinned serialize methods, including
// their actual base-serializer calls and getter calls, select the fields. The graph framing
// and reference IDs belong to this heap. Numeric field payloads use the pinned VM instructions.
public static class PairPinnedGraph
{
    static HlCode code;
    static Dictionary<string,HlTypeWithObj> types;
    static Dictionary<int,string> methods=new();
    static Dictionary<string,(string owner,string name,int op)[]> cache=new();
    public static void Load(HlCode c)
    {
        code=c; types=c.Types.OfType<HlTypeWithObj>().ToDictionary(t=>t.Name);
        foreach(var t in types.Values)
            foreach(var p in t.Obj.Protos) methods[p.FIndex]=t.Name+"."+p.Name;
    }
    internal static HlCode Pin => code;
    internal static bool IsGetter(int id,string method) => methods.TryGetValue(id,out var name) && name==method;
    internal static IEnumerable<HlObjField> Fields(HlTypeWithObj t) =>
        (t.Obj.Super?.Value is HlTypeWithObj parent ? Fields(parent) : Enumerable.Empty<HlObjField>()).Concat(t.Obj.Fields);
    internal static HlFunction Method(string owner) => code.GetFunctionById(types[owner].Obj.Protos.Single(p=>p.Name=="serialize").FIndex);
    static (string owner,string name,int op)[] Layout(string name)
    {
        if(cache.TryGetValue(name,out var known))return known;
        // e.g. en.mob.Zombie inherits its hxbit writer. The VM dispatches to the
        // nearest defining superclass; field offsets belong to that writer.
        var type=types[name];
        if (!type.Obj.Protos.Any(p=>p.Name=="serialize") && type.Obj.Super?.Value is HlTypeWithObj parent)
            return cache[name]=Layout(parent.Name);
        var list=new List<(string,string,int)>(); var fields=Fields(type).ToArray();
        var ops=Method(name).Opcodes;
        for(int i=0;i<ops.Length;i++)
        {
            var o=ops[i];var p=o.Parameters;
            if(o.Kind==HlOpcodeKind.GetThis) list.Add((name,fields[p[1]].Name,i));
            if((o.Kind==HlOpcodeKind.Call1 || o.Kind==HlOpcodeKind.Call2) && methods.TryGetValue(p[1],out var call))
            {
                if(call.EndsWith(".serialize",StringComparison.Ordinal) && p[2]==0)
                    list.AddRange(Layout(call.Substring(0,call.LastIndexOf('.'))));
                else if(call=="tool.InventItem.get_pairedItem") list.Add((name,"pairedItem",-1));
            }
        }
        return cache[name]=list.DistinctBy(x=>(x.Item1,x.Item2)).ToArray();
    }
    public static string[] Names(string owner)=>Layout(owner).Select(f=>f.name).ToArray();
    public static IEnumerable<(Type Owner,string Slot)> SerializedObjectSlots(string fieldType)
    {
        foreach(var type in types.Values.Where(t=>!t.Name.Contains('$') && t.Obj.Protos.Any(p=>p.Name=="serialize")))
        {
            var declared=type.Obj.Fields.Where(f=>f.Type.Value is HlTypeWithObj value && value.Name==fieldType).ToArray();
            if(declared.Length==0) continue;
            var owner=typeof(Hero).Assembly.GetType("dc."+type.Name,true);
            foreach(var field in declared.Where(f=>Names(type.Name).Contains(f.Name))) yield return (owner,field.Name);
        }
    }
    // Every class whose pinned writer passes an InventItem to the serializer, also inside an enum value, a list or a record.
    public static string[] ItemWriters()
    {
        bool Item(HlFunction f,int register)=>f.LocalVariables[register].Value is HlTypeWithObj t && t.Name=="tool.InventItem";
        bool Writes(HlFunction f,HashSet<int> seen)=>seen.Add(f.FunctionIndex) && f.Opcodes.Any(o=>
            o.Kind==HlOpcodeKind.ToVirtual && Item(f,o.Parameters[1]) ||
            o.Kind==HlOpcodeKind.Call2 && code.GetFunctionById(o.Parameters[1]) is { } inner && inner.LocalVariables.Length>1 &&
                inner.LocalVariables[1].Value.ToString()=="Enum" && Writes(inner,seen));
        return types.Values.Where(t=>!t.Name.Contains('$') && t.Obj.Protos.Any(p=>p.Name=="serialize") && Writes(Method(t.Name),new()))
            .Select(t=>t.Name).Order(StringComparer.Ordinal).ToArray();
    }
    public static string NativeScalar(string owner,string name,object value)
    {
        var field=Layout(owner).Single(f=>f.name==name);
        return Convert.ToHexString(Scalar(field.owner,field.op,value));
    }
    static string NativeName(object obj)=>obj.GetType().FullName.Substring(3);
    static byte[] Scalar(string owner,int start,object value) => PairPinnedWriter.Scalar(Method(owner),start,value);

    static bool ExactScalar(string n)=>n=="money" || n=="heroInfection" || n=="goldCombo" || n=="cells" || n=="investedCells";
    public static byte[] Encode(object[] roots, Serializer codec=null, bool privateBody=false)
    {
        using var buffer=new MemoryStream();using var w=new BinaryWriter(buffer,Encoding.UTF8,true);
        var seen=new Dictionary<object,int>(ReferenceEqualityComparer.Instance);
        void Value(object v,bool root=false)
        {
            if(v==null){w.Write((byte)0);return;}
            if(v is int iv){w.Write((byte)1);w.Write(iv);return;}
            if(v is double dv){w.Write((byte)2);w.Write(dv);return;}
            if(v is bool bv){w.Write((byte)3);w.Write(bv);return;}
            if(v is dc.String txt){w.Write((byte)4);w.Write(txt.ToString());return;}
            if(v is ArrayObj arr){w.Write((byte)5);w.Write(arr.length);for(int i=0;i<arr.length;i++)Value(arr.getDyn(i));return;}
            // hxbit writes an enum value and an anonymous record wherever they stand. Only the objects in them have an identity.
            if(v is HaxeEnum or HaxeVirtual or dc.haxe.ds.StringMap)
            {
                var slots=PairNativeFixture.Slots(v);
                w.Write((byte)11);w.Write(v.GetType().FullName);w.Write(slots.Length);
                foreach(var slot in slots){w.Write(slot.Key);Value(slot.Value);}
                return;
            }
            if(!(v is HaxeObject obj))throw new Exception("Unsupported heap type "+v.GetType());
#if !BASELINE
            // Hero.serialize starts a personal body itself. Every other object of both images goes through addKnownRef.
            if(NativeProjection.Writing || privateBody && !root)
            {
                var serial=obj.ToVirtual<Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_>();
                NativeHeroBody.Known((_,arg)=>{if(arg==null)w.Write((byte)0);else ObjectBody(arg.AsObject<HaxeObject>(),root);},codec,serial);
                return;
            }
#endif
            ObjectBody(obj,root);
        }
        void ObjectBody(HaxeObject obj,bool root)
        {
            object v=obj;
            if(root && privateBody)seen.Add(v,1);
            if(!root)
            {
                if(PairNativeFixture.Edge(codec,obj,out var anchor))
                {
                    if (anchor>=128) { w.Write((byte)10);w.Write((byte)128); }
                    else w.Write((byte)8);
                    w.Write(anchor);return;
                }
                if(seen.TryGetValue(obj,out var id)){w.Write((byte)6);w.Write(id);return;}
            }
            if(!seen.ContainsKey(obj)) seen.Add(obj,seen.Count+1);
            // Keep the detached graph's table separate from the native reference word.
            bool nativeActor=obj is dc.Entity && PairNativeFixture.Get<int>(obj,"__uid")!=0;
            w.Write((byte)(nativeActor ? 9 : 7));w.Write(seen[obj]);var name=NativeName(obj);w.Write(name);
            // Only externally referenced components require a cross-chunk identity.
            // All other aliases use this heap's stable, traversal-local IDs.
            int contextId=obj is Game && !privateBody ? -1 : 0;
#if !BASELINE
            if(!privateBody && NativeHeroBody.ContextRefs?.TryGetValue(obj.HashlinkPointer,out var link)==true)
                contextId=link.Uid;
#endif
            w.Write(contextId);
            if(nativeActor)
            {
                var word=PairPinnedWriter.ActorReference((dc.Entity)obj);
                w.Write((byte)word.Length);w.Write(word);
            }
            void FieldsOf()
            {
                foreach(var field in Layout(name))
                {
                    var value=PairNativeFixture.Get<object>(obj,field.name);
                    if(value==null)
                        value=Fields(types[field.owner]).First(f=>f.Name==field.name).Type.Value.ToString() switch {
                            "I32"=>(object)0,"F64"=>0d,"Bool"=>false,_=>null };
                    if(ExactScalar(field.name))
                    {
                        var raw=Scalar(field.owner,field.op,value??(field.name=="heroInfection"?(object)0d:0));
                        w.Write(raw.Length);w.Write(raw);
                    }
                    else Value(value);
                }
            }
#if BASELINE
            FieldsOf();
#else
            if(obj is Hero hero)NativeProjection.WriteHero((_,s)=>FieldsOf(),hero,codec);
            else if(obj is GameData d)NativeProjection.WriteData((_,s)=>FieldsOf(),d,codec);
            else if(obj is dc.User u)NativeProjection.WriteUser((_,s)=>FieldsOf(),u,codec);
            else if(obj is Level l)NativeHeroBody.WriteLevel((_,s)=>FieldsOf(),l,codec);
            else if(obj is Team team)NativeHeroBody.WriteTeam((_,s)=>FieldsOf(),team,codec);
            else if(obj is Mob mob)NativeHeroBody.WriteMob((_,s)=>FieldsOf(),mob,codec);
            else FieldsOf();
#endif
        }
        foreach(var obj in roots)Value(obj,true);
        return buffer.ToArray();
    }

    public static object[] Decode(byte[] bytes,int count,Serializer codec=null,Hero target=null,bool shared=false)
    {
        using var buffer=new MemoryStream(bytes);using var r=new BinaryReader(buffer);
        var seen=new Dictionary<int,object>();
#if !BASELINE
        var worldTable=shared && NativeHeroBody.ExpectedRefs is {Length:>0} ? new Serializer {refs=new dc.haxe.ds.IntMap()} : null;
#endif
        object Value(bool root=false)
        {
            var tag=r.ReadByte();
            switch(tag)
            {
                case 0:return null;
                case 1:return r.ReadInt32();
                case 2:return r.ReadDouble();
                case 3:return r.ReadBoolean();
                case 4:return PairNativeFixture.Text(r.ReadString());
                case 5:var arr=PairNativeFixture.VmList();int size=r.ReadInt32();for(int i=0;i<size;i++)arr.push(Value());return arr;
                case 6:return seen[r.ReadInt32()];
                case 8:return PairNativeFixture.Anchor(codec,r.ReadInt32());
                case 10:
                    if(r.ReadByte()!=128)throw new InvalidDataException("Invalid large hxbit reference");
                    return PairNativeFixture.Anchor(codec,r.ReadInt32());
                case 11:
                    var inline=RuntimeHelpers.GetUninitializedObject(typeof(Hero).Assembly.GetType(r.ReadString(),true));
                    for(int left=r.ReadInt32();left>0;left--){var slot=r.ReadString();PairNativeFixture.Set(inline,Value(),slot);}
                    return inline;
                case 7:case 9:break;
                default:throw new Exception("Invalid fixture graph tag");
            }
            int id=r.ReadInt32();var name=r.ReadString(); int sourceId=r.ReadInt32();
            var obj=root && target!=null?(object)target:RuntimeHelpers.GetUninitializedObject(typeof(Hero).Assembly.GetType("dc."+name,true));
            seen.Add(id,obj);
#if !BASELINE
            if(worldTable!=null && sourceId!=0) worldTable.refs.set(sourceId,((HaxeObject)obj).ToVirtual<Hashlink.Virtuals.virtual___uid_getCLID_getSerializeSchema_serialize_unserialize_unserializeInit_>());
#endif
            if(tag==9) PairPinnedWriter.RestoreActorReference((dc.Entity)obj,r.ReadBytes(r.ReadByte()));
            if(codec!=null && obj!=target) PairNativeFixture.Decoded(codec,(HaxeObject)obj);
            if(!(shared && obj is Hero))
                foreach(var f in Layout(name))
                {
                    object value;
                    if(ExactScalar(f.name))
                    {
                        var raw=r.ReadBytes(r.ReadInt32());
                        value=f.name=="heroInfection"?(object)(double)BitConverter.ToSingle(raw):
                            (raw.Length==1?(int)raw[0]:BitConverter.ToInt32(raw,1));
                    }
                    else value=Value();
                    PairNativeFixture.Set(obj,value,f.name);
                }
            return obj;
        }
        var result=Enumerable.Range(0,count).Select(_=>Value(true)).ToArray();
#if !BASELINE
        if(worldTable!=null) NativeHeroBody.ReadContext(_=>{},worldTable);
#endif
        if(buffer.Position!=buffer.Length)throw new Exception("Unconsumed projected heap bytes");
        return result;
    }
}

internal sealed partial class PairPinnedWriter
{
    internal static byte[] ActorReference(dc.Entity actor)
    {
        var vm=new PairPinnedWriter(16);
        vm.ids[actor]=PairNativeFixture.Get<int>(actor,"__uid");
        vm.Run(PairPinnedGraph.Pin.GetFunctionById(274),vm.writer,actor);
        return vm.output[..(int)vm.buffer["pos"]];
    }

    internal static void RestoreActorReference(dc.Entity actor,byte[] word)
    {
        var vm=new PairPinnedWriter();
        vm.writer["input"]=new Dictionary<string,object>{["b"]=word,["length"]=word.Length};
        vm.writer["inPos"]=0;
        var pin=PairPinnedGraph.Pin;
        var id=vm.Run(pin.GetFunctionById(275),vm.writer);
        // getRef stores this decoded word on the newly allocated object before registering it.
        var assign=pin.GetFunctionById(279).Opcodes[135];
        if((int)vm.writer["inPos"]!=word.Length || assign.Kind!=HlOpcodeKind.DynSet ||
            pin.Strings[assign.Parameters[1]]!="__uid") throw new InvalidDataException("Pinned hxbit actor identity changed");
        PairNativeFixture.Set(actor,id,"__uid");
    }
}
