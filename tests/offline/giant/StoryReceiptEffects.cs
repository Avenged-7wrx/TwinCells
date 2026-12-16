using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using dc.en.mob.boss;
using dc.tool;
using dc.achievements;
using dc.pr;

public static partial class BossReplicaOwnerChecks
{
    static readonly dc.String wormHead = Blank<dc.String>(), turretHead = Blank<dc.String>();
    static readonly dc.User awardUser = Blank<dc.User>();
    static readonly ItemMetaManager awardItems = Blank<ItemMetaManager>();
    static readonly HashSet<dc.String> ownedHeads = new();
    static int headWrites, catRequests;

    static dc.String RewardString(string name) => name switch {
        "Bitter" => wormHead, "HordesZeroHood" => turretHead,
        _ => throw new Exception("Unexpected head " + name)
    };
    static dc.User AwardUser(dc.pr.Game game) => ReferenceEquals(game, ReviewGame) ? awardUser : throw new Exception("foreign game");
    static ItemMetaManager AwardItems(dc.User user) => ReferenceEquals(user, awardUser) ? awardItems : throw new Exception("foreign user");
    static bool HasHead(ItemMetaManager items, dc.String head) => ReferenceEquals(items, awardItems) && ownedHeads.Contains(head);
    static bool WriteHead(ItemMetaManager items, dc.String head)
    {
        Require(ReferenceEquals(items, awardItems), "foreign item metadata");
        headWrites++;
        return ownedHeads.Add(head);
    }

    // At the two HashLink closure call sites only their engine context is detached.
    // The DLL still selects the reward, performs the worm guard, and mutates its real ledgers.
    static HaxeProxy.Runtime.HlFunc<bool,dc.String> HeadFunction(dc.tool._HeadCheckHelper _) => null!;
    static HaxeProxy.Runtime.HlAction<EAchievement,HaxeProxy.Runtime.Ref<bool>> CatFunction(dc._Achievements _) => null!;
    static EAchievement.FEAT_CAT_KILL_DEATH CatFeat() => Blank<EAchievement.FEAT_CAT_KILL_DEATH>();
    static void NativeCatRequest(HaxeProxy.Runtime.HlAction<EAchievement,HaxeProxy.Runtime.Ref<bool>> _, EAchievement feat, HaxeProxy.Runtime.Ref<bool> display)
    {
        Require(feat is EAchievement.FEAT_CAT_KILL_DEATH, "wrong native achievement");
        catRequests++;
    }
    static bool NativeHeadRequest(HaxeProxy.Runtime.HlFunc<bool,dc.String> _, dc.String head)
    {
        // Execute #10391 on its detached Game.user.itemMeta. The native unlock
        // must read the flag and pass its original item name to unlockItem.
        var r = new object?[6];
        r[0] = head;
        var ops = LighthouseOps(10391).ToArray();
        for (int pc = 0; pc < ops.Length; pc++) {
            var (_, op, a) = ops[pc];
            int d = a[0];
            switch (op) {
                case "Call1" when a[1] == 25400: r[d] = HasHead(awardItems, (dc.String)r[a[2]]!); break;
                case "JFalse": if (!(bool)r[d]!) pc += a[1]; break;
                case "Bool": r[d] = a[1] != 0; break;
                case "Ret": return (bool)r[d]!;
                case "GetGlobal" when a[1] == 429: r[d] = ReviewGame; break;
                case "Field" when a[2] == 5: r[d] = ReviewGame; break;
                case "JNotNull": if (r[d] != null) pc += a[1]; break;
                case "Null": r[d] = null; break;
                case "JAlways": pc += d; break;
                case "NullCheck": Require(r[d] != null, "missing native head context"); break;
                case "Field" when a[2] == 17: r[d] = AwardUser((dc.pr.Game)r[a[1]]!); break;
                case "Field" when a[2] == 8: r[d] = AwardItems((dc.User)r[a[1]]!); break;
                case "Call2" when a[1] == 5547: r[d] = WriteHead((ItemMetaManager)r[a[2]]!, (dc.String)r[a[3]]!); break;
                default: throw new Exception("unexpected native head instruction " + pc + " " + op);
            }
        }
        throw new Exception("native head function did not return");
    }

    public static IEnumerable<CodeInstruction> ReceiptEngineAccess(IEnumerable<CodeInstruction> body)
    {
        foreach (var ins in DetachWorldGlobals(body)) {
            if (ins.operand is MethodInfo m) {
                if (m.Name == "get_Class" && (m.DeclaringType == typeof(dc.Achievements) || m.DeclaringType == typeof(HeadCheckHelper))) {
                    ins.opcode = OpCodes.Ldnull;
                    ins.operand = null;
                } else {
                    string? replacement = m.Name switch {
                        "get_setAchievement" => nameof(CatFunction), "get_unlockHead" => nameof(HeadFunction),
                        "Invoke" when m.DeclaringType == typeof(HaxeProxy.Runtime.HlAction<EAchievement,HaxeProxy.Runtime.Ref<bool>>) => nameof(NativeCatRequest),
                        "Invoke" when m.DeclaringType == typeof(HaxeProxy.Runtime.HlFunc<bool,dc.String>) => nameof(NativeHeadRequest),
                        "AsHaxeString" => nameof(RewardString), "get_user" => nameof(AwardUser), "get_itemMeta" => nameof(AwardItems),
                        "hasUnlockedItem" => nameof(HasHead), "unlockItem" => nameof(WriteHead), _ => null
                    };
                    if (replacement != null) { ins.opcode = OpCodes.Call; ins.operand = Method(typeof(BossReplicaOwnerChecks), replacement); }
                }
            } else if (ins.opcode == OpCodes.Newobj && ins.operand is ConstructorInfo ctor && ctor.DeclaringType == typeof(EAchievement.FEAT_CAT_KILL_DEATH)) {
                ins.opcode = OpCodes.Call;
                ins.operand = Method(typeof(BossReplicaOwnerChecks), nameof(CatFeat));
            }
            yield return ins;
        }
    }

    public static void RewardEndpoints()
    {
        SetUpValidatedReview();
        AddWorldHooks();
        WireTrafficHooks();
        AwardHooks();
        Hooks.Patch(Method(Sync, "GrantStoryReward"), transpiler: new HarmonyMethod(typeof(BossReplicaOwnerChecks), nameof(ReceiptEngineAccess)));
        int id = 8800;
        foreach (var (type, marker) in Earned) {
            var packet = HostStory(type, ++id, marker);
            foreach (bool toggleBefore in new[] { false, true }) {
                BeginMode("existing client");
                PhysicalHandshake();
                SetMenu(false);
                var boss = MakeReceiptRoom(type);
                level.game = ReviewGame;
                reviewAwardList = new dc.hl.types.ArrayObj();
                ReviewGame.endGameAchievements = reviewAwardList;
                reviewAwardValues = new object?[8];
                catRequests = headWrites = 0;
                ownedHeads.Clear();
                string run = Guid.NewGuid().ToString("N");
                PhysicalReceive(packet.Live, run);
                string wire = EncodeHostDeath(id, packet.Row.Type, marker);
                IngestDeath(wire);
                if (toggleBefore) { SetMenu(true); SetMenu(false); }
                RunFrames(180);
                int Count() => marker switch {
                    'C' => catRequests, 'V' => reviewAwardValues.Count(x => x is EAchievement.FEAT_VKILLER_KILL_DOOKU),
                    _ => ownedHeads.Contains(marker == 'W' ? wormHead : turretHead) ? headWrites : 0
                };
                int immediate = Count();
                IngestDeath(wire);
                RunFrames(2);
                PhysicalReceive(packet.Dead, run);
                Console.WriteLine($"REWARD-ENDPOINT marker={marker} toggleBefore={toggleBefore} live={immediate} afterDuplicateAndSnapshot={Count()} storedHeads={ownedHeads.Count} nativeCatRequests={catRequests} storedFeats={reviewAwardList.length} localHp={boss.life}");
                Require(immediate == 1 && Count() == 1 && boss.life > 0, "missing or repeated native story effect");
            }
        }
    }
}
