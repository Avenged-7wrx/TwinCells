using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using dc.libs.heaps.slib;
using DeadCellsMultiplayerMod;
using TwinCells.Platform;
public sealed partial class CoopSyncFixes
{
    private static readonly Dictionary<IntPtr,int> EmptyBodyTints=new();
    private static readonly Dictionary<IntPtr,int> TintScratch=new(4);
    internal static Dictionary<IntPtr,int> BodyTints=EmptyBodyTints;// M1 (migration design 2.3 R4, D-M1-21): internal, part 7 reads BodyTints, TintDraws, BodyDrawHook, TwoPlayerColors and PlayerPaletteId typed; part 10 BodyDrawHook (R5)
    internal static readonly long[] TintDraws=new long[5];
    internal static Delegate BodyDrawHook;
    internal static bool BodyDrawHookInstalled;
    internal static readonly bool TwoPlayerColors=Environment.GetEnvironmentVariable("COOP_TWO_PLAYER_COLORS")=="1";
    private struct TintState {public dc.h3d.Vector Color;public double R,G,B;}
    internal static int PlayerPaletteId(int id,bool pairProfile)
        =>id>=1 && id<=4?(pairProfile && id!=1?2:id):0;
    private static void InitializePlayerColors()
    {
        if(Disabled("COLORS"))return;
        var hookType=typeof(dc.libs.heaps.slib.Hook_HSprite);// M1 NAME (D-M1-05): the hook type by typeof
        var ev=HookHub.Event(hookType,nameof(dc.libs.heaps.slib.Hook_HSprite.draw));var invoke=ev.EventHandlerType.GetMethod("Invoke");// M1 TARGET: the event designator
        var parameters=invoke.GetParameters();var types=new Type[parameters.Length];
        for(int i=0;i<types.Length;i++)types[i]=parameters[i].ParameterType;
        if(types.Length!=3 || invoke.ReturnType!=typeof(void))throw new InvalidOperationException("Unexpected native sprite draw signature");
        var adapter=new DynamicMethod("CoopSyncPlayerTint",typeof(void),types,typeof(CoopSyncFixes),true);
        var il=adapter.GetILGenerator();var state=il.DeclareLocal(typeof(TintState));
        il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(BeforePlayerDraw),Flags));il.Emit(OpCodes.Stloc,state);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_0);il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldarg_2);il.Emit(OpCodes.Callvirt,types[0].GetMethod("Invoke"));
        il.BeginFinallyBlock();il.Emit(OpCodes.Ldarg_1);il.Emit(OpCodes.Ldloc,state);
        il.Emit(OpCodes.Call,typeof(CoopSyncFixes).GetMethod(nameof(AfterPlayerDraw),Flags));il.EndExceptionBlock();il.Emit(OpCodes.Ret);
        BodyDrawHook=adapter.CreateDelegate(ev.EventHandlerType);RuntimeHelpers.PrepareDelegate(BodyDrawHook);
        // Keep the adapter for the lobby check and the render fail-safe. A successful
        // Frame install can own the very first render without ever routing HSprite.draw.
        if(ModuleHost.Present(ModuleId.Frame) && PlayerTint.Current==PlayerTint.Mode.Waiting &&
           !string.IsNullOrEmpty(typeof(CoopSyncFixes).Assembly.Location))return;
        for(int attempt=0;attempt<2;attempt++)
        {
            try
            {
                NativeHookRoutes.Prepare();
                HookHub.AddEvent(ModuleId.SyncFixes,ev,BodyDrawHook,HookHub.Method(typeof(CoopSyncFixes),nameof(BeforePlayerDraw)));
                BodyDrawHookInstalled=true;
                return;
            }
            catch
            {
                HookHub.Remove(ModuleId.SyncFixes,ev,BodyDrawHook);
                if(attempt!=0)throw;
            }
        }
    }
    private static void RefreshPlayerColors()
    {
        var net=ModEntry._net;
        if(Disabled("COLORS") || net==null || !net.IsAlive){BodyTints=EmptyBodyTints;return;}

        // Game thread only. Re-read all live sprites, including after address reuse.
        // Slot order matters only for duplicate pointers, where the last id wins.
        var next=TintScratch;
        next.Clear();
        try {var body=dc.pr.Game.Class.ME?.hero?.spr;if(body!=null && net.id>=1 && net.id<=4)next[body.HashlinkPointer]=net.id;}catch { }
        for(int i=0;i<ModEntry.clients.Length;i++)
            try {var body=ModEntry.clients[i]?.spr;var id=ModEntry.clientIds[i];if(body!=null && id>=1 && id<=4)next[body.HashlinkPointer]=id;}catch { }

        // PlayerTint holds the published dictionary by reference during a render.
        // Never publish the scratch buffer or mutate an earlier snapshot.
        if(next.Count==0){BodyTints=EmptyBodyTints;return;}
        var current=BodyTints;
        if(current.Count==next.Count)
        {
            bool same=true;
            foreach(var pair in next)
                if(!current.TryGetValue(pair.Key,out var id) || id!=pair.Value){same=false;break;}
            if(same)return;
        }
        BodyTints=new Dictionary<IntPtr,int>(next);
    }
    private static TintState BeforePlayerDraw(HSprite sprite)
    {
        if(!BodyTints.TryGetValue(sprite.HashlinkPointer,out var id) || sprite.color==null)return default;
        var palette=PlayerPaletteId(id,TwoPlayerColors);if(palette==0)return default;
        var color=sprite.color;var saved=new TintState {Color=color,R=color.x,G=color.y,B=color.z};
        double r=1,g=1,b=1;
        switch(palette)
        {
            case 1:r=1;g=.68;b=.42;break;
            case 2:r=.38;g=.88;b=1;break;
            case 3:r=.84;g=.48;b=1;break;
            case 4:r=.48;g=1;b=.48;break;
        }
        color.x=saved.R*r;color.y=saved.G*g;color.z=saved.B*b;TintDraws[id]++;
        return saved;
    }
    private static void AfterPlayerDraw(HSprite sprite,TintState saved)
    {
        if(saved.Color==null)return;
        saved.Color.x=saved.R;saved.Color.y=saved.G;saved.Color.z=saved.B;
    }
}
