
using ModCore.Events.Interfaces.Game;
using ModCore.Events.Interfaces.Game.Hero;
using ModCore.Mods;
using System.Diagnostics;
using System.Threading;
using TwinCells.Diagnostics;
using System.Runtime.CompilerServices;
using dc.en;
using dc.en.inter;
using dc.pr;
using dc.level;
using dc.hl.types;
using dc;
using dc.libs.heaps.slib;
using Rand = dc.libs.Rand;
using dc.ui.hud;
using dc.h2d;
using dc.shader;
using Hashlink.Virtuals;
using dc.tool;
using dc.tool.mainSkills;
using HaxeProxy.Runtime;
using dc.cine;
using dc.cine.coll;
using dc.cine.dlcp;
using dc.cine.kf;
using dc.cine.queen;
using CineHookInitialize;

using DeadCellsMultiplayerMod.Ghost.GhostBase;
using ModCore.Events;
using DeadCellsMultiplayerMod.Mobs.MobsSynchronization;
using DeadCellsMultiplayerMod.Interface.ModuleInitializing;
using DeadCellsMultiplayerMod.MultiplayerModUI.Minimap;
using DeadCellsMultiplayerMod.MultiplayerModUI.lifeUI;
using DeadCellsMultiplayerMod.MultiplayerModUI.LevelExit;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using DeadCellsMultiplayerMod.Tools.ModLang;
using DeadCellsMultiplayerMod.Tools;
using DeadCellsMultiplayerMod.KingHead;
using DeadCellsMultiplayerMod.Mobs.Levelinit;
using dc.en.inter.door;
using DeadCellsMultiplayerMod.Interaction;
using DeadCellsMultiplayerMod.UI;
using DeadCellsMultiplayerMod.AdvancedCoop;


namespace DeadCellsMultiplayerMod
{
    public partial class ModEntry(ModInfo info) : ModBase(info),
        IOnGameEndInit,
        IOnHeroInit,
        IOnHeroUpdate,
        IOnFrameUpdate,
        IOnAfterLoadingCDB,
        IOnAdvancedModuleInitializing
    {
        public static ModEntry? Instance { get; private set; }
        private bool _ready;
        private static bool s_hooksInstalled;
        private static IDisposable? s_steamOverlayJoinCallback;
        private static IDisposable? s_steamRichPresenceJoinCallback;
        private static bool s_steamOverlayCallbackPending;
        private static Timer? s_steamCallbackPumpTimer;
        private static int s_steamOverlayCallbackRetryCount;
        private static bool s_steamApiReady;
        private static volatile bool s_steamUnavailable;

        /// <summary>
        /// False only once we have POSITIVE evidence Steam cannot work here (native load failure,
        /// callback registration throwing, or repeated init failures) — e.g. no Steam client
        /// running, or a non-Steam install of the game. Optimistic before that so a working Steam
        /// setup is never downgraded just because init has not completed yet. When false, the
        /// menu uses the direct IP/LAN transport instead of the Steam lobby path.
        /// </summary>
        internal static bool IsSteamAvailable => !s_steamUnavailable;

        internal static void MarkSteamUnavailable(string reason)
        {
            if (s_steamUnavailable)
                return;

            s_steamUnavailable = true;
            Instance?.Logger.Information(
                "[NetMod][Steam] Steam features disabled ({Reason}). Direct IP/LAN hosting stays fully available.",
                reason);
        }
        private static string s_lastSteamLaunchCommand = string.Empty;
        private static string s_lastSteamLaunchConnectLobbyParam = string.Empty;
        private static ulong s_lastOverlayJoinLobbyId;
        private static long s_lastOverlayJoinTicks;
        private static long s_nextSteamLaunchPollTicks;
        private const int SteamOverlayCallbackMaxRetries = 600;
        private const int SteamOverlayLaunchPollIntervalMs = 500;
        private const int SteamOverlayJoinDedupMs = 3000;
        private NetRole _netRole = NetRole.None;
        public static NetNode? _net;

        public dc.pr.Game? game;

        // Main-thread-only per-slot projection of remote players for the in-world GhostKing
        // pipeline. Slot index is derived from remote id via TryGetClientIndex (compact 0..n-1
        // range, stable within a session). Compare with NetNode._remotes: that structure is the
        // network-layer RECEIVE buffer (id-keyed, network-thread-written under _sync, session
        // lifetime, feeds forwarding / late-join / snapshot building), whereas these arrays hold
        // the APPLIED render state (normalized skin/head, diffed labels/pos/anim/fx, recreatable
        // GhostKing/Kinghead objects). Same logical players, different projections + lifetimes;
        // keep-both is intentional (see comment on NetNode._remotes).
        public static GhostKing[] clients = new GhostKing[NetNode.MaxClientSlots];
        public static Kinghead?[] clientHeads = new Kinghead?[NetNode.MaxClientSlots];
        public static string?[] clientLabels = new string?[NetNode.MaxClientSlots];
        public static int[] clientIds = new int[NetNode.MaxClientSlots];
        public static string?[] clientSkins = new string?[NetNode.MaxClientSlots];
        public static string?[] clientHeadSkins = new string?[NetNode.MaxClientSlots];
        private static bool[] pendingClientHeadRecreate = new bool[NetNode.MaxClientSlots];
        private static string?[] clientLastBodyAnims = new string?[NetNode.MaxClientSlots];
        private static int?[] clientLastBodyAnimQueues = new int?[NetNode.MaxClientSlots];
        private static bool?[] clientLastBodyAnimGs = new bool?[NetNode.MaxClientSlots];
        private static string?[] clientLastHeadAnims = new string?[NetNode.MaxClientSlots];
        private static int[] clientLastDirs = new int[NetNode.MaxClientSlots];
        private static bool[] clientLastDownedOffsets = new bool[NetNode.MaxClientSlots];
        private static bool[] clientHeadDirty = new bool[NetNode.MaxClientSlots];
        private static long[] clientNextHeadFxTick = new long[NetNode.MaxClientSlots];
        private static long[] clientNextHeadRecreateTick = new long[NetNode.MaxClientSlots];
        public static Hero me = null!;
        public static GhostHero _ghost = null!;
        private Hero? _ghostOwnerHero;
        private dc.pr.Game? _ghostOwnerGame;
        private NetNode? _ghostBootstrapNet;

        private Hero? _debugPerkAppliedHero;
        private string _debugPerkAppliedId = string.Empty;
        private long _nextDebugPerkApplyTick;
        private ItemMetaManager? _debugExplorerRuneInjectedMeta;
        private bool _debugExplorerRuneInjectedByDebug;
        private const string ExplorerRunePermanentItemId = "ExploKey";
        /// <summary>Last successful minimap reveal signature (level + branch); cleared on level/wakeup.</summary>
        private string _debugExplorerRevealAppliedSignature = string.Empty;
        private long _nextDebugExplorerRevealRetryTick;
        private int _debugExplorerRevealAllCount;
        private const int MaxDebugExplorerRevealAllCalls = 3;

        private string? _lastAnimSent;
        private int? _lastAnimQueueSent;
        private bool? _lastAnimGSent;
        private bool _visualSyncFailureLogged;
        private long _suppressHeroAnimUntilTicks;
        /// <summary>
        /// Flint/powered-feedback weapons intentionally skip remote Weapon runtime construction.
        /// During this short window their safe vanilla body animation is allowed through ANIM so
        /// peers still see the swing without instantiating the crash-prone detached controller.
        /// </summary>
        private long _visualOnlyWeaponAnimUntilTicks;
        private string? _lastSentHeroSkin;
        private string? _lastSentHeroHeadSkin;

        public static MiniMap miniMap = null!;

        public static bool kingInitialized = false;

        public string levelId = string.Empty;
        // _LevelStruct.get is invoked from inside LevelGen.generateGraph. Some game builds leave
        // RoomNode.@struct null on the returned root even though the actual LevelStruct exists and
        // was populated by the generator. Keep the live struct reference from the nested hook so
        // host graph capture never silently disappears on those builds.
        private LevelStruct? _levelStructForGraphSync;
        private string _levelStructForGraphSyncLevelId = string.Empty;

        public static int remotePlayerId = -1;

        public string remoteSkin = string.Empty;
        public string remoteHeadSkin = string.Empty;

        public static ArrayDyn customHeads = null!;

        public InventItem inventItem = null!;
        private bool _inventorySyncGuard;
        private bool _localFakeDead;
        private bool _localDeathConversionInProgress;
        private bool _localExitPenaltyApplied;
        private long _localFakeDeadStartedTicks;
        private DeadBase? _localDeadCine;
        private double _localDownedX;
        private double _localDownedY;
        private double _localHeldX;
        private double _localHeldY;
        private string _localDownedLevelId = string.Empty;
        private long _nextReviveAttemptTicks;
        private long _nextDownedStateSendTicks;
        private (int Id, bool Down, double X, double Y, string? Level, double? HeadX, double? HeadY, string? Animation) _lastDownedReport;
        private long _postReviveLockUntilTicks;
        private double _postReviveLockX;
        private double _postReviveLockY;
        private int _reviveHoldTargetId;
        private long _reviveHoldStartedTicks;
        private const double ReviveUseDistancePx = 48.0;
        private const double ReviveAttemptCooldownSeconds = 0.2;
        internal const double ReviveHoldSeconds = 0.7;
        private const double ReviveHomunculusBodyMaxDistancePx = 64.0;
        private const double ReviveRemotePositionValidationPx = 96.0;
        private const double RemoteDownedStateStaleSeconds = 6.0;
        private const double DownedStateResendSeconds = 0.4;
        private const double DownedGhostBodyYOffsetPx = 40.0;
        private const double LocalReviveBodyYOffsetPx = 0.5;
        private const double PostRevivePositionLockSeconds = 0.0;
        private const string ReviveHintText = "Hold to revive.";
        private string _lastDoorMarkerLevelId = string.Empty;
        private int _lastDoorMarkerToken = int.MinValue;
        private string _localLastDoorMarkerLevelId = string.Empty;
        private int _localLastDoorMarkerToken = int.MinValue;

        internal sealed class RemoteDownedState
        {
            // Network consumption copies the original receipt here; UpdatedAtTicks still drives normal pruning.
            internal long ReceivedAtTicks = Stopwatch.GetTimestamp();
            public int UserId;
            public double X;
            public double Y;
            public bool HasHeadPosition;
            public double HeadX;
            public double HeadY;
            public bool HasHeadAnim;
            public string HeadAnim = string.Empty;
            public string LevelId = string.Empty;
            public long UpdatedAtTicks;
        }

        private sealed class RemoteDoorMarkerState
        {
            public int MarkerToken;
            public string LevelId = string.Empty;
            public long UpdatedAtTicks;
        }

        private readonly Dictionary<int, RemoteDownedState> _remoteDowned = new();
        private readonly Dictionary<int, RemoteDownedCorpse> _remoteDownedCines = new();
        private readonly HashSet<int> _downedAnnouncements = new();
        private readonly Dictionary<int, RemoteDoorMarkerState> _remoteLastDoorMarkers = new();
        private readonly Dictionary<int, long> _pendingClientDisposeTicks = new();
        private const double ClientDisposeTransitionSeconds = 0.28;
        private const double GhostHeadDormantUpdateSeconds = 0.20;
        private const double GhostHeadRecreateRetrySeconds = 0.25;

        private static readonly HashSet<string> BossLevelIds = new(StringComparer.OrdinalIgnoreCase)
        {
            "BeholderPit", "Throne", "DeathArena", "DookuArena", "QueenArena", "Observatory",
            "SwampHeart", "CastleAlchemy", "Lighthouse", "LighthouseTop", "LighthouseBottom", "Giant",
            "DookuCastle", "RichterCastle", "BossRushZone", "Bridge", "TopClockTower", "GardenerStage"
        };

        internal static bool IsBossLevel(string? levelId)
        {
            if (string.IsNullOrWhiteSpace(levelId))
                return false;
            if (BossLevelIds.Contains(levelId))
                return true;

            // Do not make every boss/DLC update depend on a manually-maintained biome list. When
            // the current level contains a real boss Mob or one of the known boss-room triggers,
            // opt it into the same cinematic/downed protections. All Hashlink reads are contained.
            try
            {
                var level = me?._level;
                var currentLevelId = level?.map?.id?.ToString();
                if (level == null || !string.Equals(currentLevelId, levelId, StringComparison.OrdinalIgnoreCase))
                    return false;

                var entities = level.entities;
                if (entities != null)
                {
                    for (var i = 0; i < entities.length; i++)
                    {
                        if (entities.getDyn(i) is dc.en.Mob mob &&
                            global::DeadCellsMultiplayerMod.Mobs.Bosses.BossSyncHelpers.IsBossMob(mob))
                        {
                            return true;
                        }
                    }
                }

                var triggers = level.entitiesByClass?.get(HiddenTrigger.Class.__clid) as ArrayObj;
                if (triggers != null)
                {
                    for (var i = 0; i < triggers.length; i++)
                    {
                        if (triggers.getDyn(i) is not HiddenTrigger trigger)
                            continue;
                        var eventId = trigger.genericEventId?.ToString();
                        if (!string.IsNullOrWhiteSpace(eventId) && BossRoomGenericEventIds.Contains(eventId))
                            return true;
                    }
                }
            }
            catch
            {
            }

            return false;
        }

        /// <summary>Known boss-room genericEventIds from game's HiddenTrigger (set via marker.customId in level data).</summary>
        private static readonly HashSet<string> BossRoomGenericEventIds = new(StringComparer.Ordinal)
        {
            "roomDeath", "roomBeholder", "roomBerserk", "roomCollectorBoss", "roomDooku",
            "roomGardenerBoss", "roomGiant", "roomKingsHand", "roomQueen", "roomBehemoth",
            "roomMamaTick", "roomKingsHandAsKing"
        };

        private static bool IsBossRoomEventIdCandidate(string? eventId)
        {
            if (string.IsNullOrWhiteSpace(eventId))
                return false;
            if (BossRoomGenericEventIds.Contains(eventId))
                return true;

            // This broader fallback is used only while an actual recognized boss intro is active,
            // or after receiving that exact event id from the peer. It does not turn arbitrary
            // reward/story triggers into boss cinematics.
            return eventId.StartsWith("room", StringComparison.OrdinalIgnoreCase);
        }
        private static readonly HashSet<string> BossDeathCineTypeNames = new(StringComparer.Ordinal)
        {
            "BeholderDeath", "GiantDeath", "GiantDeath4", "KillKingCinem", "KillQueenCinem",
            "QueenDefeated", "KillDookuBeastCinem", "RichterDeath",
            "EndCollectorPreSmash", "SmashCinem", "EndCollectorPostSmash", "EndCollectorPostSmashKS"
        };
        // Mid-fight transformations, NOT room intros. They get the sync quarantine and the
        // control-unlock watchdog like intros, but must NEVER be network-replayed with a hero
        // position snap: FakeKillDooku replay teleported the second player over the changing
        // DookuBeastArena with no ground clamp - instant fall-off deaths and arena-state split.
        private static readonly HashSet<string> BossPhaseTransitionCineTypeNames = new(StringComparer.Ordinal)
        {
            "FakeKillDooku",
            "FakeHeroDeath" // the Queen revives the player of this screen (QueenRevival)
        };

        // Dracula's twelve arena scenes share a base class instead, see IsBossIntroCinematic.
        private static readonly HashSet<string> BossIntroCineTypeNames = new(StringComparer.Ordinal)
        {
            "EnterRoomBoss", "EnterRoomDeathBoss", "EnterRoomGardenerBoss", "EnterRoomQueenBoss",
            "EnterThroneRoom", "EnterThroneBossRush", "EnterThroneRoomAsKing", "EnterGiantRoom",
            "EnterModifiedGiantRoom", "EnterDualBehemoth", "StartCollectorFight", "StartCollectorFightAlt",
            "MeetCollectorEnd"
        };
        private string? _lastBossCineSentLevelId;
        private long _lastBossCineSentTick;
        private const double BossCineSendCooldownSeconds = 2.0;
        private readonly Dictionary<string, (long Expiry, string Level, string? Event, double? X, double? Y,
            int? Dir, double? FinalX, double? FinalY, int? FinalDir)> _pendingBossCineApplyByLevel = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _suppressBossCineEchoByLevel = new(StringComparer.OrdinalIgnoreCase);
        // Legacy boss presentation completion is level-scoped. Boss Rush explicitly clears this
        // marker when a fresh native room trigger starts the next encounter.
        private readonly HashSet<string> _completedBossCineLevels = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _appliedBossHeroTeleportLevels = new(StringComparer.OrdinalIgnoreCase);
        private const double BossCineApplyPendingTtlSeconds = 20.0;
        private const double BossCineEchoSuppressSeconds = 12.0;
        private const double BossHeroTeleportYOffsetPx = 20.0;
        private const double BossHeroTeleportEchoSuppressSeconds = 1.5;
        private int _suppressBossCineSendDepth;
        private long _suppressBossTriggerNetSendUntilTick;


        void IOnAfterLoadingCDB.OnAfterLoadingCDB(dc._Data_ cdb)
        {
            customHeads = cdb.customHead.all;
        }


        internal static void SetRemoteSkin(string? skin)
        {
            var instance = Instance;
            if (instance == null)
                return;

            instance.remoteSkin = string.IsNullOrWhiteSpace(skin)
                ? "PrisonerDefault"
                : skin.Replace("|", "/").Trim();
        }

        internal static void SetRemoteHeadSkin(string? skin)
        {
            var instance = Instance;
            if (instance == null)
                return;

            instance.remoteHeadSkin = NormalizeSkin(skin, "BaseFlame");
        }

        public static string GetClientLabel(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= clientLabels.Length)
                return string.Empty;

            return clientLabels[slotIndex] ?? string.Empty;
        }


        internal static GhostKing? GetPrimaryClient()
        {
            for (int i = 0; i < clients.Length; i++)
            {
                var client = clients[i];
                if (client != null && clientIds[i] > 0)
                    return client;
            }

            return clients.Length > 0 ? clients[0] : null;
        }

        internal static void ResetClientSlots()
        {
            for (int i = 0; i < clients.Length; i++)
            {
                var head = clientHeads[i];
                if (head != null)
                {
                    head.dispose();
                    clientHeads[i] = null;
                }
                clients[i] = null!;
                clientLabels[i] = null;
                clientIds[i] = 0;
                clientSkins[i] = null;
                clientHeadSkins[i] = null;
                pendingClientHeadRecreate[i] = false;
                clientLastBodyAnims[i] = null;
                clientLastBodyAnimQueues[i] = null;
                clientLastBodyAnimGs[i] = null;
                clientLastHeadAnims[i] = null;
                clientLastDirs[i] = 0;
                clientLastDownedOffsets[i] = false;
                rLastX[i] = 0;
                rLastY[i] = 0;
                ResetGhostHeadRuntimeState(i);
            }
        }

        private static string BuildRemoteLabel(int remoteId, string? username)
        {
            var clean = string.IsNullOrWhiteSpace(username) ? "Guest" : username.Trim();
            return clean;
        }


        public void OnGameEndInit()
        {
            if (TwinCells.Startup.StartupGate.Blocked)
                return; // Twin Cells is off (legacy guard / verifier): no Steam init, no lobby join, _ready stays false.
            if (Interlocked.Exchange(ref s_menuExitWarmupQueued, 1) == 0)
                _ = Task.Run(NetNode.WarmMenuExit);
            _ready = true;
            LobbySession.SetRole(NetRole.None);
            s_steamOverlayCallbackPending = true;
            s_steamOverlayCallbackRetryCount = 0;
            _debugPerkAppliedHero = null;
            _debugPerkAppliedId = string.Empty;
            _nextDebugPerkApplyTick = 0;
            _debugExplorerRuneInjectedMeta = null;
            _debugExplorerRuneInjectedByDebug = false;
            _debugExplorerRevealAppliedSignature = string.Empty;
            _nextDebugExplorerRevealRetryTick = 0;
            _debugExplorerRevealAllCount = 0;
            TryEnsureSteamApiInitialized("OnGameEndInit", logFailure: true);
            TryParseConnectLobbyFromCommandLine();
        }
        public override void Initialize()
        {
            Instance = this;

            // Twin Cells (M0b): legacy guard and environment verifier before any hook, module or event receiver. On
            // failure only the title-screen notice hook is installed (TwinCells.Startup.StartupGate).
            if (!TwinCells.Startup.StartupGate.Run(Logger))
                return;
            TwinCells.Platform.ModuleHost.Install(this); // Twin Cells M1 (D-M1-01): the 30 modules, before the legacy modules
            EventSystem.AddReceiver(EarlyDrain.Instance);
            if (TwinCells.Platform.SwitchTable.SendCoalesce.Enabled)
            {
                EventSystem.AddReceiver(NetNode.FrameSender.Instance);
                NetNode.FrameSender.Activate();
            }
            RecoveryCounters.WarmUp();
            if (s_traceLevelLoads) CoopDiagTimers.CaptureModTime(0);
            EnsureSteamProcessExitHook(); // TCP-only sessions also own a pair store and transport.

            InitializeOptionalModule(
                DebugModuleId.MultiplayerModLang,
                "MultiplayerModLang",
                () => _ = new MultiplayerModLang(this));
            InitializeOptionalModule(
                DebugModuleId.CineHooks,
                "CineHooks",
                () => _ = new CineHooks());
            InitializeOptionalModule(
                DebugModuleId.MultiplayerUI,
                "MultiplayerUI",
                () => _ = new MultiplayerUI(this, 0));

            _ = new SettingsUI(this);

            InitializeOptionalModule(
                DebugModuleId.LevelInit,
                "Levelinit",
                () => _ = new Levelinit(info));
            InitializeOptionalModule(
                DebugModuleId.MobsSynchronization,
                "MobsSynchronization",
                () => _ = new MobsSynchronization(this));
            InitializeOptionalModule(
                DebugModuleId.MinimapReveal,
                "Minimapreveal",
                () => _ = new Minimapreveal());
            InitializeOptionalModule(
                DebugModuleId.LevelExitSync,
                "LevelExitSync",
                () => _ = new LevelExitSync(this));
            InitializeOptionalModule(
                DebugModuleId.InteractionSync,
                "InteractionSync",
                () => _ = new InteractionSync(this));
            InitializeOptionalModule(
                DebugModuleId.ConnectionUI,
                "ConnectionUI",
                () => ConnectionUI.Initialize(this));

            _ = new CoopAdvancedHardening(this);

            LobbySession.Initialize(Logger);
            s_steamOverlayCallbackPending = true;
            s_steamOverlayCallbackRetryCount = 0;
            EventSystem.BroadcastEvent<IOnAdvancedModuleInitializing, ModEntry>(this);

            void InitializeOptionalModule(DebugModuleId moduleId, string moduleName, Action init)
            {
                var isEnabled = !MultiplayerSettingsStorage.IsDebugSectionEnabled ||
                                MultiplayerSettingsStorage.IsModuleEnabled(moduleId);
                if (isEnabled)
                {
                    init();
                    return;
                }

                Logger.Information("[NetMod][Debug] Module disabled by settings: {Module}", moduleName);
            }
        }

        void IOnAdvancedModuleInitializing.OnAdvancedModuleInitializing(ModEntry entry)
        {
            if (s_hooksInstalled)
                return;

            s_hooksInstalled = true;
            GameDataSync.ConfigureLogger(entry.Logger);
            entry.Logger.Information("\x1b[32m[[ModEntry] Initializing ModEntry...]\x1b[0m ");
            entry.Logger.Information("[NetMod] Source build: {SourceBuild}", BuildInfo.SourceMarker);
            entry.Logger.Information(
                "[NetMod][Protocol] version={ProtocolVersion} build={BuildVersion}",
                BuildInfo.NetworkProtocolVersion,
                BuildInfo.Version);
            entry.Logger.Information("[NetMod][FlintGuard] mode=local-vanilla-no-remote-runtime-preflight-powered-feedback-scan");
            entry.Logger.Information("[NetMod][BossCells] mode=working-v0.8.68-selector-reload-and-render-guard");
            entry.Logger.Information("[NetMod][BossRushLoad] mode=host-door-precommit-structured-seed-barrier");
            entry.Logger.Information("[NetMod][CurseGuard] mode=fake-death-revive-dive-safe");
            entry.Logger.Information("[NetMod][VanillaTransitions] mode=working-v0.8.68-typed-activateSubLevel-stack");
            entry.Logger.Information("[NetMod][Spectate] mode=automatic-while-downed-local-on-revive");
            entry.Logger.Information("[NetMod][ReviveAnchor] mode=confirmed-history-always-recover-no-levelmap");
            entry.Logger.Information("[NetMod][ElevatorSync] mode=v0.8.38-legacy-onstep-pulse-no-position-correction");
            entry.Logger.Information("[NetMod][DoorTransitionRollback] mode=working-v0.8.68-giant-door-and-return-teleporter-stack");
            entry.Logger.Information("[NetMod][RemoteWeaponReplay] mode=vanilla-native-with-transition-callback-retirement");
            entry.Logger.Information("[NetMod][Corpse] mode=vanilla-fall-fast-grounded-failsafe");
            entry.Logger.Information("[NetMod][MobTeleportSync] mode=safe-above-floor-landing");
            entry.Logger.Information("[NetMod][MobGrounding] mode=upward-only-safe-landing-jump-phase");
            entry.Logger.Information("[NetMod][MobSyncStack] mode=host-authoritative-vanilla-ai-transport-neutral-replica-keyframes");
            entry.Logger.Information("[NetMod][SteamCallbacks] mode=main-thread-only-no-timer");
            Hook_Game.init += Hook_gameinit;
            TwinCells.UI.WorldScenes.Install();
            Hook_GlowKey.applyGlowData += Hook_GlowKey_applyGlowData;
            Hook_Hero.wakeup += hook_hero_wakeup;
            Hook_Hero.onLevelChanged += hook_level_changed;
            Hook_Game.activateSubLevel += Hook_Game_activateSubLevel;
            Hook_Game.loadMainLevel += TwinCells.UI.WorldWindows.BeforeFloor;
            dc.ui.pause.Hook_DefaultPause.startSwapBackpack += TwinCells.UI.WorldWindows.SwapBackpack;
            Hook_Level.onActivation += Hook_Level_onActivation_SubLevelRenderGuard;
            Hook_Main.launchGame += LobbySession.OnMainLaunchGame;
            Hook_User.newGame += GameDataSync.user_hook_new_game;
            Hook_User.unserialize += Hook_User_unserialize;
            Hook_Game.onDispose += Hook_Game_onDispose;
            Hook__Save.save += Hook__Save_save;
            InstallLevelLoadProbeHooks();
            Hook_Main.onExit += TwinCells.Story.ManualStoryRuntime.OnExit;
            dc.steam.Hook__Api.shutdown += Hook__Api_shutdown;
            Hook_AnimManager.play += Hook_AnimManager_play;
            Hook_MiniMap.track += Hook_MiniMap_track;
            Hook__LevelStruct.get += Hook__LevelStruct_get;
            Hook_LevelGen.generateGraph += Hook_LevelGen_generateGraph;
            Hook_Boot.update += hook_boot_update;
            Hook_Game.pause += Hook_Game_pause;
            Hook_Hero.kill += Hook_Hero_kill;
            Hook_Hero.onTeleportation += Hook_Hero_onTeleportation;
            Hook_Hero.onDie += Hook_Hero_onDie;
            Hook_Hero.onDamage += Hook_Hero_onDamage;
            Hook_Hero.checkCursedWeaponHit += Hook_Hero_checkCursedWeaponHit;
            Hook_Hero.startDeathCine += Hook_Hero_startDeathCine;
            Hook_Hero.onHeroDie += Hook_Hero_onHeroDie;
            Hook_Hero.canBeHitBy += Hook_Hero_canBeHitBy;
            Hook_Game.hasCinematic += Hook_Game_hasCinematic;
            InstallRunClockHooks();
            Hook_ZDoor.onActivate += Hook_ZDoor_onActivate;
            Hook_BossRushDoor.initGfx += Hook_BossRushDoor_initGfx;
            Hook_Hero.applySkin += Hook_Hero_applySkin;
            Hook_HeroHead.initCustomHead += Hook_HeroHead_initCustomHead;
            Hook_DiveAttack.onStart += Hook_DiveAttack_onStart;
            Hook_DiveAttack.onOwnerLand += Hook_DiveAttack_onOwnerLand;
            Hook_HiddenTrigger.trigger += Hook_HiddenTrigger_trigger;
            Hook_Throne.onActivate += Hook_Throne_onActivate;
            Hook__HomunculusFountainExit.__constructor__ += Hook__HomunculusFountainExit__constructor__;
            Hook__LighthousePipeExit.__constructor__ += Hook__LighthousePipeExit__constructor__;
            Hook_Level.spawnEntitiesInAllRooms += Hook_Level_spawnEntitiesInAllRooms;
            Hook_Level.finalizeCreation += Hook_Level_finalizeCreation;
            Hook__HeroDeath.__constructor__ += Hook__HeroDeath__constructor__;
            Hook__HeroDeathBase.__constructor__ += Hook__HeroDeathBase__constructor__;
            Hook__HeroDeathContinue.__constructor__ += Hook__HeroDeathContinue__constructor__;
            Hook__HeroDeathRespawn.__constructor__ += Hook__HeroDeathRespawn__constructor__;
            Hook__HeroDeathDLCP.__constructor__ += Hook__HeroDeathDLCP__constructor__;
            Hook__BeholderDeath.__constructor__ += Hook__BeholderDeath__constructor__;
            Hook__GiantDeath.__constructor__ += Hook__GiantDeath__constructor__;
            Hook__GiantDeath4.__constructor__ += Hook__GiantDeath4__constructor__;
            Hook__KillKingCinem.__constructor__ += Hook__KillKingCinem__constructor__;
            Hook__KillQueenCinem.__constructor__ += Hook__KillQueenCinem__constructor__;
            Hook__QueenDefeated.__constructor__ += Hook__QueenDefeated__constructor__;
            Hook__KillDookuBeastCinem.__constructor__ += Hook__KillDookuBeastCinem__constructor__;
            Hook__FakeKillDooku.__constructor__ += Hook__FakeKillDooku__constructor__;
            Hook__RichterDeath.__constructor__ += Hook__RichterDeath__constructor__;
            Hook__EndCollectorPreSmash.__constructor__ += Hook__EndCollectorPreSmash__constructor__;
            Hook__SmashCinem.__constructor__ += Hook__SmashCinem__constructor__;
            Hook__EndCollectorPostSmash.__constructor__ += Hook__EndCollectorPostSmash__constructor__;
            Hook__EndCollectorPostSmashKS.__constructor__ += Hook__EndCollectorPostSmashKS__constructor__;
            Ghost.KingWeaponHooks.Install();
        }

        private static void Hook_GlowKey_applyGlowData(
            Hook_GlowKey.orig_applyGlowData orig,
            GlowKey self,
            int index,
            Hashlink.Virtuals.virtual_animationIntensity_animationScale_animationSpeed_animationTextureMask_inner_key_outer_power_ glowData)
        {
            // Custom head/body glow data can contain more entries than the shader has allocated.
            // Grow the count before the vanilla write instead of allowing an indexed native write
            // to address an unallocated color slot.
            if (index >= 0 && self.colorsCount__ <= index)
            {
                self.colorsCount__ = index + 1;
                self.constModified = true;
            }

            orig(self, index, glowData);
        }


        private void Hook_Hero_applySkin(Hook_Hero.orig_applySkin orig, Hero self, dc.String skinId)
        {
            orig(self, skinId);
            try
            {
                _ConnectionUI.RememberLocalHeroSkin(skinId?.ToString(), "applySkin");
                try
                {
                    var applyUser = dc.Main.Class.ME?.user ?? self?._level?.game?.user;
                    _ConnectionUI.RememberLocalHeroSkinFromUser(applyUser, "applySkin.user");
                }
                catch
                {
                }

                if (_netRole == NetRole.None)
                    return;

                var net = _net;
                if (net == null || !net.IsAlive || me == null || self == null || !ReferenceEquals(self, me))
                    return;

                // applySkin replaces the sprite, and the own nickname goes away with the old one.
                if (ReferenceEquals(_ghostOwnerHero, me))
                    try { _ghost?.SetLabel(me, LobbySession.Username); }
                    catch (Exception ex) { LogVisualSyncFailureOnce("nickname", ex); }

                var rawSkin = dc.Main.Class.ME?.user?.heroSkin?.ToString();
                if (string.IsNullOrWhiteSpace(rawSkin))
                    rawSkin = self.getSkinInfo()?.consoleCmdId?.ToString();

                var skin = NormalizeSkin(rawSkin, "PrisonerDefault");

                if (string.Equals(_lastSentHeroSkin, skin, StringComparison.Ordinal))
                    return;

                net.SendHeroSkin(skin);
                _lastSentHeroSkin = skin;
            }
            catch (Exception ex)
            {
                LogVisualSyncFailureOnce("hero skin", ex);
            }
        }

        private void Hook_HeroHead_initCustomHead(Hook_HeroHead.orig_initCustomHead orig, HeroHead self)
        {
            orig(self);
            try
            {
                if (_netRole == NetRole.None)
                    return;

                var net = _net;
                if (net == null || !net.IsAlive || me == null || self == null)
                    return;

                var localHead = me.heroHead;
                if (localHead == null || !ReferenceEquals(self, localHead))
                    return;

                var skin = NormalizeSkin(dc.Main.Class.ME?.user?.heroHeadSkin?.ToString(), "BaseFlame");
                if (string.Equals(_lastSentHeroHeadSkin, skin, StringComparison.Ordinal))
                    return;

                net.SendHeroHeadSkin(skin);
                _lastSentHeroHeadSkin = skin;
            }
            catch (Exception ex)
            {
                LogVisualSyncFailureOnce("hero head skin", ex);
            }
        }

        private void Hook_ZDoor_onActivate(Hook_ZDoor.orig_onActivate orig, ZDoor self, Hero lp, bool mob)
        {
            var localMultiplayerActivation =
                _netRole != NetRole.None &&
                _net != null &&
                _net.IsAlive &&
                me != null &&
                lp != null &&
                ReferenceEquals(lp, me);

            if (localMultiplayerActivation)
            {
                var doorKey = self == null
                    ? "unknown"
                    : string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{self.cx}:{self.cy}");
                // Keep the proven entry behavior: the strongly typed Game.activateSubLevel hook
                // owns the complete native transition window, including return-to-entrance paths.
                CheckRemoteKingRenderSafety($"zdoor-entry-preflight:{doorKey}");
            }

            orig(self, lp, mob);

            if (localMultiplayerActivation)
            {
                SendCurrentRoomTarget(force: true);
            }
        }

        /// <summary>
        /// Client often lacks Boss Rush door animation frames until assets settle; HL throws "Unknown frame: bossRushDoor*".
        /// Only swallow those — rethrow everything else so unrelated bugs are not masked (and to avoid odd door state).
        /// </summary>
        private static bool IsBossRushDoorMissingFrameException(Exception ex)
        {
            for (var cur = ex; cur != null; cur = cur.InnerException)
            {
                var msg = cur.Message;
                if (string.IsNullOrWhiteSpace(msg))
                    continue;
                if (msg.IndexOf("Unknown frame", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (msg.IndexOf("bossRushDoor", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                return true;
            }

            return false;
        }

        /// <summary>
        /// At most one deferred <see cref="MainThreadPump.EnqueueMainThread"/> <c>orig(self)</c> per door instance.
        /// </summary>
        private static readonly ConditionalWeakTable<BossRushDoor, object> s_bossRushDoorGfxDeferredPending = new();

        /// <summary>
        /// Client-only: missing boss-rush door anim frames. Do not call <see cref="Assets.Class.lib.getLevel"/> for
        /// BossRushZone from this hook — it can run during level/entity init and corrupt unrelated HL state (casts such as
        /// <c>tool.CPoint</c> vs <c>level.LevelMap</c>).
        /// </summary>
        private void Hook_BossRushDoor_initGfx(Hook_BossRushDoor.orig_initGfx orig, BossRushDoor self)
        {
            try
            {
                orig(self);
            }
            catch (Exception ex)
            {
                if (_netRole != NetRole.Client || self == null || !IsBossRushDoorMissingFrameException(ex))
                    throw;

                string? bossRushType = null;
                try { bossRushType = self.bossRushType?.ToString(); } catch { }

                Logger.Warning("[NetMod] BossRushDoor.initGfx failed on client level={LevelId}: type={Type} ({Msg})",
                    levelId,
                    bossRushType ?? "null",
                    ex.Message);

                if (s_bossRushDoorGfxDeferredPending.TryGetValue(self, out _))
                {
                    Logger.Warning("[NetMod] BossRushDoor.initGfx second sync failure before deferred retry; clearing spr level={LevelId}", levelId);
                    try { self.spr = null; } catch (Exception ex2) { Logger.Warning(ex2, "[NetMod] BossRushDoor spr=null failed"); }
                    return;
                }

                if (self.destroyed || self._level is not { destroyed: false } owner) return;
                var ownerPointer = owner.HashlinkPointer;
                s_bossRushDoorGfxDeferredPending.Add(self, new object());
                var localOrig = orig;
                var localSelf = self;
                MainThreadPump.EnqueueMainThread(() =>
                {
                    try
                    {
                        if (_netRole != NetRole.Client || localSelf.destroyed ||
                            localSelf._level is not { destroyed: false } level || level.HashlinkPointer != ownerPointer)
                            return;
                        localOrig(localSelf);
                    }
                    catch (Exception ex2)
                    {
                        if (_netRole != NetRole.Client || !IsBossRushDoorMissingFrameException(ex2))
                        {
                            Logger.Warning(ex2, "[NetMod] BossRushDoor.initGfx deferred retry unexpected error");
                            return;
                        }

                        string? t = null;
                        try { t = localSelf.bossRushType?.ToString(); } catch { }
                        Logger.Warning("[NetMod] BossRushDoor.initGfx deferred retry still missing frames level={LevelId}: type={Type} ({Msg})",
                            levelId,
                            t ?? "null",
                            ex2.Message);
                        try { localSelf.spr = null; } catch (Exception ex3) { Logger.Warning(ex3, "[NetMod] BossRushDoor spr=null failed"); }
                    }
                    finally
                    {
                        // "Pending" is transient. Keeping this entry forever prevented a later
                        // legitimate room/asset rebuild from receiving its own safe retry.
                        s_bossRushDoorGfxDeferredPending.Remove(localSelf);
                    }
                });
            }
        }

        private void Hook_HiddenTrigger_trigger(Hook_HiddenTrigger.orig_trigger orig, HiddenTrigger self, Entity dh)
        {
            var senderLevelId = string.IsNullOrWhiteSpace(levelId) ? string.Empty : levelId.Trim();
            string? senderGenericEventId = null;
            double? senderPreX = null;
            double? senderPreY = null;
            int? senderPreDir = null;
            double? senderPostX = null;
            double? senderPostY = null;
            int? senderPostDir = null;
            var senderWasUsed = false;

            if (self != null)
            {
                senderGenericEventId = self.genericEventId?.ToString()?.Trim();
                try { senderWasUsed = self.used; } catch { }
            }

            if (dh != null && me != null && ReferenceEquals(dh, me))
                TryCaptureBossCineHeroPosition(me, out senderPreX, out senderPreY, out senderPreDir);

            if (!TriggerStoryScene(orig, self, dh, senderGenericEventId))
                return;
            // This hook runs every tick inside the zone. Native code uses up the trigger that starts the scene.
            if (!senderWasUsed && senderGenericEventId is "roomBerserk" or "checkGlitchNeeded")
                AnnounceHostScene(dc.pr.Game.Class.ME?.curCine);

            if (_suppressBossCineSendDepth > 0)
                return;
            if (_suppressBossTriggerNetSendUntilTick != 0 &&
                Stopwatch.GetTimestamp() < _suppressBossTriggerNetSendUntilTick)
                return;
            if (_netRole == NetRole.None || _net == null || !_net.IsAlive)
                return;
            if (self == null || dh == null || me == null || !ReferenceEquals(dh, me))
                return;

            if (!BossLevelIds.Contains(senderLevelId))
                return;

            // Boss Rush can reuse one level for multiple native room triggers. Clear only the
            // legacy presentation marker for a genuinely fresh Boss Rush trigger; do not add a
            // sequence barrier, AI pause, forced victory, or client-side re-entry.
            if (!senderWasUsed && string.Equals(senderLevelId, "BossRushZone", StringComparison.OrdinalIgnoreCase))
            {
                ClearBossCineCompleted(senderLevelId);
                _appliedBossHeroTeleportLevels.Remove(senderLevelId);
                _lastBossCineSentLevelId = null;
                _lastBossCineSentTick = 0;
            }

            if (IsBossCineCompleted(senderLevelId) ||
                IsBossCineSendSuppressed(senderLevelId) ||
                HasAppliedBossHeroTeleport(senderLevelId))
                return;
            if (string.IsNullOrWhiteSpace(senderGenericEventId))
                return;
            if (!BossRoomGenericEventIds.Contains(senderGenericEventId))
                return;
            if (!DidBossTriggerStart(dc.pr.Game.Class.ME, self))
                return;

            TryCaptureBossCineHeroPosition(me, out senderPostX, out senderPostY, out senderPostDir);
            if (senderPreX.HasValue && senderPreY.HasValue)
                _net.SendBossHeroTeleport(senderPreX.Value, senderPreY.Value, senderPreDir ?? 0);

            if (TrySendBossCinePayload(BuildBossCinePayload(
                senderLevelId,
                senderGenericEventId,
                senderPreX,
                senderPreY,
                senderPreDir,
                senderPostX,
                senderPostY,
                senderPostDir)))
                MarkBossCineCompleted(senderLevelId);
        }

        private void Hook_User_unserialize(Hook_User.orig_unserialize orig, User self, dc.hxbit.Serializer v)
        {
            orig(self, v);
            if (TwinCells.Story.V35StoryUsers.Detached) return;
            try { _ConnectionUI.RememberLocalHeroSkinFromUser(self, "unserialize"); } catch { }
            if (_netRole == NetRole.Client)
                GameDataSync.CaptureOriginalUserData(self, allowReplaceWhenBetter: true);
        }

        private void Hook_Game_onDispose(Hook_Game.orig_onDispose orig, dc.pr.Game self)
        {
            // Process._dispose calls onDispose once and never again. A failed barrier
            // is already reported as pending; the teardown must still run.
            _ = TwinCells.Story.ManualStoryRuntime.Barrier();
            if (_netRole == NetRole.Client)
            {
                var user = self?.user;
                if (user != null)
                    GameDataSync.SwapToOriginalUserData(user);
                GameDataSync.SwapToLocalSerializerSync();
            }

            TwinCells.UI.WorldWindows.EndWorld(self);
            orig(self);
        }

        private void Hook__Save_save(Hook__Save.orig_save orig, User u, bool onlyGameData)
        {
            try { SaveWorld(orig, u, onlyGameData); }
            catch (Exception ex) { LobbySession.StorageFailure(ex); }
        }

        private void SaveWorld(Hook__Save.orig_save orig, User u, bool onlyGameData)
        {
            if ((u.mainGame?.hero ?? dc.pr.Game.Class.ME?.hero) is { } saveHero && saveHero.focused is { } focus &&
                TwinCells.Pairs.NativeHeroBody.FocusForSave(focus) == null)
                saveHero.focused = null!;

            // A connected client is rendering a host-authored world assembled from remote graph,
            // entity and serializer state. Persisting that reconstruction locally is unsafe: the
            // client does not own the authoritative run and transient remote identities can be
            // serialized into MSave. The host remains the only writer while the session is live;
            // normal local saving resumes after disconnect/role reset.
            var menuRole = LobbySession.CurrentRole;
            if (_netRole == NetRole.Client || menuRole == NetRole.Client || LobbySession.ClosingClientWorld ||
                (TwinCells.Pairs.PairMode.Enabled && !TwinCells.Pairs.PairMode.Current.Host))
            {
                if (!onlyGameData && TwinCells.Pairs.PairMode.Bound is { Host:false } guest)
                {
                    TwinCells.Modes.SharedLoot.SharedLootRun.ArmDeparture(guest, _presenceFrameStamp);
                    TwinCells.Pairs.PairNativeIO.CaptureDepartingGuest(u);
                }
                TwinCells.Story.ManualStoryRuntime.Barrier();
                Logger.Debug(
                    "[NetMod][SaveGuard] blocked non-authoritative client save onlyGameData={OnlyGameData} entryRole={EntryRole} menuRole={MenuRole}",
                    onlyGameData,
                    _netRole,
                    menuRole);
                return;
            }

            // Never let multiplayer GhostKing / KingSkin avatars enter MSave. A persisted GhostKing
            // reloads through KingSkin.initGfx with a null cooldown map and fatals the game.
            //
            // IMPORTANT: PurgeGhostKingsFromCurrentGame destroys the runtime GhostKing. Keep the
            // slot table in sync with that destruction or clients[slot] remains non-null and the
            // renderer will never create a replacement after save-triggering sublevel transitions
            // (notably entering/leaving the Giant door).
            try
            {
                // PAIR projects replica links while hxbit writes. Preserve the live
                // replica identity for that projection and for the next render.
                var purged = TwinCells.Pairs.PairMode.Enabled ? 0 : GhostHero.PurgeGhostKingsFromCurrentGame();
                if (purged > 0)
                {
                    Logger.Information("[NetMod] Purged {Count} GhostKing(s) before save", purged);
                    InvalidateRemoteKingRuntimeSlotsAfterSavePurge("save");
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("GhostKing pre-save purge failed", ex);
            }

            // Only authoritative saves reach here. Finish an interrupted client teardown once
            // before the writer starts, and let allocations made by that writer remain live.
            GameDataSync.EnsureLocalSerializerForSave();
            if (TwinCells.Pairs.PairMode.Enabled)
                TwinCells.Pairs.PairNativeIO.Save(orig, u, onlyGameData);
            else
                lock (TwinCells.Story.ManualStoryRuntime.Gate)
                using (TwinCells.UI.WorldWindows.CountScroll(u.mainGame?.hero))
                    if (!TwinCells.Story.ManualStoryRuntime.SaveAuthoritative(u, onlyGameData)) orig(u, onlyGameData);
        }



        private void Hook_Game_pause(Hook_Game.orig_pause orig, dc.pr.Game self)
        {
            // A live co-op session cannot pause only one simulation. Outside co-op, preserve the
            // normal single-player pause behavior instead of disabling pause just because the mod
            // is installed.
            var net = _net;
            if (_netRole == NetRole.None || net == null || !net.IsAlive)
                orig(self);
        }


        // Controller.beforeUpdate refreshes press bits inside Boot.update. ModCore then
        // broadcasts IOnHeroUpdate. Keep the QPC boundary of that poll, never the time of
        // the later callback. Only inspect the resolved bindings of the ready local hero.
        private void BeginInputUpdate()
        {
            try
            {
                var hero = (game ?? dc.pr.Game.Class.ME)?.hero;
                InputProbe.Begin(hero?.HashlinkPointer ?? 0, hero?._level?.HashlinkPointer ?? 0,
                    _netRole, hero?.spr?.groupName?.HashlinkPointer ?? 0, RuntimeHitchWatch.Start());
            }
            catch (Exception) { InputProbe.Cancel(); }
        }

        private static void InputAnimation(string play, bool attack, nint group)
        {
            if (attack) InputProbe.Animation(4, group);
            else if (play.Contains("jump", StringComparison.OrdinalIgnoreCase) &&
                     !play.Contains("jumpDown", StringComparison.OrdinalIgnoreCase)) InputProbe.Animation(1, group);
            else if (play.Contains("roll", StringComparison.OrdinalIgnoreCase) ||
                     play.Contains("dodge", StringComparison.OrdinalIgnoreCase) ||
                     play.Contains("dash", StringComparison.OrdinalIgnoreCase) ||
                     play.Contains("tackle", StringComparison.OrdinalIgnoreCase)) InputProbe.Animation(2, group);
        }

        private void SampleInput(Hero hero)
        {
            try
            {
                if (_localFakeDead || !CoopDiagHooks.Ready || hero.destroyed || !hero.visible)
                {
                    InputProbe.Cancel();
                    return;
                }
                var controller = hero.controller;
                int edge = 0;
                // v35 Jump, Dodge and the two weapon inputs (both pad and keyboard).
                for (int action = 0; action < 4; action++)
                    if (LobbySession.IsActionPressed(controller, action))
                        edge |= action < 2 ? 1 << action : 4;
                InputProbe.Consume(hero.HashlinkPointer, hero._level?.HashlinkPointer ?? 0, _netRole, edge);
            }
            catch (Exception) { InputProbe.Cancel(); }
        }

        internal static void InputPresented()
        {
            try
            {
                if (!InputProbe.Pending || dc.Boot.Class.isInForceRender) return;
                var now = RuntimeHitchWatch.Start();
                var hero = me;
                if (hero == null || hero.destroyed || !hero.visible || hero.spr is not { visible: true } body)
                {
                    InputProbe.Cancel();
                    return;
                }
                InputProbe.Present(hero.HashlinkPointer, hero._level?.HashlinkPointer ?? 0,
                    body.groupName?.HashlinkPointer ?? 0, now);
            }
            catch (Exception) { InputProbe.Cancel(); }
        }

        private void hook_boot_update(Hook_Boot.orig_update orig, Boot self, double dt)
        {
            _presenceFrameStamp++;
            if (TwinCells.Platform.SwitchTable.Partner.FrameClock) FrameTicks = Stopwatch.GetTimestamp();
            try { MobsSynchronization.MobUpdateRoutes.Reconcile(); }
            catch (Exception) { /* Stale registry teardown must not suppress the native update. Retry next Boot. */ }
            if (s_traceLevelLoads) BeginInputUpdate();
            // One opportunity per Boot stamp, before the guest's native fixed steps.
            if (LobbySession.NetRef is { IsHost: false } net)
            {
                try { MobsSynchronization.ConsumeEarlyHostMobMoves(net); }
                catch (Exception ex)
                {
                    // Preserve tracking and keep the native update outside the recovery scope.
                    try { net.ClearMobSyncQueues(); } catch { }
                    try { net.WarnEarlyMoveFailure(ex); } catch { }
                }
            }
            orig(self, dt);
            LobbySession.HandleTextInputClipboardShortcuts();
            ProcessCameraSpectateInput();
            TickRemoteKingSubLevelTransitionGuard();
        }



        private LevelStruct Hook__LevelStruct_get(Hook__LevelStruct.orig_get orig,
        User user,
        virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_ l,
        Rand rng)
        {
            levelId = l.id.ToString();
            var transition = s_traceLevelLoads ? ObserveLevelGraph(levelId) : PlayerLevelGraph(levelId);
            var net = _net;
            Logger.Information("[NetMod] _LevelStruct.get hook role={Role} level={LevelId}", _netRole, levelId);
            SendLevel(levelId);

            if (_netRole == NetRole.Host)
                GameDataSync.SendLevelSeed(levelId, rng, net);
            else if (_netRole == NetRole.Client)
            {
                GameDataSync.TryApplyRemoteSerializerSync();

                // The lobby or the transition callback has already waited for the pair.
                // The route seed prefix also pins an eager child here, inside its own scope.
                if (!GameDataSync.HandleRestartSeed(net, levelId, rng))
                {
                    if (GameDataSync.TryWaitApplyRemoteLevelSeed(levelId, rng, 0))
                    {
                        if (transition is { Authority: 0 })
                            transition.Authority = GameDataSync.ClaimedLevelPairReceiptTick(levelId);
                    }
                    else if (net != null && !GameDataSync.BeginLateChallenge(net, levelId, rng.seed))
                        GameDataSync.AbortMissingLevelPair(net, levelId);
                }
            }

            // A route hook can redirect the native generator after preparation selected its target.
            _levelLoad?.Preparation?.Cancel();
            if (transition is { GenStart: 0 }) transition.GenStart = Environment.TickCount64;
            var result = orig(user, l, rng);

            if (_netRole != NetRole.None && result != null)
            {
                _levelStructForGraphSync = result;
                _levelStructForGraphSyncLevelId = levelId;
            }

            return result!;
        }

        private RoomNode Hook_LevelGen_generateGraph(Hook_LevelGen.orig_generateGraph orig,
        LevelGen self,
        User user,
        virtual_baseLootLevel_biome_bonusTripleScrollAfterBC_cellBonus_dlc_doubleUps_eliteRoomChance_eliteWanderChance_flagsProps_group_icon_id_index_loreDescriptions_mapDepth_minGold_mobDensity_mobs_name_nextLevels_parallax_props_quarterUpsBC3_quarterUpsBC4_specificLoots_specificSubBiome_transitionTo_tripleUps_worldDepth_ l,
        Rand rng)
        {
            var graphLevelId = l?.id?.ToString() ?? levelId ?? string.Empty;
            if (s_traceLevelLoads && _levelLoad is { NativeStarted: true, WorldEnd: 0, FirstGraphEntry: 0 } loadTrace)
                loadTrace.FirstGraphEntry = Environment.TickCount64;
            var transition = s_traceLevelLoads ? ObserveLevelGraph(graphLevelId) : PlayerLevelGraph(graphLevelId);
            if (!s_traceLevelLoads && transition is { FirstGraphEntry: 0 }) transition.FirstGraphEntry = Environment.TickCount64;
            Logger.Information("[NetMod] LevelGen.generateGraph hook role={Role} level={LevelId}", _netRole, graphLevelId);

            using var load = _netRole == NetRole.Client ? new GameDataSync.LevelGraphLoad(graphLevelId) : null;
            var root = orig(self, user, l, rng);
            var graph = root?.@struct;
            if (graph == null &&
                _levelStructForGraphSync != null &&
                string.Equals(_levelStructForGraphSyncLevelId, graphLevelId, StringComparison.Ordinal))
            {
                graph = _levelStructForGraphSync;
                Logger.Debug(
                    "[NetMod][LevelSync] Using LevelStruct captured from _LevelStruct.get for graph sync level={LevelId}",
                    graphLevelId);
            }

            if (_netRole == NetRole.Host)
            {
                GameDataSync.SendLevelGraph(graphLevelId, root, graph, rng, _net);
                if (transition != null && root != null && graph != null) transition.Authority = Environment.TickCount64;
                var activeUser = user ?? game?.user ?? dc.Main.Class.ME?.user;
                // A guest starts a Continue only with this line, and one who has joined again has not got it yet.
                if (activeUser != null && _net is { } host && host.HostBossRune != GameDataSync.GetBossRuneInt(activeUser))
                    GameDataSync.SendBossRune(activeUser, host);
            }
            else if (_netRole == NetRole.Client)
            {
                if (s_traceLevelLoads && graph != null)
                    GameDataSync.TraceClaimedLevelGraph(graphLevelId, graph, root, rng);
                // Import the exact graph claimed by the seed hook. Never start a second
                // network deadline inside the synchronous native generator.
                var connection = _net;
                if (GameDataSync.HandleRestartGraph(connection, graphLevelId, graph, rng, out var restartRoot))
                {
                    if (restartRoot != null)
                        root = restartRoot;
                }
                else if (GameDataSync.TryApplyRemoteLevelGraph(graphLevelId, graph, rng, 0, out var remoteRoot, out var reason))
                {
                    Logger.Information("[NetMod][LevelSync] Applied remote level graph+rand for {LevelId}", graphLevelId);
                    if (remoteRoot != null)
                        root = remoteRoot;
                }
                else if (load?.Challenge is { } pending && reason == "remote graph not received" &&
                    GameDataSync.DeferChallengeProof(pending, graph, root, rng.seed))
                {
                    Logger.Information("[NetMod][LevelSync] Awaiting confirmation of nested Challenge");
                }
                else if (ReferenceEquals(connection, LobbySession.NetRef) && connection?.RestartPending != true)
                {
                    // Not a warning: the client is about to build a world the host does not have.
                    // Every downstream symptom (missing passages, exits that lead elsewhere, a
                    // teammate standing in a wall) originates here, so name it explicitly.
                    Logger.Error(
                        "[NetMod][LevelSync] WORLD DESYNC: host level graph for {LevelId} was not applied ({Reason}); " +
                        "this client is generating its own layout and will not match the host",
                        graphLevelId,
                        reason);
                    // A pending pair can recover a transient bind failure. A rejected host graph
                    // must retire this session even if that same pair is still in the cache.
                    // The abort shows its own message.
                    if (GameDataSync.GraphImport.MustExit(graphLevelId, reason))
                        LobbySession.AbortClientWorldSync($"level graph unavailable: {graphLevelId} ({reason})");
                    else
                    {
                        try
                        {
                            MultiplayerUI.PushSystemMessage(
                                LobbySession.LevelSyncFailed(),
                                8.0,
                                1.0);
                        }
                        catch
                        {
                        }
                    }
                }
            }

            if (transition != null) transition.GenEnd = Environment.TickCount64;
            return root!;
        }


        internal void Hook_MiniMap_track(Hook_MiniMap.orig_track orig, MiniMap self, Entity col, int? iconId, dc.String forcedIconColor, int? blink, bool? customTile, Tile text, dc.String itemKind, dc.String isInfectedFood)
        {

            miniMap = self;
            orig(self, col, iconId, forcedIconColor, blink, customTile, text, itemKind, isInfectedFood);
        }

        internal AnimManager Hook_AnimManager_play(Hook_AnimManager.orig_play orig, AnimManager self, dc.String plays, int? queueAnim, bool? g)
        {
            // Vanilla animation must always run even if optional network/ghost state is temporarily
            // invalid. Running the mod-side sync first allowed a managed/Hashlink read failure to
            // suppress the real animation and escape from one of the game's hottest hooks.
            var result = orig(self, plays, queueAnim, g);
            var hero = me;
            if (plays is null || hero is null || self is null)
                return result;

            try
            {
                var body = ReferenceEquals(self, hero.spr?._animManager);
                var head = ReferenceEquals(self, hero.heroHead?.customHeadSpr?._animManager);
                if (!body && !head)
                    return result;

                var play = plays.ToString();
                if (string.IsNullOrWhiteSpace(play))
                    return result;

                if (body)
                {
                    var isAttackAnim = IsAttackAnim(play);
                    if (s_traceLevelLoads)
                    {
                        try
                        {
                            if (!Ghost.KingWeaponSupport.IsInKingContext)
                                InputAnimation(play, isAttackAnim, plays.HashlinkPointer);
                        }
                        catch (Exception) { InputProbe.Cancel(); }
                    }
                    var allowVisualOnlyWeaponAnim =
                        isAttackAnim &&
                        Stopwatch.GetTimestamp() <= _visualOnlyWeaponAnimUntilTicks &&
                        !DeadCellsMultiplayerMod.Ghost.KingWeaponSupport.IsUnsafeRemoteGhostAnimation(play);

                    if (!DeadCellsMultiplayerMod.Ghost.KingWeaponSupport.IsInKingContext &&
                        (!isAttackAnim || allowVisualOnlyWeaponAnim))
                    {
                        SendHeroAnim(play, queueAnim, g);
                    }
                }

                if (head)
                {
                    SendHeadAnim(play);
                }
            }
            catch (Exception ex)
            {
                LogVisualSyncFailureOnce("animation", ex);
            }

            return result;
        }

        private void LogVisualSyncFailureOnce(string context, Exception ex)
        {
            if (_visualSyncFailureLogged)
                return;

            _visualSyncFailureLogged = true;
            Logger.Warning("[NetMod] Optional {Context} sync failed safely: {Message}", context, ex.Message);
        }


        private static bool IsAttackAnim(string anim)
        {
            if (string.IsNullOrWhiteSpace(anim)) return false;
            var a = anim.Trim();
            if (a.StartsWith("w_", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.StartsWith("attack", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.StartsWith("atk", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.IndexOf("shoot", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("charge", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("hold", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("bow", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("crossbow", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("xbow", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("shield", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("block", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("parry", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (a.IndexOf("whip", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        public void hook_level_changed(Hook_Hero.orig_onLevelChanged orig, Hero self, Level oldLevel)
        {
            if (_net != null) _net.PauseRequestDeadline = 0;
            NetNode.InvalidateChestLayout();
            kingInitialized = false;
            _net?.ClearMobSyncQueues();
            _pendingBossCineApplyByLevel.Clear();
            _suppressBossCineEchoByLevel.Clear();
            _completedBossCineLevels.Clear();
            _appliedBossHeroTeleportLevels.Clear();
            _lastBossCineSentLevelId = null;
            _lastBossCineSentTick = 0;
            var wasDowned = _localFakeDead;
            ResetFakeDeathState(unlockLocalHero: true, sendNetworkUpState: false, clearRemoteDownedTracking: false, clearDownedAnnouncements: false);
            me = self;
            me._targetable = true;
            orig(self, oldLevel);
            var currentLevelId = GetCurrentLevelId();
            CompletePlayerLevel(currentLevelId);
            if (!string.IsNullOrWhiteSpace(currentLevelId))
                SendLevel(currentLevelId);
            // A mid-run joiner's first level is where the host-approved spawn applies.
            ArmJoinSpawnForCurrentLevel(currentLevelId);
            SendCurrentRoomTarget(force: true);
            // The door carried a downed player here and he stands up. A map with the same id (the
            // Castle towers) gives the partner no other sign of it.
            if (wasDowned) ReportStoodUp(currentLevelId);
            // Do not clear again after vanilla onLevelChanged: by this point the host may already
            // have sent the first valid bootstrap chunks for the new level. Generation fencing
            // rejects old-level traffic without deleting the new-level state.
            EnsureHeroVisibilityAfterRoomChange(me);
            var keepRemoteRenderGuardHeld = IsRemoteKingTransitionGuardArmed;
            if (!keepRemoteRenderGuardHeld)
                FinishRemoteKingLevelTransition();
            if (_netRole == NetRole.None) return;
            var net = _net;
            var localId = net?.id ?? 0;
            _ghost = new GhostHero(localId, game!, me, Logger, this);
            _ghost.SetLabel(me, LobbySession.Username);
            _ghostOwnerHero = me;
            _ghostOwnerGame = game;
            _ghostBootstrapNet = net;
            if (!keepRemoteRenderGuardHeld)
            {
                for (int i = 0; i < clients.Length; i++)
                {
                    DisposeClientSlot(i, clearIdentity: false);
                    rLastX[i] = 0;
                    rLastY[i] = 0;
                    ResetGhostHeadRuntimeState(i);
                }

            }
            else
            {
                Logger.Information(
                    "[NetMod][RenderTransition] Hero.onLevelChanged kept remote shell quarantined until native Level.onActivation completed");
            }

            DrainRemoteCombatQueuesAfterLevelChange();
            MarkDiveNetGuardAfterSpawnOrRoomChange();

            _debugExplorerRevealAppliedSignature = string.Empty;
            _nextDebugExplorerRevealRetryTick = 0;
            _debugExplorerRevealAllCount = 0;
        }


        public void hook_hero_wakeup(Hook_Hero.orig_wakeup orig, Hero self, Level lvl, int cx, int cy)
        {
            me = self;
            me._targetable = true;
            _debugExplorerRevealAppliedSignature = string.Empty;
            orig(self, lvl, cx, cy);
            if (_net != null && !LobbySession.IsRestartInFlight(_net))
                _net.LastLiveWorld = lvl.game;
            EnsureHeroVisibilityAfterRoomChange(me);
            // Either entry point can be the joiner's first level; arming is one-shot, so whichever
            // runs first claims it.
            ArmJoinSpawnForCurrentLevel(GetCurrentLevelId());
            SendCurrentRoomTarget(force: true);
            SendEquippedWeapons(self.inventory);
            MarkDiveNetGuardAfterSpawnOrRoomChange();
        }


        public void Hook_gameinit(Hook_Game.orig_init orig, dc.pr.Game self)
        {
            game = self;
            // An ordinary slot does not pass PairNativeIO.ReadSave. Game.onReload #634 comes here before Level.initReload builds the actors.
            try { TwinCells.Pairs.NativeHeroBody.DropBodies(self); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "[NetMod] Bodies of an older save"); }
            try { TwinCells.UI.WorldScenes.Init(orig, self); }
            catch { game = null; throw; }
        }

        public void OnHeroInit()
        {
            if (TwinCells.Startup.StartupGate.Blocked)
                return;
            var localGame = game ?? dc.pr.Game.Class.ME;
            var hero = localGame?.hero ?? ModCore.Modules.Game.Instance?.HeroInstance;
            bool heroReady = localGame != null && hero != null && IsHeroRuntimeReadyForCoop(localGame, hero);
            if (heroReady)
            {
                me = hero!;
                me._targetable = true;
                ApplyDebugHeroRuntimeOptions();
            }

            if (heroReady)
                MarkReadyHero(localGame!, hero!);
            else if (_net != null)
                _net.AwaitingReadyHero = true;
            else
                LobbySession.MarkInRun();
            ApplyDebugHeroRuntimeOptions();
        }

        private void MarkReadyHero(dc.pr.Game liveGame, Hero hero)
        {
            if (TwinCells.Pairs.PairMode.Enabled)
            {
                if (!TwinCells.Pairs.PairNativeIO.Ready(liveGame, hero))
                {
                    if (_net != null) _net.AwaitingReadyHero = false;
                    return;
                }
                _cutIntroDue = true;
            }
            if (_net != null)
            {
                if (_net.AwaitingContinuedWorld)
                {
                    LobbySession.CaptureContinuedWorld(_net, liveGame, hero._level?.map?.id?.ToString() ?? string.Empty);
                    if (_net.AwaitingContinuedWorld)
                    {
                        _net.AwaitingReadyHero = true;
                        return;
                    }
                }
                // Continue restores a ready hero without Hero.wakeup. A restart publishes its world only at commit.
                if (!_net.RestartPending && _net.ManualRestartDepartingWorld == null)
                    _net.LastLiveWorld = liveGame;
                _net.AwaitingReadyHero = false;
            }
            LobbySession.MarkInRun();
        }

        private static readonly TwinCells.Presence.PresenceFrame Presence = new();
        private static long _presenceFrameStamp;
        internal static long BootFrame => _presenceFrameStamp;
        internal static long? FrameTicks { get; private set; }
        private double _presentDt;
        private long _previousPresentFrame, _previousPresentTicks;

        // The standard PERF latency histogram discards negative values. Keep both
        // sides of the callback error in one signed distribution, including zeros.
        private sealed class PresentInterval : PerfCounters.Field
        {
            internal static readonly PresentInterval Instance = new();
            private const int Radius = 64, StepUs = 250;
            private readonly int[] _bins = new int[2 * Radius + 1];

            private PresentInterval() : base("deltaUs") => PerfCounters.Register("PLAYOUT", this);

            internal void Observe(double microseconds)
            {
                int bucket = (int)System.Math.Clamp(System.Math.Ceiling(microseconds / StepUs), -Radius, Radius);
                Interlocked.Increment(ref _bins[Radius + bucket]);
            }

            internal override bool Drain(System.Text.StringBuilder line)
            {
                Span<int> counts = stackalloc int[_bins.Length];
                int total = 0;
                for (int i = 0; i < _bins.Length; i++)
                    total += counts[i] = Interlocked.Exchange(ref _bins[i], 0);
                if (total == 0) return false;
                line.Append(" samples=").Append(total);
                int p50 = (total + 1) / 2, p95 = (total * 95 + 99) / 100;
                for (int i = 0; i < counts.Length; i++)
                {
                    if (p50 > 0 && (p50 -= counts[i]) <= 0) Append(line, "P50", (i - Radius) * StepUs);
                    if ((p95 -= counts[i]) <= 0)
                    {
                        Append(line, "P95", (i - Radius) * StepUs);
                        break;
                    }
                }
                return true;
            }
        }

        private void RecordPresentation(long ticks)
        {
            // Presence.Run calls once after drain and pump. Skip discontinuities
            // when the partner was absent, e.g. across a load or a world change.
            if (_previousPresentTicks != 0 && BootFrame == _previousPresentFrame + 1 &&
                _presentDt >= 0 && double.IsFinite(_presentDt))
                PresentInterval.Instance.Observe((ticks - _previousPresentTicks) * 1e6 / Stopwatch.Frequency - _presentDt * 1e6);
            _previousPresentTicks = ticks;
            _previousPresentFrame = BootFrame;
        }

        private Action? _presentFrame;
        // The local-Hero swap in Kinghead.updateHeadFx requires the paired RA-cine control.
        // A probe can compare the two arms before it is enabled for players.
        internal static readonly bool ProbeCinematicHeads =
            Environment.GetEnvironmentVariable("COOP_PROBE") == "1" &&
            Environment.GetEnvironmentVariable("TC_QA_RA_CINE_HEADS") == "1";

        private static void DrainNetworkFrame() => MainThreadPump.ProcessNetworkFrame();

        private static void DrainPresenceInbox()
        {
            PumpSteamCallbacksForOverlay();
            MainThreadPump.ProcessMainThreadQueue();
        }

        internal static void PumpTitlePresence() => Presence.Run(_presenceFrameStamp, DrainNetworkFrame, null, DrainPresenceInbox);

        private void RunFramePresence()
        {
            if (_net == null || _netRole == NetRole.None || _net.ManualRestartDepartingWorld != null) return;
            bool renderHeld = IsRemoteKingTransitionActive || IsRemoteKingCreationBlocked;
            if (renderHeld && (_net.OpeningGeneration == 0 || _net.RestartPending || _ghostBootstrapNet == _net)) return;
            var live = dc.pr.Game.Class.ME;
            var hero = live?.hero;
            if (live == null || live.destroyed || hero == null || hero.destroyed || !hero.awake || !hero.initDone ||
                hero._level == null || hero._level.destroyed || hero._level.map == null ||
                live.curLevel?.HashlinkPointer != hero._level.HashlinkPointer || me?.HashlinkPointer != hero.HashlinkPointer)
                return;
            if (renderHeld)
            {
                // Level.onDispose can hold the old ghost until the first playable frame.
                // The live reader still has a pose. Never build or animate a ghost here.
                if (live.curCine != null && !_localFakeDead && hero.spr is { } sprite &&
                    live.HashlinkPointer == _net.LastLiveWorld?.HashlinkPointer &&
                    hero._level.map.id?.ToString() == "PrisonStart")
                    _net.TickSend(sprite.x, sprite.y, hero.dir, "PrisonStart");
                return;
            }
            if (!_localFakeDead) SendHeroCoords();
            // A local scene parks the hero update and its downed report. The partner drops a silent
            // body after six seconds, and the revive he paid for with it.
            else if (Stopwatch.GetTimestamp() >= _nextDownedStateSendTicks)
                SendLocalDownedState(_net, isDowned: true, force: false);
            if (_ghost == null || _ghostOwnerGame?.HashlinkPointer != live.HashlinkPointer ||
                _ghostOwnerHero?.HashlinkPointer != hero.HashlinkPointer) return;
            if (_net.PairPartnerOutside) RemoveAbsentPartner(_net); // no presenter, neither the ordinary one nor that of a scene
            else
            {
                RecordPresentation(Stopwatch.GetTimestamp());
                try { PresentRemotePresence(); }
                finally { s_dialogPresence = false; }
                // Both admitted scene presenters can write animations after placing sprites.
                if (s_dialogPoses) FinishDialogPoses();
            }
            _ghost?.UpdateLabels();
        }

        // The two cinematic adapters patch this single invocation. A successful presenter claims
        // the frame before consuming any one-shot animation. Ordinary head rebuilding stays gated.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal bool PresentRemotePresence()
        {
            if (!TryGetReadyLocalHero(out _, out _))
            {
                // Only a scene adapter that passes its own guards can place a sprite here.
                s_dialogPresence = true;
                return false;
            }
            ApplyPendingSkins();
            ReceiveGhostCoords();
            UpdateGhostHeads();
            return true;
        }

        public void OnFrameUpdate(double dt)
        {
            TwinCells.Platform.ModuleHost.Frame(dt); // Twin Cells M1 (D-M1-02): module frame forwarding, before the _ready test
            using var updateTime = RuntimeHitchWatch.MeasureFrame();
            TwinCells.Modes.SharedLoot.SharedLootRun.Frame();
            using var receiveFrame = MainThreadPump.EnterFrame();
            var hitchStart = RuntimeHitchWatch.Start();
            _presentDt = dt;
            Presence.Run(_presenceFrameStamp, DrainNetworkFrame,
                _ready ? _presentFrame ??= RunFramePresence : null, _ready ? DrainPresenceInbox : null);
            if (!_ready) return;
            if (_levelLoad is { } levelLoad) TickLevelLoad(levelLoad);
            PlayPopupWindowGuard.Tick();
            CheckRemoteKingRenderSafety("frame");
            LobbySession.TickMenu(dt);
            TickRunClock(_net);
            if (_cutIntroDue && TryGetReadyLocalHero(out var liveGame, out var readyHero))
                ReplayCutBossIntro(liveGame, readyHero);
            DetectAndSendBossCine();
            ApplyReceivedBossHeroTeleport();
            ApplyReceivedBossCine();
            SuppressRemoteBossDeathCineIfNeeded();
            EnforceBossIntroCineControlUnlock();
            TraceActiveCineTypeChange();

            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if (RuntimeHitchWatch.Enabled && hitchMs >= RuntimeHitchWatch.ModFrameSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    Logger,
                    "ModEntry.OnFrameUpdate",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"role={_netRole} ready={(_ready ? 1 : 0)} remoteDowned={_remoteDowned.Count} pendingDispose={_pendingClientDisposeTicks.Count}"));
            }
        }
        void IOnHeroUpdate.OnHeroUpdate(double dt)
        {
            using var updateTime = RuntimeHitchWatch.MeasureHero();
            if (TwinCells.Startup.StartupGate.Blocked)
                return;
            if (!TryGetReadyLocalHero(out var liveGame, out var localHero))
            {
                // The game handles the buttons of a scene itself. A press from it must not count afterwards, and nobody can be raised out of it.
                ReviveInput.ReleaseInteractAfterRevive(null);
                ClearReviveHints();
                return;
            }

            me = localHero;
            if (s_traceLevelLoads) SampleInput(localHero);
            // Initial worlds may have no onLevelChanged. Flush only the graph the
            // live hero actually entered. Never report a failed generation as ready.
            if (_playerLoad is { GenEnd: > 0 } generated && generated.Connection == _net)
            {
                if (GetCurrentLevelId() == generated.Target) CompletePlayerLevel(generated.Target);
                else _playerLoad = null;
            }
            if (s_traceLevelLoads && _levelLoad is { WorldEnd: > 0 } levelLoad)
                ObserveLevelControl(levelLoad, liveGame, localHero);
            // Hero init can run before the native controller/cinematic has released the
            // world. The existing ready-hero probe then makes the first live update definitive.
            if (_net?.AwaitingReadyHero == true)
                MarkReadyHero(liveGame, localHero);
            TwinCells.Pairs.PairNativeIO.AdvanceConfirmation();
            var perfEnabled = RuntimeHitchWatch.Enabled;
            var hitchStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            var stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            ApplyDebugHeroRuntimeOptions();
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.ApplyDebugHeroRuntimeOptions", stepStart, null);

            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            TryRecoverMissedFakeDeathFromLife();
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.TryRecoverMissedFakeDeathFromLife", stepStart, null);

            if (_netRole == NetRole.None || _net == null)
                return;

            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            EnsureCoopRuntimeBootstrap();
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.EnsureCoopRuntimeBootstrap", stepStart, null);

            // The partner animates dive start/land directly. No live replay reads a skill snapshot.
            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            SendCurrentRoomTarget(force: false);
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.SendCurrentRoomTarget", stepStart, null);

            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            PublishHostSpawnAnchor();
            TryApplyHostApprovedJoinSpawn();
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.JoinSpawn", stepStart, null);

            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            UpdateFakeDeathFlow(dt);
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.UpdateFakeDeathFlow", stepStart, null);

            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            MaintainPostRevivePositionLock();
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.MaintainPostRevivePositionLock", stepStart, null);

            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            ReceiveGhostWeapons();
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.ReceiveGhostWeapons", stepStart, null);

            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            ReceiveGhostAttacks();
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.ReceiveGhostAttacks", stepStart, null);

            stepStart = perfEnabled ? RuntimeHitchWatch.Start() : 0L;
            UpdateGhostWeapons();
            if (perfEnabled) LogHeroUpdateStepIfSlow("ModEntry.OnHeroUpdate.UpdateGhostWeapons", stepStart, null);

            if (!perfEnabled) return;
            var hitchMs = RuntimeHitchWatch.GetElapsedMilliseconds(hitchStart);
            if (hitchMs >= RuntimeHitchWatch.ModHeroSlowThresholdMs)
            {
                RuntimeHitchWatch.LogSlow(
                    Logger,
                    "ModEntry.OnHeroUpdate",
                    hitchMs,
                    string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"role={_netRole} localFakeDead={(_localFakeDead ? 1 : 0)} remoteDowned={_remoteDowned.Count} clients={clients.Length}"));
            }
        }

        private void LogHeroUpdateStepIfSlow(string key, long stepStart, string? details)
        {
            var stepMs = RuntimeHitchWatch.GetElapsedMilliseconds(stepStart);
            if (stepMs < RuntimeHitchWatch.ModHeroStepSlowThresholdMs)
                return;

            RuntimeHitchWatch.LogSlow(Logger, key, stepMs, details);
        }

        private bool Hook_Game_hasCinematic(Hook_Game.orig_hasCinematic orig, dc.pr.Game self)
        {
            // A popup of the host must not refuse the guest's strike (AttackTargetImpl.shouldMissEarly).
            if (HostStrikes.ReplayingShared)
                return false;
            if (IsModFakeDeathCine(self?.curCine))
                return false;

            return orig(self);
        }

        private bool Hook_Hero_canBeHitBy(Hook_Hero.orig_canBeHitBy orig, Hero self, dc.Entity by)
        {
            if (_netRole != NetRole.None && self != null)
            {
                try
                {
                    if (IsEntityDownedForCombat(self))
                        return false;
                    if (self.destroyed || self.life <= 0 || !self._targetable)
                        return false;
                }
                catch
                {
                    return false;
                }
            }

            return orig(self, by);
        }

        private static bool IsModFakeDeathCine(dc.GameCinematic? cine)
        {
            if (cine == null || cine.destroyed)
                return false;

            var type = cine.GetType();
            return type == typeof(DeadBase) || type == typeof(RemoteDownedCorpse);
        }

        internal void PrepareForContinueLaunch()
        {
            DisposeCoopGhostRuntime();
            // Continue keeps the live net session; discard old-world remote combat work
            // before the next load so stale dive/attack packets cannot replay into it.
            DrainRemoteCombatQueuesAfterLevelChange();
            ResetDoorMarkerState();
            FinishRemoteKingLevelTransition();
            s_remoteKingCreationBlockedUntilTicks = 0;
            s_subLevelRenderGuardArmed = false;
            try { _net?.ClearRemoteRoomMarkers(); } catch { }
            me = null!;
            game = null;
            kingInitialized = false;
            ResetHeroCosmeticSendCache();
            GameDataSync.ClearPendingBossRuneReloadState();
        }

        // The level generator and onLevelChanged can both have announced the map under the
        // previous generation. Reaffirm the live one on the first *playable* hero update.
        internal static void RestartHeroLoaded(Hero hero)
        {
            me = hero;
            if (Instance is { } mod) mod._ghostBootstrapNet = null;
        }

        /// <summary>
        /// After Continue/LoadSave (and any path that clears <see cref="_ghost"/>), recreate the
        /// GhostHero factory and wait for remote coords to spawn a fresh GhostKing on the live level.
        /// </summary>
        private void EnsureCoopRuntimeBootstrap()
        {
            if (_netRole == NetRole.None)
                return;

            var net = _net;
            if (net == null || net.ManualRestartDepartingWorld is not null ||
                !TryGetReadyLocalHero(out var localGame, out var localHero))
                return;

            me = localHero;
            me._targetable = true;
            game = localGame;

            if (_ghost != null &&
                (_ghostOwnerHero?.HashlinkPointer != me.HashlinkPointer ||
                 !IsSameGame(_ghostOwnerGame, localGame)))
            {
                DisposeCoopGhostRuntime();
            }

            if (_ghost == null)
            {
                _ghost = new GhostHero(net.id, localGame, me, Logger, this);
                _ghost.SetLabel(me, LobbySession.Username);
                _ghostOwnerHero = me;
                _ghostOwnerGame = localGame;
                _ghostBootstrapNet = null;
                ResetDoorMarkerState();
                FinishRemoteKingLevelTransition();
                s_remoteKingCreationBlockedUntilTicks = 0;
                try { net.ClearRemoteRoomMarkers(); } catch { }
                Logger.Information(
                    "[NetMod] Coop ghost runtime bootstrapped for continue/level hero={HeroUid} level={LevelId}",
                    me.__uid,
                    me._level?.map?.id?.ToString() ?? "?");
            }

            if (ReferenceEquals(_ghostBootstrapNet, net))
                return;

            _ghostBootstrapNet = net;
            EnsureHeroVisibilityAfterRoomChange(me);
            var currentLevelId = GetCurrentLevelId();
            if (!string.IsNullOrWhiteSpace(currentLevelId))
                SendLevel(currentLevelId);
            SendCurrentRoomTarget(force: true);
            ResetLocalHeroPositionSendCache();
            if (me.inventory != null)
                SendEquippedWeapons(me.inventory);
            if (net.IsHost)
                GameDataSync.SendBossRune(localGame.user, net);
            GameDataSync.SendCurrentHeroCosmetics(localGame.user, net);
            MarkDiveNetGuardAfterSpawnOrRoomChange();

        }

        private bool TryGetReadyLocalHero(out dc.pr.Game localGame, out Hero localHero)
        {
            localGame = null!;
            localHero = null!;

            var candidateGame = game ?? dc.pr.Game.Class.ME;
            var candidateHero = candidateGame?.hero ?? ModCore.Modules.Game.Instance?.HeroInstance ?? me;
            if (candidateGame == null || candidateHero == null)
                return false;

            if (!IsHeroRuntimeReadyForCoop(candidateGame, candidateHero))
                return false;

            localGame = candidateGame;
            localHero = candidateHero;
            return true;
        }

        // User.newGame can be nested in an existing world. The lobby's in-run flag
        // outlives native disposal; compare the world of the last ready hero.
        internal static bool IsPreviousWorldLive(NetNode net)
        {
            var current = dc.pr.Game.Class.ME;
            if (current == null || current.destroyed || current.HashlinkPointer == IntPtr.Zero ||
                current.HashlinkPointer != net.LastLiveWorld?.HashlinkPointer)
                return false;
            var hero = current.hero;
            var level = current.curLevel;
            return hero != null && !hero.destroyed && level != null && !level.destroyed &&
                hero._level?.HashlinkPointer == level.HashlinkPointer;
        }

        internal static bool TryGetRestartHero(dc.pr.Game? previousGame, out Hero? readyHero)
        {
            readyHero = null;
            try
            {
                var current = dc.pr.Game.Class.ME;
                var hero = current?.hero;
                if (current == null || current.destroyed || current.HashlinkPointer == IntPtr.Zero ||
                    current.HashlinkPointer == previousGame?.HashlinkPointer || hero == null || hero.HashlinkPointer == IntPtr.Zero ||
                    !HasHeroRuntime(current, hero, requireControl: false))
                    return false;
                var level = current.curLevel;
                if (level == null || level.destroyed || level.HashlinkPointer == IntPtr.Zero ||
                    hero._level?.HashlinkPointer != level.HashlinkPointer || level.game?.HashlinkPointer != current.HashlinkPointer ||
                    !string.Equals(level.map?.id?.ToString(), "PrisonStart", StringComparison.Ordinal))
                    return false;
                readyHero = hero;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool IsHeroRuntimeReadyForCoop(dc.pr.Game localGame, Hero hero) =>
            HasHeroRuntime(localGame, hero, requireControl: true);

        // The replacement world can commit while its hero is reading. Input, combat, pair restore
        // and avatar construction still need control of that hero (IsHeroRuntimeReadyForCoop).
        private static bool HasHeroRuntime(dc.pr.Game localGame, Hero hero, bool requireControl)
        {
            try
            {
                if (localGame == null || hero == null || hero.destroyed)
                    return false;

                if (localGame.user == null || localGame.data == null || localGame.controller == null)
                    return false;

                var gameHero = localGame.hero;
                if (gameHero != null && !ReferenceEquals(gameHero, hero))
                    return false;

                var level = hero._level;
                if (level == null || level.map == null)
                    return false;

                if (level.game is { } levelGame && !IsSameGame(levelGame, localGame))
                    return false;

                var currentLevel = localGame.curLevel;
                if (currentLevel != null && currentLevel.map != null)
                {
                    var heroLevelId = level.map.id?.ToString();
                    var currentLevelId = currentLevel.map.id?.ToString();
                    if (!string.IsNullOrWhiteSpace(heroLevelId) &&
                        !string.IsNullOrWhiteSpace(currentLevelId) &&
                        !string.Equals(heroLevelId, currentLevelId, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                if (!HasHeroEntityRuntimeInitialized(hero))
                    return false;

                var cooldown = hero.cd;
                return cooldown?.fastCheck != null && (!requireControl || localGame.curCine == null);
            }
            catch
            {
                return false;
            }
        }

        internal static bool HasHeroEntityRuntimeInitialized(Hero? hero)
        {
            try
            {
                return hero != null && hero.awake && hero.initDone;
            }
            catch
            {
                return false;
            }
        }

        internal static void ResetHeroCosmeticSendCache()
        {
            try
            {
                Instance?.ResetLocalSkinSendCache();
            }
            catch
            {
            }
        }

        private static bool IsSameGame(dc.pr.Game? first, dc.pr.Game second)
        {
            if (ReferenceEquals(first, second))
                return true;

            var pointer = first?.HashlinkPointer ?? IntPtr.Zero;
            return pointer != IntPtr.Zero && pointer == second.HashlinkPointer;
        }

    }
}
