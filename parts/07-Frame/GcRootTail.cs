using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using ModCore.Events;
using ModCore.Events.Interfaces;
// Closes a use-after-free in the mod framework's HashLink GC root table (M2 B11 GC; DCCM 35.13.5, HashlinkSharp.dll 207FC8DD).
//
// DCCM keeps one slot per HashLink object that a .NET proxy wraps (HashlinkObjManager.handlePages). Inside every HashLink major
// collection NativeEventReceiver.SearchRoots compacts that table: a dead slot is Free()d (the object's hidden wrapper word is
// zeroed) and the last live slot is swapped into its place. When the scan reaches a dead slot i and every slot after it is dead
// too, the loop frees and pops those and then stops at `if (rootsCount == i) break;` without freeing or popping slot i. That
// slot stays counted (currentIndex), valid and holding its old hlPtr, but it is not reported (nroots = i), so HashLink may sweep
// its object in this very collection. A later collection that finds a live slot after it swaps it out and calls Free() on the
// old hlPtr: hl_gc_get_memsize on freed memory and an 8-byte zero write at p + memsize - 8, into a free block, into another
// object or past the end of the page (DCCM issue #49, fixed upstream in 772140af, not in 35.13.5).
//
// Where the repair runs (M2 B11 GC2). libhl's gc_major, gc_mark and gc_allocator_after_mark are detoured to
// DCCM's [UnmanagedCallersOnly] Native.Hook_gc_major / Hook_gc_mark / Hook_gc_allocator_after_mark. The last one broadcasts
// IOnNativeEvent HL_EV_GC_SEARCH_ROOT (SearchRoots runs in DCCM's receiver, Priority -9999), then calls GcScanManagedRef and
// the original (HashLink's sweep). An [UnmanagedCallersOnly] method is compiled once, fully optimised, at its first call, and
// that compilation inlines GcScanManagedRef: a Harmony prefix on GcScanManagedRef installed after the first HashLink
// collection (CoopFrameFix starts after it) never runs (B11 probes: 0 calls; gc2 E1 and the JIT listing). This part therefore
// does not patch: it adds its own DCCM event receiver with Priority -9998, which the EventSystem calls in the same broadcast
// right after SearchRoots (receivers run in ascending priority; each broadcast dispatches through an interface call, so no
// compiled caller can drop it), before GcScanManagedRef and before HashLink sweeps.
//
// The repair is the one DCCM's own fix makes: when the table holds exactly one slot more than SearchRoots reported, that slot is
// the dead slot i of the early break; it is popped and freed now, while its object is still allocated, exactly as SearchRoots
// pops and frees the dead slots after it (the same cursor step, DCCM's own CalcPageStartIndex and ObjHandle.Free, in place).
// Anything else is left as it is and counted: no leftover, a count that is not nroots + 1, an event SearchRoots did not fill,
// a leftover that is alive or not valid, and a leftover that may hold an object a collection this receiver did not see (or left
// alone) has already swept (Unverified: the slot was counted and unreported when the previous collection ended).
// Inside the GC callback (world stopped, DCCM's gcLock write lock held by its receiver): no lock, no exception out, and no
// managed allocation per event or per repair (statics are read by DynamicMethods, slots are reached by reference, the cursor
// ints are written with FieldInfo.SetValue from boxes this part owns and refills; Install compiles the receiver and the repair
// first); the first repair of a process may allocate once (the runtime's reflection field accessors, the first call of
// ObjHandle.Free through its delegate). Install itself (not a GC callback) takes gcLock's read lock once, as DCCM's own handle
// allocation does, to read the table's state. The receiver is outside the HookHub journal (as OptHost's is): a rollback of
// part 7 leaves it registered and working.
//   COOP_FRAME_GCROOT_DISABLE=1   keep the framework's table handling: no receiver is registered
public static class GcRootTail
{
    const BindingFlags Declared=BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly;
    // DCCM's NativeEventReceiver (SearchRoots) has Priority -9999; the EventSystem calls receivers in ascending priority.
    internal const int ReceiverPriority=-9998;
    // Repair results
    internal const int Nothing=0,FreedSlot=1,CountMismatch=-1,AliveSlot=-2,PageUnderflow=-3,InvalidSlot=-4,Unverified=-5,NotScanned=-6;
    static readonly object Gate=new();
    static Receiver? Active;
    static long CollectionCount,FreedCount,LeftAloneCount,FaultCount;
    static int LastLeftAloneCode;
    static volatile bool Published;
    static Timer Summary;
    static long ReportedCollections,ReportedFreed,ReportedLeftAlone,ReportedFaults;
    public static bool Ready=>Published;
    public static bool Disabled{get;private set;}
    public static string InitializationError{get;private set;}
    // Collections: HL_EV_GC_SEARCH_ROOT events the receiver saw (calls seen); Freed: dead tail slots popped and freed (repairs)
    public static long Collections=>Interlocked.Read(ref CollectionCount);
    public static long Freed=>Interlocked.Read(ref FreedCount);
    public static long LeftAlone=>Interlocked.Read(ref LeftAloneCount);
    public static long Faults=>Interlocked.Read(ref FaultCount);
    public static int LastLeftAlone=>Volatile.Read(ref LastLeftAloneCode);

    public static void Install()
    {
        lock(Gate)
        {
            if(Published)return;
            if(InitializationError!=null)throw new InvalidOperationException("Earlier GC root tail initialization failed: "+InitializationError);
            Disabled=Environment.GetEnvironmentVariable("COOP_FRAME_GCROOT_DISABLE")=="1";
            if(Disabled){Published=true;return;}                       // switched off: nothing is checked, no receiver
            Receiver? receiver=null;bool added=false;
            try
            {
                var sharp=AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name=="HashlinkSharp")??throw new InvalidOperationException("HashlinkSharp is not loaded");
                if(string.IsNullOrEmpty(sharp.Location)||!TwinCells.Startup.EnvironmentPins.FileMatches("HashlinkSharp.dll"))
                    throw new InvalidOperationException("CoopFrameFix GC root tail repair requires the exact HashlinkSharp of DCCM 35.13.5");
                var table=Bind(sharp.GetType("Hashlink.Marshaling.ObjHandle.HashlinkObjManager",true));
                table.Warm();                                           // compiles the readers outside the GC callback (reads only)
                receiver=new Receiver(table);
                RuntimeHelpers.PrepareMethod(typeof(Receiver).GetMethod(nameof(Receiver.OnNativeEvent))!.MethodHandle);
                EventSystem.AddReceiver(receiver);added=true;
                table.Settle();                                         // after AddReceiver: no collection can be missed in between
                Active=receiver;
                Published=true;
                Summary=new Timer(_=>Report(),null,300000,300000);
            }
            catch(Exception error)
            {
                Published=false;InitializationError=error.Message;Active=null;
                if(added)try{EventSystem.RemoveReceiver(receiver!);}catch(Exception rollback){InitializationError+="; rollback: "+rollback.Message;}
                throw;
            }
        }
    }

    // DCCM's EventSystem calls this for every native event with a receiver list that holds it (HashLink's GC thread for the
    // GC events). No logging, no lock, nothing escapes.
    sealed class Receiver:IEventReceiver,IOnNativeEvent
    {
        readonly Table table;
        internal Receiver(Table table){this.table=table;}
        int IEventReceiver.Priority=>ReceiverPriority;
        public void OnNativeEvent(IOnNativeEvent.Event ev)
        {
            try
            {
                var id=ev.EventId;
                if(id==IOnNativeEvent.EventId.HL_EV_BEGORE_GC){table.Prime();return;}
                if(id!=IOnNativeEvent.EventId.HL_EV_GC_SEARCH_ROOT)return;
                Interlocked.Increment(ref CollectionCount);
                int code=table.Repair(ev.Data);
                if(code==FreedSlot)Interlocked.Increment(ref FreedCount);
                else if(code!=Nothing){Interlocked.Increment(ref LeftAloneCount);Volatile.Write(ref LastLeftAloneCode,code);}
            }
            catch{Interlocked.Increment(ref FaultCount);}
        }
    }

    static string Delta(long now,ref long last)=>(now-Interlocked.Exchange(ref last,now)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    // At most one line every 5 minutes, and only after a repair, an anomaly or a fault.
    static void Report()
    {
        try
        {
            if(Freed==Interlocked.Read(ref ReportedFreed)&&LeftAlone==Interlocked.Read(ref ReportedLeftAlone)&&Faults==Interlocked.Read(ref ReportedFaults))return;
            Serilog.Log.Information("[CoopFrameFix] GC root tail collections=+{Collections} freed=+{Freed} leftAlone=+{LeftAlone} lastLeftAlone={Last} faults=+{Faults}",
                Delta(Collections,ref ReportedCollections),Delta(Freed,ref ReportedFreed),Delta(LeftAlone,ref ReportedLeftAlone),LastLeftAlone,Delta(Faults,ref ReportedFaults));
        }
        catch{}
    }

    // ---------------------------------------------------------------- the pinned table
    internal delegate bool SlotTest<TSlot>(ref TSlot slot);
    internal delegate object SlotRead<TSlot>(ref TSlot slot);
    internal delegate void SlotAction<TSlot>(ref TSlot slot);

    internal abstract class Table
    {
        // HL_EV_BEGORE_GC (DCCM's receiver holds gcLock): the first collection this receiver sees takes the table as it is
        internal abstract void Prime();
        // HL_EV_GC_SEARCH_ROOT, right after SearchRoots: the repair; data = the event's Event_gc_roots*
        internal abstract int Repair(IntPtr data);
        internal abstract void Warm();
        // Install, after the receiver is registered (outside any GC callback): compiles the repair, then takes the table's state
        internal abstract void Settle();
    }

    // The repair against the pinned table (also driven by tests/offline/Test-GcRootTail.ps1 and Test-GcRootTailNative.ps1):
    //   roots = NativeEventReceiver.rootsCount (the nroots SearchRoots just reported); count = currentPageStartIndex + currentIndex
    //   if (count == roots) return Nothing;
    //   if (event.roots == null || event.nroots != roots) return NotScanned;  if (count != roots + 1) return CountMismatch;
    //   if (slot `roots` was counted and unreported when the previous collection ended, or no previous collection was seen) return Unverified;
    //   page/pageIndex/index = the cursor; at index 0 the last slot is the last of the previous page (SearchRoots' pop step)
    //   ref slot = ref page[index - 1];
    //   if (!slot.valid) return InvalidSlot;  if ((slot.strongRef ?? slot.weakRef.Target) is HashlinkObjHandle) return AliveSlot;
    //   cursor = (pageIndex, page, CalcPageStartIndex(), index - 1); slot.Free(); return FreedSlot;
    sealed class Table<TSlot>:Table where TSlot:struct
    {
        internal Func<IntPtr[]> RootsArray;
        internal Func<int> RootsCount,PageIndex,PageStart,Index,Calc;
        internal Func<List<TSlot[]>> Pages;
        internal Func<TSlot[]> Page;
        internal SlotTest<TSlot> Valid;
        internal SlotRead<TSlot> Holder;
        internal SlotAction<TSlot> Free;
        internal FieldInfo PageIndexField,PageField,PageStartField,IndexField;
        internal Action<object,int> Store;
        internal Func<ReaderWriterLockSlim> Lock;
        // boxed ints FieldInfo.SetValue copies into the cursor statics; Store refills them (no box per write)
        readonly object pageIndexBox=0,pageStartBox=0,indexBox=0;
        // [unreportedFrom, unreportedTo): the slots counted but not reported when the previous collection ended
        bool primed;
        int unreportedFrom,unreportedTo;

        void Write(FieldInfo field,object box,int value){Store(box,value);field.SetValue(null,box);}

        // NativeEventReceiver.rootsArray is empty until SearchRoots first runs (its first run allocates at least one entry), and
        // SearchRoots runs only after HashlinkObjManager's static constructor (which registers its receiver) has finished. While
        // it is empty this part reads no HashlinkObjManager static, so it never runs that constructor (HashLink allocations,
        // hl_add_root) itself, neither here nor inside a GC callback.
        bool TableUsed()=>RootsArray().Length!=0;

        internal override void Warm()
        {
            _=RootsArray();_=RootsCount();
            TSlot probe=default;
            _=Valid(ref probe);_=Holder(ref probe);
            Store(pageIndexBox,0);Store(pageStartBox,0);Store(indexBox,0);
            // reads only; else these compile at their first use in a GC callback (once per process)
            if(TableUsed()){_=PageIndex();_=PageStart();_=Index();_=Pages();_=Page();_=Calc();}
        }

        // The first collection's leftover may sit in [rootsCount, count) of the table as Install finds it (counted and unreported
        // when the collection before Install ended). Install takes that range under DCCM's gcLock read lock, as DCCM's own
        // AllocObjHandle does (a collection holds the write lock from HL_EV_BEGORE_GC to HL_EV_AFTER_GC, so it cannot run in
        // between; nothing here calls HashLink). A collection between AddReceiver and this lock primed the receiver already.
        internal override void Settle()
        {
            foreach(var name in new[]{nameof(Prime),nameof(Repair),nameof(Pop),nameof(TableUsed),nameof(Write)})
                RuntimeHelpers.PrepareMethod(typeof(Table<TSlot>).GetMethod(name,Declared)!.MethodHandle);
            if(!TableUsed())return;                                    // no SearchRoots yet: the first HL_EV_BEGORE_GC primes (empty)
            var gate=Lock();
            gate.EnterReadLock();
            try{if(!primed){unreportedFrom=RootsCount();unreportedTo=PageStart()+Index();primed=true;}}
            finally{gate.ExitReadLock();}
        }

        // HL_EV_BEGORE_GC: a receiver Install could not prime takes the range as the collection finds it (wider: it also holds
        // the slots counted since Install)
        internal override void Prime()
        {
            if(primed)return;
            if(!TableUsed()){unreportedFrom=unreportedTo=0;}          // SearchRoots has never run: no slot went unreported
            else{unreportedFrom=RootsCount();unreportedTo=PageStart()+Index();}
            primed=true;
        }

        internal override int Repair(IntPtr data)
        {
            if(!TableUsed()){primed=true;unreportedFrom=unreportedTo=0;return Nothing;}
            int roots=RootsCount();
            int count=PageStart()+Index();
            int code=count==roots?Nothing:Pop(data,roots,count);
            primed=true;unreportedFrom=roots;unreportedTo=code==FreedSlot?roots:count;
            return code;
        }

        int Pop(IntPtr data,int roots,int count)
        {
            if(data==IntPtr.Zero||Marshal.ReadIntPtr(data)==IntPtr.Zero||Marshal.ReadInt32(data,IntPtr.Size)!=roots)return NotScanned;
            if(count!=roots+1)return CountMismatch;
            if(!primed||(roots>=unreportedFrom&&roots<unreportedTo))return Unverified;
            int at=PageIndex();
            var current=Page();
            int top=Index();
            if(top==0)
            {
                if(at<=1)return PageUnderflow;
                at--;
                current=Pages()[at];
                top=current.Length;
            }
            ref TSlot last=ref current[top-1];
            if(!Valid(ref last))return InvalidSlot;
            if(Holder(ref last) is Hashlink.Marshaling.ObjHandle.HashlinkObjHandle)return AliveSlot;
            if(at!=PageIndex())
            {
                Write(PageIndexField,pageIndexBox,at);
                PageField.SetValue(null,current);
                Write(PageStartField,pageStartBox,Calc());
            }
            Write(IndexField,indexBox,top-1);
            Free(ref last);                                                 // valid = false, strongRef = null, the wrapper word 0, hlPtr = 0
            return FreedSlot;
        }
    }

    static FieldInfo Field(Type owner,string name,Type? type,bool isStatic)
    {
        var f=owner.GetField(name,Declared);
        if(f==null||(type!=null&&f.FieldType!=type)||f.IsStatic!=isStatic)throw new InvalidOperationException("Pinned "+owner.Name+"."+name+" changed");
        return f;
    }

    static MethodInfo Method(Type owner,string name,Type result,bool isStatic,params Type[] args)
    {
        var m=owner.GetMethod(name,Declared,null,args,null);
        if(m==null||m.ReturnType!=result||m.IsStatic!=isStatic)throw new InvalidOperationException("Pinned "+owner.Name+"."+name+" changed");
        return m;
    }

    static DynamicMethod Emitted(string name,Type result,Type[] args)=>new DynamicMethod("CoopFrameFix_GcRootTail_"+name,result,args,typeof(GcRootTail).Module,true);

    // ldsfld field; ret
    static T Reader<T>(FieldInfo field) where T:Delegate
    {
        var read=Emitted("Read_"+field.Name,field.FieldType,Type.EmptyTypes);
        var il=read.GetILGenerator();
        il.Emit(OpCodes.Ldsfld,field);
        il.Emit(OpCodes.Ret);
        return (T)read.CreateDelegate(typeof(T));
    }

    internal static Table Bind(Type manager)
    {
        var slot=manager.GetNestedType("ObjHandle",BindingFlags.NonPublic)??throw new InvalidOperationException("Pinned ObjHandle missing");
        if(!slot.IsValueType)throw new InvalidOperationException("Pinned ObjHandle changed");
        var bind=typeof(GcRootTail).GetMethod(nameof(BindSlots),BindingFlags.Static|BindingFlags.NonPublic)!.MakeGenericMethod(slot);
        return ((Func<Type,Table>)bind.CreateDelegate(typeof(Func<Type,Table>)))(manager);
    }

    static Table BindSlots<TSlot>(Type manager) where TSlot:struct
    {
        var slot=typeof(TSlot);
        var receiver=manager.GetNestedType("NativeEventReceiver",BindingFlags.NonPublic)??throw new InvalidOperationException("Pinned NativeEventReceiver missing");
        var pages=Field(manager,"handlePages",typeof(List<TSlot[]>),true);
        var page=Field(manager,"currentHandlePage",typeof(TSlot[]),true);
        var pageIndex=Field(manager,"currentHandlePageIndex",typeof(int),true);
        var pageStart=Field(manager,"currentPageStartIndex",typeof(int),true);
        var index=Field(manager,"currentIndex",typeof(int),true);
        var gcLock=Field(manager,"gcLock",typeof(ReaderWriterLockSlim),true);
        var rootsArray=Field(receiver,"rootsArray",typeof(IntPtr[]),true);
        var rootsCount=Field(receiver,"rootsCount",typeof(int),true);
        var valid=Field(slot,"valid",typeof(bool),false);
        Field(slot,"hlPtr",typeof(IntPtr),false);
        var weak=Field(slot,"weakRef",null,false);
        var isAllocated=weak.FieldType.GetProperty("IsAllocated",BindingFlags.Instance|BindingFlags.Public);
        var target=weak.FieldType.GetProperty("Target",BindingFlags.Instance|BindingFlags.Public);
        if(!weak.FieldType.IsValueType||isAllocated==null||isAllocated.PropertyType!=typeof(bool)||target==null||target.PropertyType!=typeof(object))
            throw new InvalidOperationException("Pinned ObjHandle.weakRef changed");
        var strong=Field(slot,"strongRef",typeof(Hashlink.Marshaling.ObjHandle.HashlinkObjHandle),false);
        var calc=Method(manager,"CalcPageStartIndex",typeof(int),true);
        var free=Method(slot,"Free",typeof(void),false);
        var events=typeof(IOnNativeEvent.Event_gc_roots);
        var nroots=events.GetField("nroots");
        var reported=events.GetField("roots");
        if(!events.IsLayoutSequential||events.GetFields().Length!=2||reported==null||!reported.FieldType.IsPointer||nroots==null||nroots.FieldType!=typeof(int))
            throw new InvalidOperationException("ModCore Event_gc_roots changed");    // { void** roots; int nroots; }: nroots at IntPtr.Size
        Method(receiver,"SearchRoots",typeof(void),true,events.MakeByRefType());
        var byRef=new[]{slot.MakeByRefType()};
        // ldarg.0; ldfld valid; ret
        var validRead=Emitted("Valid",typeof(bool),byRef);
        var il=validRead.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld,valid);
        il.Emit(OpCodes.Ret);
        // slot.strongRef ?? (slot.weakRef.IsAllocated ? slot.weakRef.Target : null)
        var holderRead=Emitted("Holder",typeof(object),byRef);
        il=holderRead.GetILGenerator();
        var handle=il.DeclareLocal(weak.FieldType);
        var found=il.DefineLabel();
        var none=il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld,strong);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brtrue,found);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld,weak);
        il.Emit(OpCodes.Stloc,handle);
        il.Emit(OpCodes.Ldloca_S,handle);
        il.Emit(OpCodes.Call,isAllocated.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse,none);
        il.Emit(OpCodes.Ldloca_S,handle);
        il.Emit(OpCodes.Call,target.GetGetMethod()!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(none);
        il.Emit(OpCodes.Ldnull);
        il.MarkLabel(found);
        il.Emit(OpCodes.Ret);
        // ldarg.0; unbox int32; ldarg.1; stind.i4; ret: refills one of the table's own boxes
        var store=Emitted("Store",typeof(void),new[]{typeof(object),typeof(int)});
        il=store.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox,typeof(int));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stind_I4);
        il.Emit(OpCodes.Ret);
        return new Table<TSlot>
        {
            RootsArray=Reader<Func<IntPtr[]>>(rootsArray),
            RootsCount=Reader<Func<int>>(rootsCount),
            PageIndex=Reader<Func<int>>(pageIndex),
            PageStart=Reader<Func<int>>(pageStart),
            Index=Reader<Func<int>>(index),
            Pages=Reader<Func<List<TSlot[]>>>(pages),
            Page=Reader<Func<TSlot[]>>(page),
            Calc=(Func<int>)calc.CreateDelegate(typeof(Func<int>)),
            Valid=(SlotTest<TSlot>)validRead.CreateDelegate(typeof(SlotTest<TSlot>)),
            Holder=(SlotRead<TSlot>)holderRead.CreateDelegate(typeof(SlotRead<TSlot>)),
            Free=(SlotAction<TSlot>)free.CreateDelegate(typeof(SlotAction<TSlot>)),   // open instance: Free() on the slot in its page
            PageIndexField=pageIndex,PageField=page,PageStartField=pageStart,IndexField=index,
            Store=(Action<object,int>)store.CreateDelegate(typeof(Action<object,int>)),
            Lock=Reader<Func<ReaderWriterLockSlim>>(gcLock),
        };
    }
}
