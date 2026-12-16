using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using HashlinkNET.Bytecode;
using dc.en;
using dc.hl.types;
using dc.tool;
using TwinCells.Pairs;

// Execute complete pinned instance writers on the fixture heap. Non-null references are
// already in the hxbit table. Their UIDs still pass through the pinned addObjRef instructions.
// The returned arrays are the individual native bodies, without a test-specific byte header.
internal sealed partial class PairPinnedWriter
{
    internal sealed record Payload(string Name, byte[] Bytes);

    private readonly Dictionary<object,int> ids = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int,object> refs = new();
    private readonly Dictionary<string,object> writer;
    private readonly Dictionary<string,object> buffer;
    private readonly Dictionary<string,object> globals = new() { ["alignBuffer"] = new byte[8] };
    private readonly byte[] output;
    private int itemBodyLength;


    private PairPinnedWriter(int capacity=64*1024)
    {
        output=new byte[capacity];
        buffer = new() { ["b"] = output, ["pos"] = 0, ["size"] = output.Length };
        writer = new() { ["out"] = buffer, ["refs"] = refs, ["remapObjs"] = null };
    }

    private static byte[] Body(string type, object instance)
    {
        var vm = new PairPinnedWriter();
        vm.Run(PairPinnedGraph.Method(type), instance, vm.writer);
        return vm.output[..(int)vm.buffer["pos"]];
    }

    // Save.genSave writes User, Game, and a separate (User, GameData) backup. Capture
    // both data roots even if the backup is a different object from Game.data.
    internal static Payload[] Bodies(dc.User user,bool dataOnly=false,bool emptyHero=false)
    {
        var result = new List<Payload>();
        void Add(string name,string type,object obj) => result.Add(new(name,Body(type,obj)));
        void Data(string key,GameData value)
        {
            void Write(GameData d)
            {
                Add(key,"tool.GameData",d);
                Add(key + ".inventory","tool.Inventory",d.inventory);
                for (int i=0; i<d.inventory.items.length; i++)
                    Add(key + ".item" + i,"tool.InventItem",d.inventory.items.getDyn(i));
            }
#if BASELINE
            Write(value);
#else
            NativeProjection.WriteData((d,s) => Write(d),value,null);
#endif
        }
        void User(string key,dc.User u)
        {
            void Profile(dc.User profile)
            {
                Add(key,"User",profile);
                var progress=profile.itemMeta?.itemProgress;
                for(int i=0; i<(progress?.length ?? 0); i++)
                    Add(key+".progress"+i,"tool.ItemProgress",progress.getDyn(i));
            }
#if BASELINE
            Profile(u);
#else
            NativeProjection.WriteUser((profile,s) => Profile(profile),u,null);
#endif
        }
        User("user",user);
        if (!dataOnly && user.mainGame is { } game)
        {
            Add("game","pr.Game",game);
            Data("data",game.data);
            byte[] hero = Array.Empty<byte>();
#if BASELINE
            hero=Body("en.Hero",game.hero);
#else
            if (!emptyHero) NativeProjection.WriteHero((h,s) => hero=Body("en.Hero",h),game.hero,null);
#endif
            result.Add(new("hero",hero));
        }
        if (user.mainGameData is { } backup)
        {
            User("backup.user",backup.sUser ?? user);
            Data("backup.data",backup);
        }
        return result.ToArray();
    }

    internal static bool Equal(Payload[] a,Payload[] b) =>
        a.Length == b.Length && a.Zip(b).All(p => p.First.Name == p.Second.Name &&
            p.First.Bytes.AsSpan().SequenceEqual(p.Second.Bytes));

    private int Uid(object item)
    {
        if (!ids.TryGetValue(item,out int uid))
        {
            uid=ids.Count+1;
            ids.Add(item,uid);
            refs.Add(uid,item);
        }
        return uid;
    }

    private static object Zero(HlObjField field) => field.Type.Value.ToString() switch {
        "I32" => (object)0, "F64" => 0d, "F32" => 0f, "Bool" => false, _ => null };

    private object ReadField(HlFunction f, int register, int index, object obj)
    {
        if (f.LocalVariables[register].Value is not HlTypeWithObj type)
        {
            if (f.FunctionIndex==274 || f.FunctionIndex==276 || f.FunctionIndex==277)
            {
                if (index==5) return Uid(obj);
            }
            throw new InvalidDataException($"Unsupported virtual field at {f.FunctionIndex} r{register}.{index}");
        }
        var field=PairPinnedGraph.Fields(type).ElementAt(index);
        if (obj is Dictionary<string,object> slots)
        {
            if (slots.TryGetValue(field.Name,out var stored)) return stored;
            if (type.Name=="hxbit.EnumFlagsData") return Zero(field);
            throw new InvalidDataException("Unknown runtime field "+type.Name+"."+field.Name);
        }
        if (obj is ArrayObj arr) return field.Name switch {
            "array"=>arr, "length"=>arr.length, _=>throw new InvalidDataException("Unknown array field "+field.Name) };
        // User.flags is a non-null native EnumFlagsData. This fixture starts with zero bits.
        if (type.Name=="User" && field.Name=="flags") return new Dictionary<string,object>();
        return PairNativeFixture.Get<object>(obj,field.Name) ?? Zero(field);
    }

    private void WriteField(HlFunction f,int register,int index,object obj,object value)
    {
        var field=PairPinnedGraph.Fields((HlTypeWithObj)f.LocalVariables[register].Value).ElementAt(index);
        if (obj is Dictionary<string,object> slots) { slots[field.Name]=value; return; }
        // Lazy virtual-interface caches are a property of the detached heap.
        if (field.Name=="") return;
        throw new InvalidDataException("Unexpected native writer mutation "+field.Name);
    }

    private object Call(int id,object[] args)
    {
        switch (id)
        {
            case 338: refs[Convert.ToInt32(args[1])]=args[2];return null;
            case 6710: // Type.createEmptyInstance for the concrete InventItem class in the reference test.
                return System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject((Type)args[0]);
            case 339: return refs.GetValueOrDefault(Convert.ToInt32(args[1]));
            case 321: // haxe.io.Bytes.ofString, fixture strings use ASCII (identical to UTF-8).
                string text=args[0].ToString();
                if (text.Any(c => c>127)) throw new InvalidDataException("Fixture string encoding");
                var encoded=Encoding.ASCII.GetBytes(text);
                return new Dictionary<string,object> { ["b"]=encoded, ["length"]=encoded.Length };
            case 6707: // HL std.bytes_blit
                Buffer.BlockCopy((byte[])args[2],(int)args[3],(byte[])args[0],(int)args[1],(int)args[4]);
                return null;
        }
        var function=PairPinnedGraph.Pin.GetFunctionById(id);
        if (id==274 || id==275 || id==276 || id==277 || id==304 || id==313 || id==324 || id==957 ||
            args.Length==2 && function.LocalVariables[1].Value.ToString()=="Enum")
            return Run(function,args);
        if (args.Length==1 && args[0] is InventItem item &&
            PairPinnedGraph.IsGetter(id,"tool.InventItem.get_pairedItem")) return item.pairedItem;
        throw new InvalidDataException("Unimplemented pinned call "+id);
    }

    internal static byte[] Scalar(HlFunction f,int start,object value)
    {
        var vm=new PairPinnedWriter(32);
        var regs=new object[f.LocalVariables.Length];
        regs[1]=vm.writer;
        regs[f.Opcodes[start].Parameters[0]]=value;
        vm.Execute(f,regs,start+1,true);
        return vm.output[..(int)vm.buffer["pos"]];
    }

    private object Run(HlFunction f, params object[] args)
    {
        var r=new object[f.LocalVariables.Length];
        Array.Copy(args,r,args.Length);
        return Execute(f,r,0,false);
    }

    private object Execute(HlFunction f,object[] r,int start,bool oneField,int end=int.MaxValue)
    {
        int Int(int i) => Convert.ToInt32(r[i]);
        var ops=f.Opcodes;
        for (int pc=start; pc<ops.Length; pc++)
        {
            if (pc==end) return null;
            var op=ops[pc]; var p=op.Parameters;
            if (oneField && (op.Kind==HlOpcodeKind.GetThis ||
                op.Kind==HlOpcodeKind.GetGlobal && (int)buffer["pos"]>0 && pc+1<ops.Length &&
                ops[pc+1].Kind==HlOpcodeKind.GetGlobal)) return null;
            try
            {
                switch(op.Kind.ToString())
                {
                    case "Ret": return r[p[0]];
                    case "Label": break;
                    case "NullCheck": if(r[p[0]]==null) throw new InvalidDataException("null "+f.LocalVariables[p[0]].Value); break;
                    case "GetThis": r[p[0]]=ReadField(f,0,p[1],r[0]); break;
                    case "Field": r[p[0]]=ReadField(f,p[1],p[2],r[p[1]]); break;
                    case "SetField": WriteField(f,p[0],p[1],r[p[0]],r[p[2]]); break;
                    case "SetThis": WriteField(f,0,p[0],r[0],r[p[1]]); break;
                    case "GetGlobal" when p[1]==49: r[p[0]]=globals; break; // haxe.io.$Bytes.alignBuffer
                    case "GetGlobal" when p[1]==53: r[p[0]]=globals; break; // hxbit.$Serializer
                    case "Int": r[p[0]]=PairPinnedGraph.Pin.Ints[p[1]]; break;
                    case "Float": r[p[0]]=PairPinnedGraph.Pin.Floats[p[1]]; break;
                    case "Bool": r[p[0]]=p[1]!=0; break;
                    case "Null": r[p[0]]=null; break;
                    case "ToDyn": case "Mov": case "SafeCast": case "UnsafeCast": case "ToVirtual": r[p[0]]=r[p[1]]; break;
                    case "ToSFloat": r[p[0]]=Convert.ToSingle(r[p[1]]); break;
                    case "Add": r[p[0]]=Int(p[1])+Int(p[2]); break;
                    case "And": r[p[0]]=Int(p[1])&Int(p[2]); break;
                    case "Or": r[p[0]]=Int(p[1])|Int(p[2]); break;
                    case "Shl": r[p[0]]=Int(p[1])<<Int(p[2]); break;
                    case "Incr": r[p[0]]=Int(p[0])+1; break;
                    case "JAlways": pc+=p[0]; break;
                    case "JNull": if(r[p[0]]==null) pc+=p[1]; break;
                    case "JNotNull": if(r[p[0]]!=null) pc+=p[1]; break;
                    case "JFalse": if(!Convert.ToBoolean(r[p[0]])) pc+=p[1]; break;
                    case "JSLt": if(Int(p[0])<Int(p[1])) pc+=p[2]; break;
                    case "JULt": if((uint)Int(p[0])<(uint)Int(p[1])) pc+=p[2]; break;
                    case "JUGte": if((uint)Int(p[0])>=(uint)Int(p[1])) pc+=p[2]; break;
                    case "JSGte": if(Int(p[0])>=Int(p[1])) pc+=p[2]; break;
                    case "JNotEq": if(!Equals(r[p[0]],r[p[1]])) pc+=p[2]; break;
                    case "JEq": if(Equals(r[p[0]],r[p[1]])) pc+=p[2]; break;
                    case "GetArray": r[p[0]]=((ArrayObj)r[p[1]]).getDyn(Int(p[2])); break;
                    case "SetArray": ((object[])r[p[0]])[Int(p[1])]=r[p[2]];break;
                    case "CallMethod" when f.FunctionIndex==277 && p[1]==4:
                        r[p[0]]=0;break; // One concrete leaf class in the detached class table.
                    case "CallMethod" when f.FunctionIndex==277 && p[1]==2:
                        var body=Body("tool.InventItem",r[p[3]]);
                        body.CopyTo(output,(int)buffer["pos"]);
                        buffer["pos"]=(int)buffer["pos"]+body.Length;
                        break;
                    case "DynSet" when f.FunctionIndex==279:
                        PairNativeFixture.Set(r[p[0]],r[p[2]],PairPinnedGraph.Pin.Strings[p[1]]);break;
                    case "DynGet" when f.FunctionIndex==279:
                        var target=r[p[1]];
                        string method=PairPinnedGraph.Pin.Strings[p[2]];
                        if (method=="unserializeInit") r[p[0]]=(Action)(()=>{});
                        else if(method=="unserialize") r[p[0]]=(Action)(()=>{
                            int pos=(int)writer["inPos"];
                            var input=(byte[])((Dictionary<string,object>)writer["input"])["b"];
                            PairNativeFixture.Set(target,input[pos..(pos+itemBodyLength)],"decodedBody");
                            writer["inPos"]=pos+itemBodyLength;
                        });
                        else throw new InvalidDataException("Unknown hxbit class callback "+method);
                        break;
                    case "CallClosure" when f.FunctionIndex==279: ((Action)r[p[1]])();break;
                    case "SetI8": ((byte[])r[p[0]])[Int(p[1])]=unchecked((byte)Int(p[2])); break;
                    case "GetI8": r[p[0]]=(int)((byte[])r[p[1]])[Int(p[2])]; break;
                    case "GetMem": r[p[0]]=BitConverter.ToInt32((byte[])r[p[1]],Int(p[2])); break;
                    case "SetMem":
                        var data=r[p[2]] is float fl ? BitConverter.GetBytes(fl) : BitConverter.GetBytes(Int(p[2]));
                        data.CopyTo((byte[])r[p[0]],Int(p[1])); break;
                    case "Call1": case "Call2": case "Call3": case "Call4": case "CallN":
                        var inputs=p[(op.Kind==HlOpcodeKind.CallN?3:2)..].ToArray();
                        r[p[0]]=Call(p[1],Array.ConvertAll(inputs,i=>r[i])); break;
                    default: throw new InvalidDataException("Unimplemented pinned instruction "+op.Kind);
                }
            }
            catch(Exception e) { throw new InvalidDataException($"Pinned writer function {f.FunctionIndex} instruction {pc} {op.Kind}: {e.Message}",e); }
        }
        throw new InvalidDataException("Pinned method ended without Ret");
    }
}
