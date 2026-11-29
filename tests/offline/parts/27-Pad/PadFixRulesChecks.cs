using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

// Managed checks of source\PadFixRules.cs (CoopPadFix, unit U5). Run by Test-Managed.ps1; every mutant of
// checks\Test-Mutants.ps1 must make at least one of them fail. Prints each failure; Run() returns the failure count.
public static class PadFixRulesChecks
{
    static int _fail,_count;
    static void Is(bool ok,string what){_count++;if(!ok){_fail++;Console.WriteLine("  FAIL "+what);}}
    static void Eq<T>(T actual,T expected,string what){_count++;if(!EqualityComparer<T>.Default.Equals(actual,expected)){_fail++;Console.WriteLine("  FAIL "+what+": got <"+actual+"> want <"+expected+">");}}
    static bool Throws(Action a){try{a();return false;}catch{return true;}}

    public static int Run()
    {
        _fail=0;_count=0;
        Switches();Names();Decisions();Codes();Tables();State();Paths();Flow();Lines();Gate();Budget();
        Console.WriteLine("  PadFixRulesChecks: "+_count+" checks, "+_fail+" failed");
        return _fail;
    }

    static void Switches()
    {
        Eq(PadFixRules.SwitchSet("1"),true,"switch 1");
        foreach(var v in new[]{null,"","0","true","yes"," 1"})Eq(PadFixRules.SwitchSet(v),false,"switch '"+v+"'");
        Eq(PadFixRules.PartSwitch,"COOP_PAD_DISABLE","part switch name");
        Eq(PadFixRules.DpadSwitch,"COOP_PAD_DPAD_DISABLE","dpad switch name");
        Eq(PadFixRules.GlyphSwitch,"COOP_PAD_GLYPHS_DISABLE","glyph switch name");
        Eq(PadFixRules.QaStateVariable,"COOP_QA_PAD_STATE","qa state variable");
    }

    // Assets.getControlId (f@5852, Assets.hx:921-923) in Auto mode: ps4 = name.indexOf("PS4")>=0, ps5 = indexOf("PS5").
    static string GameGlyphs(string name)=>name==null?"xbox":name.IndexOf("PS4",StringComparison.Ordinal)>=0?"ps4":name.IndexOf("PS5",StringComparison.Ordinal)>=0?"ps5":"xbox";
    static void Names()
    {
        var cases=new (string name,string shown)[]{
            ("DualSense Wireless Controller","PS5 DualSense Wireless Controller"),          // SDL3 3.4.14 HIDAPI name of a DualSense
            ("DualSense Edge Wireless Controller","PS5 DualSense Edge Wireless Controller"),
            ("dualsense wireless controller","PS5 dualsense wireless controller"),
            ("DUALSENSE","PS5 DUALSENSE"),
            ("PS5 Controller",null),("PS4 Controller",null),("PS5 DualSense Wireless Controller",null),("DualSense (PS4 mode)",null),
            ("Xbox Series X Controller",null),("XInput Controller #1",null),("Dummy GamePad",null),("Nintendo Switch Pro Controller",null),
            ("Wireless Controller",null),("DualShock 4",null),("",null),(null,null),
            ("DualSense ps5 edition","PS5 DualSense ps5 edition")};       // the game's test is case-sensitive: "ps5" is not "PS5"
        foreach(var (name,shown) in cases)Eq(PadFixRules.MapPadName(name),shown,"MapPadName('"+name+"')");
        // What the game decides with the name the part hands it.
        Eq(GameGlyphs(PadFixRules.MapPadName("DualSense Wireless Controller")??"DualSense Wireless Controller"),"ps5","DualSense gets PS5 glyphs");
        Eq(GameGlyphs("DualSense Wireless Controller"),"xbox","without the part a DualSense gets Xbox glyphs");
        Eq(GameGlyphs(PadFixRules.MapPadName("PS4 Controller")??"PS4 Controller"),"ps4","DualShock 4 keeps PS4 glyphs");
        Eq(GameGlyphs(PadFixRules.MapPadName("Xbox Series X Controller")??"Xbox Series X Controller"),"xbox","Xbox keeps Xbox glyphs");
        // Applying the rule to its own output changes nothing (no double prefix through repeated get_name calls).
        foreach(var (name,_) in cases){var once=PadFixRules.MapPadName(name)??name;Eq(PadFixRules.MapPadName(once),null,"idempotent '"+name+"'");}
        Eq(PadFixRules.DescribeShownName("PS5 DualSense Wireless Controller"),"'DualSense Wireless Controller' shown as 'PS5 DualSense Wireless Controller'","describe renamed");
        Eq(PadFixRules.DescribeShownName("PS5 Controller"),"'PS5 Controller'","describe native PS5");
        Eq(PadFixRules.DescribeShownName("Xbox Series X Controller"),"'Xbox Series X Controller'","describe xbox");
        Eq(PadFixRules.DescribeShownName(null),"(none)","describe none");
        var icons=new[]{"default (auto)","xbox","ps4","ps5","joycons","switch-pro"};
        for(int i=0;i<icons.Length;i++)Eq(PadFixRules.IconsUsedName(i),icons[i],"icons "+i);
        Eq(PadFixRules.IconsUsedName(9),"unknown(9)","icons 9");
        Eq(PadFixRules.IconsUsedName(-1),"unknown(-1)","icons -1");
    }

    static void Decisions()
    {
        var A=PadFixRules.DpadAction.SetMovement;var R=PadFixRules.DpadAction.Record;var N=PadFixRules.DpadAction.None;
        var markers=new[]{PadFixRules.Marker.Absent,PadFixRules.Marker.Present,PadFixRules.Marker.Unreadable};
        var bounds=new bool?[]{null,false,true};
        foreach(var m in markers)foreach(var b in bounds)
        {
            // A new copy: the marker and the bindings are not consulted.
            D(false,2,m,b,A,"new-copy-default");D(false,1,m,b,A,"new-copy-default");D(false,0,m,b,R,"new-copy-movement");D(false,7,m,b,A,"new-copy-default");
            // An existing copy with a record: never touched again.
            foreach(var d in new[]{0,1,2,3,-1})D(true,d,PadFixRules.Marker.Present,b,N,"kept-marker");
            foreach(var d in new[]{0,1,2,3,-1})D(true,d,PadFixRules.Marker.Unreadable,b,N,"postponed-marker-unreadable");
        }
        D(true,2,PadFixRules.Marker.Absent,false,A,"migrated");
        D(true,2,PadFixRules.Marker.Absent,true,R,"kept-bound");
        D(true,2,PadFixRules.Marker.Absent,null,N,"postponed-bindings-unreadable");
        foreach(var b in bounds){D(true,0,PadFixRules.Marker.Absent,b,R,"kept-movement");D(true,1,PadFixRules.Marker.Absent,b,R,"kept-camera");D(true,3,PadFixRules.Marker.Absent,b,R,"kept-other");D(true,-1,PadFixRules.Marker.Absent,b,R,"kept-other");}
        Eq(new PadFixRules.DpadDecision(N,"x").Records,false,"None does not record");
        Eq(new PadFixRules.DpadDecision(R,"x").Records,true,"Record records");
        Eq(new PadFixRules.DpadDecision(A,"x").Records,true,"SetMovement records");
        // Every recordable decision outcome parses back from the state file; the others are never written.
        foreach(var o in new[]{"new-copy-default","new-copy-movement","migrated","kept-bound","kept-movement","kept-camera","kept-other"})Eq(PadFixRules.IsRecordedOutcome(o),true,"recorded "+o);
        foreach(var o in new[]{"kept-marker","postponed-marker-unreadable","postponed-bindings-unreadable","",null,"MIGRATED"})Eq(PadFixRules.IsRecordedOutcome(o),false,"not recorded "+o);
        Eq(PadFixRules.IsPostponed(new PadFixRules.DpadDecision(N,"postponed-bindings-unreadable")),true,"postponed");
        Eq(PadFixRules.IsPostponed(new PadFixRules.DpadDecision(N,"kept-marker")),false,"kept is not postponed");
        Eq(PadFixRules.DpadMovement,0,"movement value");Eq(PadFixRules.DpadCamera,1,"camera value");Eq(PadFixRules.DpadBindable,2,"bindable value");
    }
    static void D(bool existed,int dpad,PadFixRules.Marker m,bool? bound,PadFixRules.DpadAction action,string outcome)
    {
        var d=PadFixRules.DecideDpad(existed,dpad,m,bound);
        Eq(d.Action+"/"+d.Outcome,action+"/"+outcome,"DecideDpad(existed="+existed+",dpad="+dpad+",marker="+m+",bound="+(bound?.ToString()??"null")+")");
    }

    // The gamepad tables of the audit copies' dc_options.json (baseline 88CE6CFB, dpadFunction=2): no action uses a D-pad code.
    static readonly int?[][] AuditGamepadNormal={new int?[]{7,null,null},new int?[]{9,null,null},new int?[]{6,null,null},new int?[]{18,29,29},new int?[]{28,null,null},
        new int?[]{11,null,null},new int?[]{7,null,null},new int?[]{29,24,29},new int?[]{3,null,null},new int?[]{29,27,29},new int?[]{1,null,null},new int?[]{7,9,null},
        new int?[]{29,27,29},new int?[]{29,24,29},new int?[]{29,26,29},new int?[]{28,null,null},new int?[]{6,8,null},new int?[]{2,null,null},new int?[]{1,null,null},
        new int?[]{29,23,29},new int?[]{21,29,29},new int?[]{4,null,null},new int?[]{20,29,29},new int?[]{3,null,null},new int?[]{0,null,null},new int?[]{8,null,null},
        new int?[]{0,null,null},new int?[]{2,null,null},new int?[]{9,null,null},new int?[]{17,29,29},new int?[]{5,null,null},new int?[]{29,26,29},new int?[]{2,null,null},
        new int?[]{29,23,29},new int?[]{28,null,null},new int?[]{6,null,null},new int?[]{11,null,null},new int?[]{2,null,null}};
    static void Codes()
    {
        Eq(PadFixRules.AnyDpadCode(AuditGamepadNormal.SelectMany(a=>a)),false,"audit tables have no D-pad code");
        // Movement after configController with dpadFunction 0 (Options.hx:1030-1033): up [21,29,12] left [17,29,14] down [20,29,13] right [18,29,15].
        Eq(PadFixRules.AnyDpadCode(new int?[]{21,29,12}),true,"movement after migration");
        for(int c=12;c<=15;c++)Eq(PadFixRules.AnyDpadCode(new int?[]{null,c}),true,"code "+c);
        foreach(var c in new[]{11,16,29,0,-12,112})Eq(PadFixRules.AnyDpadCode(new int?[]{c}),false,"code "+c);
        Eq(PadFixRules.AnyDpadCode(new int?[]{null,null}),false,"empty slots");
        Eq(PadFixRules.AnyDpadCode(Array.Empty<int?>()),false,"no slots");
        Eq(PadFixRules.DpadUp,12,"up");Eq(PadFixRules.DpadDown,13,"down");Eq(PadFixRules.DpadLeft,14,"left");Eq(PadFixRules.DpadRight,15,"right");
        void C(object v,bool ok,int? code,string what){var r=PadFixRules.TryCode(v,out var c);Eq(r,ok,"TryCode ok "+what);if(ok)Eq(c,code,"TryCode value "+what);}
        C(null,true,null,"null");C(12,true,12,"int");C(13L,true,13,"long");C((short)14,true,14,"short");C((byte)15,true,15,"byte");C((sbyte)-1,true,-1,"sbyte");
        C((ushort)29,true,29,"ushort");C(29u,true,29,"uint");C(12.0,true,12,"double");C(12f,true,12,"float");
        C(12.5,false,null,"fraction");C(13.5f,false,null,"float fraction");C("12",false,null,"string");C(new object(),false,null,"object");C(long.MaxValue,false,null,"huge long");C(double.NaN,false,null,"NaN");
        C(uint.MaxValue,false,null,"huge uint");C(1e12,false,null,"huge double");
    }

    // A model of the game's Reflect over a gamepad table, as DCCM 35.13.5 behaves (native run a2-U5-pad-1): Reflect.field's
    // Dynamic result comes back raw (RawObject, a Hashlink.Proxy.HashlinkObj there); only Dynamic (GameProxy's
    // GetProxy<object>) turns it into the array proxy (ArrayProxy) whose slots can be read. Slots refuses a raw object,
    // as the part's ArrayBase/ArrayDyn type tests do.
    sealed class RawObject{public object Proxy;}
    sealed class ArrayProxy{public object[] Values;public ArrayProxy(params object[] v){Values=v;}}
    sealed class TableModel{public readonly List<(string name,object value)> Fields=new();public TableModel Add(string n,object v){Fields.Add((n,v));return this;}}
    sealed class TablePort:PadFixRules.ITablePort
    {
        public bool Converts=true;public int FieldCalls,DynamicCalls,RawSeenBySlots;
        public IList<object> FieldNames(object table)=>table is TableModel t?t.Fields.Select(f=>(object)f.name).ToList():null;
        public object Field(object table,object name)
        {
            FieldCalls++;
            var t=(TableModel)table;var hit=t.Fields.First(f=>Equals(f.name,name));
            return hit.value==null?null:new RawObject{Proxy=hit.value};
        }
        public object Dynamic(object value){DynamicCalls++;return Converts&&value is RawObject r?r.Proxy:value;}
        public IList<object> Slots(object value){if(value is RawObject)RawSeenBySlots++;return value is ArrayProxy a?a.Values:null;}
    }
    static TableModel Table(int?[][] actions){var t=new TableModel();for(int i=0;i<actions.Length;i++)t.Add("a"+i,new ArrayProxy(actions[i].Select(c=>(object)c).ToArray()));return t;}
    static TableModel Movement(params int[] third)=>new TableModel().Add("up",new ArrayProxy(21,29,third[0])).Add("left",new ArrayProxy(17,29,third[1])).Add("down",new ArrayProxy(20,29,third[2])).Add("right",new ArrayProxy(18,29,third[3]));
    static void Tables()
    {
        var p=new TablePort();
        // The audit baseline table (no D-pad code): readable only through the conversion of every Reflect.field value.
        Eq(PadFixRules.TableHasDpadCode(p,Table(AuditGamepadNormal)),(bool?)false,"audit table through raw Reflect.field values");
        Eq(p.FieldCalls,AuditGamepadNormal.Length,"one Reflect.field per action");Eq(p.DynamicCalls,AuditGamepadNormal.Length,"every Reflect.field value converted");Eq(p.RawSeenBySlots,0,"no raw value reaches the shape test");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),Movement(29,29,29,29)),(bool?)false,"movement before migration");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),Movement(12,14,13,15)),(bool?)true,"movement after migration");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel().Add("x",new ArrayProxy(null,null,15))),(bool?)true,"code in the last slot");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel().Add("x",new ArrayProxy(1)).Add("y",new ArrayProxy(12))),(bool?)true,"code in a later action");
        // Without the conversion the raw value has no known shape: the decision waits (never "no D-pad code").
        var raw=new TablePort{Converts=false};
        Eq(PadFixRules.TableHasDpadCode(raw,Table(AuditGamepadNormal)),(bool?)null,"raw value unconverted: unknown shape");
        Eq(raw.RawSeenBySlots,1,"raw value refused by the shape test");
        // Shapes.
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),null),(bool?)false,"missing table: no code");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel()),(bool?)false,"empty table");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),"not a table"),(bool?)null,"unreadable field list");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel().Add("x",null).Add("y",new ArrayProxy(3))),(bool?)false,"null action skipped");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel().Add("x",null).Add("y",new ArrayProxy(13))),(bool?)true,"null action skipped, later code found");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel().Add("x",7).Add("y",new ArrayProxy(12))),(bool?)null,"non-array action: unknown shape");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel().Add("x",new ArrayProxy("12")).Add("y",new ArrayProxy(12))),(bool?)null,"non-numeric slot: unknown shape");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel().Add(null,new ArrayProxy(12))),(bool?)null,"unnamed field: unknown shape");
        Eq(PadFixRules.TableHasDpadCode(new TablePort(),new TableModel().Add("x",new ArrayProxy(12.0,null))),(bool?)true,"float code");
        // Both tables.
        var none=Movement(29,29,29,29);var some=Movement(12,14,13,15);var bad=new TableModel().Add("x",7);
        Eq(PadFixRules.DpadCodesBound(new TablePort(),none,none),(bool?)false,"neither table");
        Eq(PadFixRules.DpadCodesBound(new TablePort(),some,none),(bool?)true,"normal table");
        Eq(PadFixRules.DpadCodesBound(new TablePort(),none,some),(bool?)true,"custom table");
        Eq(PadFixRules.DpadCodesBound(new TablePort(),none,null),(bool?)false,"no custom table");
        Eq(PadFixRules.DpadCodesBound(new TablePort(),bad,none),(bool?)null,"normal unreadable");
        Eq(PadFixRules.DpadCodesBound(new TablePort(),none,bad),(bool?)null,"custom unreadable");
        Eq(PadFixRules.DpadCodesBound(new TablePort(),some,bad),(bool?)null,"custom unreadable after a normal code");
        Eq(PadFixRules.DpadCodesBound(new TablePort{Converts=false},Table(AuditGamepadNormal),none),(bool?)null,"both tables: raw values unconverted wait");
    }

    static void State()
    {
        var utc=new DateTime(2026,11,12,10,20,30,DateTimeKind.Utc);
        var text=PadFixRules.FormatState("migrated",2,0,utc);
        Eq(text,"CoopPadFix-state-1\ndpad=migrated\nbefore=2\nafter=0\nutc=2026-11-12T10:20:30.0000000Z\n","state text");
        Eq(PadFixRules.ParseState(text,out var o),PadFixRules.Marker.Present,"parse present");Eq(o,"migrated","parse outcome");
        Eq(PadFixRules.ParseState(text.Replace("\n","\r\n"),out o),PadFixRules.Marker.Present,"parse CRLF");Eq(o,"migrated","CRLF outcome");
        Eq(PadFixRules.ParseState(null,out o),PadFixRules.Marker.Absent,"no file");Eq(o,null,"no file outcome");
        foreach(var bad in new[]{"","\n","CoopPadFix-state-2\ndpad=migrated\n","coopPadFix-state-1\ndpad=migrated\n"," CoopPadFix-state-1\ndpad=migrated\n","CoopPadFix-state-1\n","CoopPadFix-state-1\ndpad=kept-marker\n",
            "CoopPadFix-state-1\ndpad=\n","CoopPadFix-state-1\ndpad= migrated\n","CoopPadFix-state-1\nDPAD=migrated\n","dpad=migrated\nCoopPadFix-state-1\n","CoopPadFix-state-1\ndpad=MIGRATED\n"})
        {Eq(PadFixRules.ParseState(bad,out o),PadFixRules.Marker.Unreadable,"unreadable '"+bad.Replace("\n","|")+"'");Eq(o,null,"unreadable outcome '"+bad.Replace("\n","|")+"'");}
        // The first dpad= line decides.
        Eq(PadFixRules.ParseState("CoopPadFix-state-1\nnote=x\ndpad=kept-bound\ndpad=migrated\n",out o),PadFixRules.Marker.Present,"first dpad line");Eq(o,"kept-bound","first dpad outcome");
        foreach(var r in PadFixRules.RecordedOutcomes){Eq(PadFixRules.ParseState(PadFixRules.FormatState(r,2,0,utc),out o),PadFixRules.Marker.Present,"round trip "+r);Eq(o,r,"round trip outcome "+r);}
        Is(Throws(()=>PadFixRules.FormatState("kept-marker",2,2,utc)),"FormatState refuses an unrecorded outcome");
        Is(Throws(()=>PadFixRules.FormatState(null,2,2,utc)),"FormatState refuses null");
        Eq(PadFixRules.FormatState("kept-other",-7,-7,new DateTime(2026,1,2,3,4,5,DateTimeKind.Utc)).Contains("before=-7\nafter=-7\n"),true,"negative values invariant");
    }

    static void Paths()
    {
        var game=Path.Combine(Path.GetTempPath(),"fixture-coop");var data=Path.Combine(game,"coremod","data","CoopPack");
        Eq(PadFixRules.StatePath(data,game,null,null),Path.Combine(data,"CoopPadFix.state"),"normal play: module data folder");
        Eq(PadFixRules.StatePath(data,game,"0","x"),Path.Combine(data,"CoopPadFix.state"),"COOP_PROBE=0 ignores the QA name");
        Eq(PadFixRules.StatePath(data,game,"1",null),Path.Combine(game,"qa","CoopPadFix","default","CoopPadFix.state"),"QA default");
        Eq(PadFixRules.StatePath(null,game,"1",""),Path.Combine(game,"qa","CoopPadFix","default","CoopPadFix.state"),"QA empty name");
        Eq(PadFixRules.StatePath(data,game,"1","u5-pad-marker.01"),Path.Combine(game,"qa","CoopPadFix","u5-pad-marker.01","CoopPadFix.state"),"QA named");
        Is(Throws(()=>PadFixRules.StatePath(null,game,null,null)),"no data folder refused");
        Is(Throws(()=>PadFixRules.StatePath("",game,null,null)),"empty data folder refused (no relative state path)");
        Is(Throws(()=>PadFixRules.StatePath(null,null,"1",null)),"QA without game folder refused");
        foreach(var bad in new[]{"..","a..b",@"..\x","a/b",@"a\b","-x","_x",".x","a b",new string('a',81),"a:b"})Is(Throws(()=>PadFixRules.StatePath(data,game,"1",bad)),"QA name refused '"+bad+"'");
        Eq(PadFixRules.QaNameValid(new string('a',80)),true,"80 chars allowed");
        Eq(PadFixRules.QaNameValid("A9_-.z"),true,"allowed characters");
    }

    // A model of the Options port: records every call in order.
    sealed class Port:PadFixRules.IOptionsPort
    {
        public int DpadValue;public bool Ready=true;public PadFixRules.Marker MarkerValue=PadFixRules.Marker.Absent;public bool? Bound=false;
        public bool SaveThrows,WriteThrows;public readonly List<string> Calls=new();public string Written;
        public int Dpad{get{Calls.Add("Dpad");return DpadValue;}}
        public bool ControllerReady{get{Calls.Add("ControllerReady");return Ready;}}
        public PadFixRules.Marker ReadMarker(){Calls.Add("ReadMarker");return MarkerValue;}
        public bool? DpadCodesBound(){Calls.Add("DpadCodesBound");return Bound;}
        public void SetDpadMovement(){Calls.Add("SetDpadMovement");DpadValue=0;}
        public void ConfigController(){Calls.Add("ConfigController");}
        public void Save(){Calls.Add("Save");if(SaveThrows)throw new IOException("disk full");}
        public void WriteMarker(string text){Calls.Add("WriteMarker");if(WriteThrows)throw new UnauthorizedAccessException("denied");Written=text;}
        public string Seq=>string.Join(",",Calls);
    }
    static void Flow()
    {
        var utc=new DateTime(2026,11,12,0,0,0,DateTimeKind.Utc);
        var p=new Port{DpadValue=2};var r=PadFixRules.RunDpad(p,true,utc);
        Eq(p.Seq,"Dpad,ReadMarker,DpadCodesBound,SetDpadMovement,ControllerReady,ConfigController,Save,WriteMarker","migration order");
        Eq(r.Decision.Outcome,"migrated","migration outcome");Eq(r.Before,2,"before");Eq(r.After,0,"after");Eq(p.DpadValue,0,"option set");
        Eq(r.Configured&&r.Saved&&r.Recorded,true,"configured, saved, recorded");Eq(r.RecordError,null,"no record error");Eq(r.Marker,PadFixRules.Marker.Absent,"marker absent");Eq(r.CodesBound,(bool?)false,"bound read");
        Eq(PadFixRules.ParseState(p.Written,out var o),PadFixRules.Marker.Present,"record parses");Eq(o,"migrated","record outcome");
        Eq(p.Written.Contains("before=2\nafter=0\n"),true,"record before/after");

        p=new Port{DpadValue=2,Ready=false};r=PadFixRules.RunDpad(p,true,utc);
        Eq(p.Seq,"Dpad,ReadMarker,DpadCodesBound,SetDpadMovement,ControllerReady,Save,WriteMarker","no controller: no configController");
        Eq(r.Configured,false,"not configured");Eq(r.Saved,true,"saved");

        p=new Port{DpadValue=2,MarkerValue=PadFixRules.Marker.Present};r=PadFixRules.RunDpad(p,true,utc);
        Eq(p.Seq,"Dpad,ReadMarker","marker present: read only");Eq(r.After,2,"marker keeps 2");Eq(p.Written,null,"marker: nothing written");Eq(r.CodesBound,(bool?)null,"marker: bindings not read");
        Eq(r.Recorded,false,"marker: not recorded");Eq(r.RecordError,null,"marker: no record attempt");Eq(r.Saved||r.Configured,false,"marker: not saved");
        Eq(r.Marker,PadFixRules.Marker.Present,"marker reported");

        p=new Port{DpadValue=2,MarkerValue=PadFixRules.Marker.Unreadable};r=PadFixRules.RunDpad(p,true,utc);
        Eq(p.Seq,"Dpad,ReadMarker","unreadable marker: read only");Eq(r.Decision.Outcome,"postponed-marker-unreadable","unreadable outcome");
        Eq(r.Recorded,false,"unreadable: not recorded");Eq(r.RecordError,null,"unreadable: no record attempt");

        p=new Port{DpadValue=2,Bound=true};r=PadFixRules.RunDpad(p,true,utc);
        Eq(p.Seq,"Dpad,ReadMarker,DpadCodesBound,WriteMarker","bound: record only");Eq(r.Decision.Outcome,"kept-bound","bound outcome");Eq(r.After,2,"bound keeps 2");Eq(r.Saved,false,"bound: not saved");

        p=new Port{DpadValue=2,Bound=null};r=PadFixRules.RunDpad(p,true,utc);
        Eq(p.Seq,"Dpad,ReadMarker,DpadCodesBound","bindings unreadable: no write");Eq(r.Decision.Outcome,"postponed-bindings-unreadable","unreadable bindings outcome");Eq(r.Recorded,false,"not recorded");

        p=new Port{DpadValue=0};r=PadFixRules.RunDpad(p,true,utc);
        Eq(p.Seq,"Dpad,ReadMarker,WriteMarker","movement already: record only, bindings not read");Eq(r.Decision.Outcome,"kept-movement","movement outcome");
        p=new Port{DpadValue=1};r=PadFixRules.RunDpad(p,true,utc);
        Eq(p.Seq,"Dpad,ReadMarker,WriteMarker","camera: record only");Eq(r.Decision.Outcome,"kept-camera","camera outcome");

        p=new Port{DpadValue=2,MarkerValue=PadFixRules.Marker.Present,Bound=true};r=PadFixRules.RunDpad(p,false,utc);
        Eq(p.Seq,"Dpad,SetDpadMovement,ControllerReady,ConfigController,Save,WriteMarker","new copy: no marker or bindings read");
        Eq(r.Decision.Outcome,"new-copy-default","new copy outcome");Eq(r.After,0,"new copy after");Eq(r.Marker,PadFixRules.Marker.Absent,"new copy marker not read");
        Eq(PadFixRules.ParseState(p.Written,out o),PadFixRules.Marker.Present,"new copy record");Eq(o,"new-copy-default","new copy record outcome");

        p=new Port{DpadValue=0};r=PadFixRules.RunDpad(p,false,utc);
        Eq(p.Seq,"Dpad,WriteMarker","new copy already movement");Eq(r.Decision.Outcome,"new-copy-movement","new copy movement outcome");

        p=new Port{DpadValue=2,WriteThrows=true};r=PadFixRules.RunDpad(p,true,utc);
        Eq(r.Saved&&!r.Recorded,true,"record failure after save");Eq(r.RecordError,"denied","record error text");Eq(r.After,0,"option kept on record failure");

        p=new Port{DpadValue=2,SaveThrows=true};
        Is(Throws(()=>PadFixRules.RunDpad(p,true,utc)),"save failure propagates");
        Eq(p.Calls.Contains("WriteMarker"),false,"no record after a failed save");
    }

    static readonly Regex Critical=new("(?i)(Initialization failed|check failed|fell back|differs from a fresh|Frame skipped|failed to start|switched off| ERR\\]|FTL\\])");
    static void Lines()
    {
        var utc=DateTime.UtcNow;
        string L(int dpad,bool existed,PadFixRules.Marker m,bool? b,bool ready=true,bool writeThrows=false){var p=new Port{DpadValue=dpad,MarkerValue=m,Bound=b,Ready=ready,WriteThrows=writeThrows};return PadFixRules.DpadLine(PadFixRules.RunDpad(p,existed,utc));}
        Eq(L(2,true,PadFixRules.Marker.Absent,false),"D-pad: migrated (dpadFunction 2 -> 0, saved, movement bound, recorded)","migrated line");
        Eq(L(2,true,PadFixRules.Marker.Absent,false,false),"D-pad: migrated (dpadFunction 2 -> 0, saved, recorded)","migrated line without controller");
        Eq(L(2,true,PadFixRules.Marker.Present,false),"D-pad: kept-marker (dpadFunction 2 unchanged)","marker line");
        Eq(L(2,false,PadFixRules.Marker.Absent,false),"D-pad: new-copy-default (dpadFunction 2 -> 0, saved, movement bound, recorded)","new copy line");
        Eq(L(2,true,PadFixRules.Marker.Absent,true),"D-pad: kept-bound (dpadFunction 2 unchanged, recorded)","bound line");
        Eq(L(2,true,PadFixRules.Marker.Absent,false,true,true),"D-pad: migrated (dpadFunction 2 -> 0, saved, movement bound, record not written: denied)","record failure line");
        Eq(L(2,true,PadFixRules.Marker.Absent,null),"D-pad: postponed-bindings-unreadable (dpadFunction 2 unchanged)","postponed line");
        foreach(var m in new[]{PadFixRules.Marker.Absent,PadFixRules.Marker.Present,PadFixRules.Marker.Unreadable})foreach(var e in new[]{true,false})foreach(var d in new[]{0,1,2,3})foreach(var b in new bool?[]{null,true,false})
            Is(!Critical.IsMatch(L(d,e,m,b)),"no critical words: "+L(d,e,m,b));
        foreach(var n in new[]{"DualSense Wireless Controller","PS4 Controller"})Is(!Critical.IsMatch(PadFixRules.DescribeShownName(PadFixRules.MapPadName(n)??n)),"name line "+n);
    }

    static void Gate()
    {
        // M1 B7b (derived; gap G2-B7-1): the 82 gate checks of SRC's own PadFixGate (8 consecutive / 64 total, Fail() true once
        // at the trip, ConsecutiveLimit, TotalLimit, Name) are comment lines. M1's PadFixGate is the FaultGate subclass of
        // parts/27-Pad/PadFixGate.cs, which this BCL-only suite cannot compile; G10 install-once runs the same two sequences on
        // the product type (FaultEdge, the live Tripped field, Faults; Standard 8/64) and FaultGateTests.TestPadProbeReadsTheSubclass
        // the probe's reads. PadFixRules.cs keeps no gate class (its lines 269-288 are comment lines).
        //
        //
        //
        //
    }

    static void Budget()
    {
        var b=new PadFixLogBudget(3);
        Eq(b.Take(),true,"1");Eq(b.Take(),true,"2");Eq(b.Take(),true,"3");Eq(b.Take(),false,"4 refused");Eq(b.Used,3,"used");
        Eq(new PadFixLogBudget(0).Take(),false,"zero budget");
        var n=new PadFixNameBook(2);
        Eq(n.FirstSight("a"),true,"first a");Eq(n.FirstSight("a"),false,"second a");Eq(n.FirstSight("b"),true,"first b");
        Eq(n.FirstSight("c"),false,"book full");Eq(n.FirstSight("b"),false,"second b");
        var e=new PadFixNameBook(8);
        Eq(e.FirstSight(null),true,"first null");Eq(e.FirstSight(""),false,"null equals empty");Eq(e.FirstSight(null),false,"second null");
    }
}
