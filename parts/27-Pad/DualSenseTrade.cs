// Twin Cells. Copyright (c) 2026 Twin Cells contributors. MIT licence (see LICENSE).
using System;
using dc.en;
using dc.en.inter;
using dc.en.inter.npc;
using dc.tool;
using dc.ui;
using HaxeProxy.Runtime;
using TwinCells.Platform.Haptics;
using static DeadCellsMultiplayerMod.Interaction.InteractionSync;

internal sealed partial class DualSenseFeedback
{
    private Npc? _vendor;
    private HaxeObject? _panel;
    private float _vendorPan;
    private long _nextDeposit;
    private MotionSession? _drops;
    private int _deposit;

    internal void Visit(Npc vendor,Hero actor)
    {
        _vendor = null;
        if (Candidate(actor,CatalogueCue.Forge) == null || !Same(vendor._level,_level)) return;
        _vendor = vendor;
    }

    internal bool Visiting(Npc? vendor) => Same(_vendor,vendor) && !InRemoteHapticAction;
    internal void BindPanel(Npc? vendor,HaxeObject panel)
    {
        if (!Visiting(vendor) || _hero == null || !LocalFeedbackActor(_hero)) return;
        ClosePanel(_panel);
        _panel = panel;
        _vendorPan = SourcePan(vendor);
        _vendor = null;
    }

    internal void ClosePanel(HaxeObject? panel)
    {
        if (panel != null && !Same(_panel,panel)) return;
        _panel = null;
        _drops?.EndVoice(CatalogueCue.Invest,_deposit);
        _drops = null;
        _nextDeposit = 0;
    }

    internal Hero? Customer(HaxeObject panel) => Same(_panel,panel) && _hero != null && !InRemoteHapticAction &&
        LocalFeedbackActor(_hero) ? _hero : null;

    internal void Deposit(CollectorPanel panel,int paid)
    {
        if (paid <= 0 || !Same(panel,_panel) || SoundOwner is not { } m || m.Now < _nextDeposit ||
            !Current(m,m.Epoch,CatalogueCue.Invest)) return;
        _drops = m;
        _deposit = m.BeginVoice(CatalogueCue.Invest,m.Epoch,pan:_vendorPan,credits:Math.Min(3,paid));
        _nextDeposit = m.Now+180;
    }

    internal void Improved(HaxeObject panel,Hero hero)
    {
        if (Same(panel,_panel) && Same(hero,_hero) && _output?.ActionCandidate(CatalogueCue.Forge) is { } m &&
            Current(m,m.Epoch,CatalogueCue.Forge))
            m.Action(CatalogueCue.Forge,_vendorPan,1);
    }

    internal int Price(ShopBooth shop,Hero by)
    {
        if (SoundOwner == null || Candidate(by,CatalogueCue.Purchase) == null ||
            !Same(shop._level,_level) || shop.price <= 0 || shop.item == null) return 0;
        _wallet ??= _pickupGame?.data;
        return _wallet?.money ?? 0;
    }

    internal void Bought(ShopBooth shop,int before)
    {
        if (_wallet != null && _wallet.money < before && shop.item == null && SoundOwner is { } m &&
            Current(m,m.Epoch,CatalogueCue.Purchase))
            m.Action(CatalogueCue.Purchase,SourcePan(shop),1);
    }
}

internal static partial class DualSenseHooks
{
    [ThreadStatic] private static Npc? s_vendor;
    [ThreadStatic] private static Investment s_investment;
    private struct Investment
    {
        internal ForgeLegendary? Panel;
        internal ItemMetaManager? Book;
        internal int Level;
        internal double Ratio;
        internal bool Raised;
    }

    private static void BeforeCollector(Hook_CollectorPanelNpc.orig_onActivate orig,CollectorPanelNpc npc,Hero hero,bool lp)
    {
        var before = s_vendor;
        s_vendor = npc;
        try
        {
            try { Active?.Visit(npc,hero); } catch (Exception e) { Active?.Fault(e); }
            orig(npc,hero,lp);
        }
        finally { s_vendor = before; }
    }

    private static void BeforeSmith(Hook_Blacksmith.orig_onActivate orig,Blacksmith npc,Hero hero,bool lp)
    {
        try { Active?.Visit(npc,hero); } catch (Exception e) { Active?.Fault(e); }
        orig(npc,hero,lp);
    }
    private static void BeforeSmallSmith(Hook_SmallBlacksmith.orig_onActivate orig,SmallBlacksmith npc,Hero hero,bool lp)
    {
        try { Active?.Visit(npc,hero); } catch (Exception e) { Active?.Fault(e); }
        orig(npc,hero,lp);
    }

    // MeetBlacksmith can defer openUI until after the activation returns.
    private static void OpenForge(Hook_Blacksmith.orig_openUI orig,Blacksmith npc)
    {
        var before=s_vendor;
        s_vendor=npc;
        try { orig(npc); } finally { s_vendor=before; }
    }
    private static void OpenSmith(Hook_SmallBlacksmith.orig_openUI orig,SmallBlacksmith npc,Ref<bool> unlocked)
    {
        var before=s_vendor;
        s_vendor=npc;
        try { orig(npc,unlocked); } finally { s_vendor=before; }
    }
    private static void BindCollector(Hook__CollectorPanel.orig___constructor__ orig,CollectorPanel panel,CollectorPanelNpc npc)
    {
        orig(panel,npc);
        try { if (DualSenseFeedback.Same(s_vendor,npc)) Active?.BindPanel(npc,panel); }
        catch (Exception e) { Active?.Fault(e); }
    }
    private static void BindLegendary(Hook__ForgeLegendary.orig___constructor__ orig,ForgeLegendary panel)
    {
        orig(panel);
        try { if (s_vendor is Blacksmith) Active?.BindPanel(s_vendor,panel); } catch (Exception e) { Active?.Fault(e); }
    }
    private static void BindSmith(Hook__ForgeUnderground.orig___constructor__ orig,ForgeUnderground panel)
    {
        orig(panel);
        try { if (s_vendor is SmallBlacksmith) Active?.BindPanel(s_vendor,panel); } catch (Exception e) { Active?.Fault(e); }
    }
    private static void CloseCollector(Hook_CollectorPanel.orig_onDispose orig,CollectorPanel panel)
    {
        try { Active?.ClosePanel(panel); } catch (Exception e) { Active?.Fault(e); }
        orig(panel);
    }
    private static void CloseLegendary(Hook_ForgeLegendary.orig_onDispose orig,ForgeLegendary panel)
    {
        try { Active?.ClosePanel(panel); } catch (Exception e) { Active?.Fault(e); }
        orig(panel);
    }
    private static void CloseSmith(Hook_ForgeUnderground.orig_onDispose orig,ForgeUnderground panel)
    {
        try { Active?.ClosePanel(panel); } catch (Exception e) { Active?.Fault(e); }
        orig(panel);
    }

    private static int Invest(Hook_CollectorPanel.orig_tryInvest orig,CollectorPanel panel)
    {
        var f=Active;
        Hero? hero=null;
        int cells=0;
        try { hero=f?.Customer(panel); if (hero!=null) cells=hero.cells; } catch(Exception e) { f?.Fault(e); }
        int result=orig(panel);
        if (hero!=null && result is 1 or 2)
            try { f!.Deposit(panel,cells-hero.cells); } catch(Exception e) { f!.Fault(e); }
        return result;
    }

    private static bool Forge(Hook_ForgeLegendary.orig_onTryToInvest orig,ForgeLegendary panel,int level)
    {
        var outer=s_investment;
        s_investment=default;
        var f=Active;
        Hero? hero=null;
        int cells=0;
        try
        {
            try
            {
                hero=f?.Customer(panel);
                if (hero!=null)
                {
                    cells=hero.cells;
                    s_investment=new(){ Panel=panel,Level=level };
                }
            }
            catch(Exception e) { f?.Fault(e); }
            bool result=orig(panel,level);
            if (result && hero!=null && s_investment.Raised)
                try { if (hero.cells < cells) f!.Improved(panel,hero); } catch(Exception e) { f!.Fault(e); }
            return result;
        }
        finally { s_investment=outer; }
    }
    private static double AfterRatio(Hook_ItemMetaManager.orig_f_getIngameLootRatio orig,ItemMetaManager book,int level)
    {
        double value=orig(book,level);
        ref var offer=ref s_investment;
        if (offer.Panel==null || level!=offer.Level) return value;
        if (offer.Book==null) { offer.Book=book;offer.Ratio=value; }
        else if (DualSenseFeedback.Same(offer.Book,book)) offer.Raised=value>offer.Ratio;
        return value;
    }

    // On the pinned positive-bonus branch the first addAffix on this exact
    // item is QualityUp. The zero-bonus branch only rerolls affixes.
    [ThreadStatic] private static Refinement s_refine;
    private struct Refinement
    {
        internal InventItem? Item;
        internal Hero? Hero;
        internal bool First, Raised, Equipped;
    }
    private static void Reforge(Hook_ForgeUnderground.orig_reforge orig,ForgeUnderground panel,InventItem item,int? bonus)
    {
        var outer=s_refine;
        s_refine=default;
        var f=Active;
        try
        {
            try
            {
                if (bonus>0 && f?.Customer(panel) is { } hero)
                    s_refine=new(){ Item=item,Hero=hero,First=true };
            }
            catch(Exception e) { f?.Fault(e); }
            orig(panel,item,bonus);
            if (s_refine.Equipped)
                try { f!.Improved(panel,s_refine.Hero!); } catch(Exception e) { f!.Fault(e); }
        }
        finally { s_refine=outer; }
    }

    private static InventItem AfterQuality(Hook_InventItem.orig_addAffix orig,InventItem item,dc.String k,Ref<bool> ignore)
    {
        if (!s_refine.First || !DualSenseFeedback.Same(s_refine.Item,item)) return orig(item,k,ignore);
        s_refine.First=false;
        int count=-1;
        try { count=item.affixes.length; } catch(Exception e) { Active?.Fault(e); }
        var result=orig(item,k,ignore);
        try { s_refine.Raised=count>=0 && item.affixes.length>count; } catch(Exception e) { Active?.Fault(e); }
        return result;
    }
    private static void AfterEquipment(Hook_Hero.orig_onEquipedItemsChange orig,Hero hero,Ref<bool> hud,Ref<bool> init,Ref<bool> transform)
    {
        orig(hero,hud,init,transform);
        Active?.ForgetShieldSound();
        if (s_refine.Raised && DualSenseFeedback.Same(s_refine.Hero,hero)) s_refine.Equipped=true;
    }

    private static void Purchase(Hook_ShopBooth.orig_buy orig,ShopBooth shop,Hero hero,Ref<bool> fx)
    {
        var f=Active;
        int money=0;
        try { money=f?.Price(shop,hero) ?? 0; } catch(Exception e) { f?.Fault(e); }
        orig(shop,hero,fx);
        if (money>0)
            try { f!.Bought(shop,money); } catch(Exception e) { f!.Fault(e); }
    }
}
