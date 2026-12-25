using dc.hxd;
using dc.hl.types;
using dc.pr;
using dc.tool;
using dc.ui;
using HaxeProxy.Runtime;
using DeadCellsMultiplayerMod.MultiplayerModUI.Connection;
using IODirectory = System.IO.Directory;
using IOPath = System.IO.Path;
using Marshal = System.Runtime.InteropServices.Marshal;

namespace DeadCellsMultiplayerMod
{
    internal static partial class LobbySession
    {
        internal const string MultiplayerSaveFolderName = "MSave";
        internal const string SavedGamesTitleLocalizationKey = "SAUVEGARDES";
        internal const int CopyActionCode = 20;
        internal const int LiteralKeyboardXKeyCode = 88;

        internal enum MultiplayerSaveMenuKind
        {
            None,
            MultiplayerSlots,
            OriginalSourceSelection
        }

        internal static bool _multiplayerSaveHooksAttached;
        internal static bool _multiplayerSaveMenuOpening;
        internal static MultiplayerSaveMenuKind _multiplayerSaveMenuKind = MultiplayerSaveMenuKind.None;
        internal static bool IsMultiplayerSaveMenuOpen => _multiplayerSaveMenuKind != MultiplayerSaveMenuKind.None;
        internal static NetRole _multiplayerSaveMenuReturnRole = NetRole.None;
        internal static int? _multiplayerSaveImportTargetSlot;
        internal static int? _preferredMultiplayerSaveSlot;
        internal static bool _forceMultiplayerSaveStore;
        internal static ControlLabel? _multiplayerSaveImportControlLabel;
        internal static string _multiplayerSaveDefaultTitle = string.Empty;
        internal static bool _hasCapturedMultiplayerSaveDefaultTitle;
        internal static bool _pendingSaveChoiceReflow;
        internal static MultiplayerSaveMenuKind _pendingSaveChoiceReflowKind = MultiplayerSaveMenuKind.None;

        internal static void InitializeMultiplayerSaveHooks()
        {
            if (_multiplayerSaveHooksAttached)
                return;

            Hook__Save.fileName += Hook__Save_fileName;
            Hook__Save.delete += HookStoryDelete;
            Hook_TitleScreen.onLeavingSaveMenu += Hook_TitleScreen_onLeavingSaveMenu;
            Hook__SaveChoice.__constructor__ += Hook__SaveChoice___constructor__;
            Hook_SaveChoice.onCopy += Hook_SaveChoice_onCopy;
            Hook_SaveChoice.onValidate += Hook_SaveChoice_onValidate;
            Hook_SaveChoice.onCancel += Hook_SaveChoice_onCancel;
            Hook_SaveChoice.onDelete += Hook_SaveChoice_onDelete;
            Hook_SaveChoice.onDispose += Hook_SaveChoice_onDispose;
            Hook_SaveChoice.update += Hook_SaveChoice_update;

            _multiplayerSaveHooksAttached = true;
        }

        internal static string GetMultiplayerSaveButtonLabel()
        {
            return FormatLocalized("Save: Slot {0}", ResolveSaveSlotNumber(null) + 1);
        }

        internal static void OpenMultiplayerSlotMenu(TitleScreen screen)
        {
            if (!TwinCells.Pairs.PairMode.Enabled && NetRef is { HasPairOffer: true } net)
                net.DeclinePair();
            var state = ReadSessionSnapshot();
            _multiplayerSaveMenuReturnRole = state.InHostStatusMenu
                ? NetRole.Host
                : state.InClientWaitingMenu
                    ? NetRole.Client
                    : state.Role;

            OpenSaveMenu(screen, MultiplayerSaveMenuKind.MultiplayerSlots);
        }

        internal static void OpenOriginalSaveImportMenu(TitleScreen screen)
        {
            OpenSaveMenu(screen, MultiplayerSaveMenuKind.OriginalSourceSelection);
        }

        internal static void OpenSaveMenu(TitleScreen screen, MultiplayerSaveMenuKind kind)
        {
            if (TwinCells.Pairs.PairMode.Enabled) throw new InvalidOperationException("Leave the pair before selecting a manual slot");
            _multiplayerSaveMenuKind = kind;
            _multiplayerSaveMenuOpening = true;
            _multiplayerSaveImportControlLabel = null;

            try
            {
                screen.saveMenu();
                screen.ShouldAutoHideConnectionUI(false);
            }
            catch (Exception ex)
            {
                _multiplayerSaveMenuKind = MultiplayerSaveMenuKind.None;
                _log?.Warning("[NetMod] Failed to open save menu {Kind}: {Message}", kind, ex.Message);
            }
            finally
            {
                _multiplayerSaveMenuOpening = false;
            }
        }

        internal static void Hook_TitleScreen_onLeavingSaveMenu(Hook_TitleScreen.orig_onLeavingSaveMenu orig, TitleScreen self)
        {
            var returnRole = _multiplayerSaveMenuReturnRole;

            _multiplayerSaveMenuKind = MultiplayerSaveMenuKind.None;
            _multiplayerSaveMenuOpening = false;
            _multiplayerSaveImportTargetSlot = null;
            _multiplayerSaveImportControlLabel = null;
            _pendingSaveChoiceReflow = false;
            _pendingSaveChoiceReflowKind = MultiplayerSaveMenuKind.None;

            orig(self);

            try
            {
                NotifyMultiplayerSaveSlotChanged();
            }
            catch { }

            _multiplayerSaveMenuReturnRole = NetRole.None;

            if (returnRole == NetRole.Host)
            {
                // The session can end while the chooser is open. Its lobby page must not come back without it.
                if (NetRef is { IsHost: true }) ShowHostStatusMenu(self);
                else ShowHostTransportMenu(self);
                self.ShouldAutoHideConnectionUI(true);
            }
            else if (returnRole == NetRole.Client)
            {
                if (NetRef is { IsHost: false }) ShowClientWaitingMenu(self);
                else ShowJoinTransportMenu(self);
                self.ShouldAutoHideConnectionUI(true);
            }
        }

        internal static void Hook__SaveChoice___constructor__(Hook__SaveChoice.orig___constructor__ orig, SaveChoice self, TitleScreen tween)
        {
            orig(self, tween);

            try
            {
                AttachSaveChoiceActionBridge(self);
                TryCaptureDefaultSaveTitle(self);

                // #17434 resets the native Copy label's visibility on every reflow.
                // Remove it once, before the indices change. Import owns its own label.
                if (IsMultiplayerSaveMenuOpen && GetControlLabel(self, 1) is { } copy)
                    self.fControlLabel.removeChild(copy);

                switch (_multiplayerSaveMenuKind)
                {
                    case MultiplayerSaveMenuKind.MultiplayerSlots:
                        ConfigureMultiplayerSaveChoice(self);
                        break;
                    case MultiplayerSaveMenuKind.OriginalSourceSelection:
                        ConfigureOriginalSourceSaveChoice(self);
                        break;
                }
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to customize save choice UI: {Message}", ex.Message);
            }
        }

        internal static void Hook_SaveChoice_onCopy(Hook_SaveChoice.orig_onCopy orig, SaveChoice self)
        {
            if (_multiplayerSaveMenuKind == MultiplayerSaveMenuKind.OriginalSourceSelection)
                return;

            if (_multiplayerSaveMenuKind != MultiplayerSaveMenuKind.MultiplayerSlots)
            {
                orig(self);
                return;
            }

            if (!TryBeginMultiplayerSaveImportSelection(self))
                return;
        }

        internal static void Hook_SaveChoice_onValidate(Hook_SaveChoice.orig_onValidate orig, SaveChoice self)
        {
            if (_multiplayerSaveMenuKind != MultiplayerSaveMenuKind.OriginalSourceSelection)
            {
                int? selectedMultiplayerSlot = null;
                if (_multiplayerSaveMenuKind == MultiplayerSaveMenuKind.MultiplayerSlots &&
                    TryGetSelectedSaveSlot(self, out var selectedSlot))
                {
                    TwinCells.Story.ManualStoryRuntime.BeforeSwitch(selectedSlot);
                    _preferredMultiplayerSaveSlot = selectedSlot;
                    selectedMultiplayerSlot = selectedSlot;
                }

                orig(self);
                if (selectedMultiplayerSlot.HasValue)
                {
                    SetCurrentSaveSlot(selectedMultiplayerSlot.Value);
                    NotifyMultiplayerSaveSlotChanged();
                }
                return;
            }

            if (!TryGetSelectedSourceSaveSlot(self, out var sourceSlot))
                return;
            if (_multiplayerSaveImportTargetSlot is not { } targetSlot)
                return;
            if (MultiplayerSlotHasSave(targetSlot))
                AskSaveQuestion(self, ReplaceQuestion(sourceSlot, targetSlot), () => ImportOriginalSave(self, sourceSlot, targetSlot));
            else
                ImportOriginalSave(self, sourceSlot, targetSlot);
        }

        private static void ImportOriginalSave(SaveChoice self, int sourceSlot, int targetSlot)
        {
            // The chooser can close or move on while the question is open.
            if (_multiplayerSaveMenuKind != MultiplayerSaveMenuKind.OriginalSourceSelection || _multiplayerSaveImportTargetSlot != targetSlot)
                return;
            if (!CopyOriginalSaveIntoMultiplayerSlot(sourceSlot, targetSlot))
            {
                AskSaveQuestion(self, ImportFailedText(targetSlot), null);
                return;
            }

            _preferredMultiplayerSaveSlot = targetSlot;
            SetCurrentSaveSlot(targetSlot);
            _multiplayerSaveImportTargetSlot = null;
            SwitchSaveChoiceStore(self, MultiplayerSaveMenuKind.MultiplayerSlots);
            // The cosmetics reload resolves Save.fileName synchronously for the destination slot.
            NotifyMultiplayerSaveSlotChanged();
        }

        internal static void Hook_SaveChoice_onCancel(Hook_SaveChoice.orig_onCancel orig, SaveChoice self)
        {
            if (_multiplayerSaveMenuKind != MultiplayerSaveMenuKind.OriginalSourceSelection)
            {
                orig(self);
                return;
            }

            _multiplayerSaveImportTargetSlot = null;
            SwitchSaveChoiceStore(self, MultiplayerSaveMenuKind.MultiplayerSlots);
        }

        internal static void Hook_SaveChoice_onDelete(Hook_SaveChoice.orig_onDelete orig, SaveChoice self)
        {
            if (_multiplayerSaveMenuKind == MultiplayerSaveMenuKind.OriginalSourceSelection)
                return;

            // This only opens the game's question. The co-op id goes with the file (HookStoryDelete), not when the player
            // answers No.
            orig(self);
        }

        internal static void Hook_SaveChoice_onDispose(Hook_SaveChoice.orig_onDispose orig, SaveChoice self)
        {
            try
            {
                orig(self);
            }
            finally
            {
                _multiplayerSaveMenuKind = MultiplayerSaveMenuKind.None;
                _multiplayerSaveMenuOpening = false;
                _multiplayerSaveImportTargetSlot = null;
                _multiplayerSaveImportControlLabel = null;
                _pendingSaveChoiceReflow = false;
                _pendingSaveChoiceReflowKind = MultiplayerSaveMenuKind.None;
            }
        }

        internal static void Hook_SaveChoice_update(Hook_SaveChoice.orig_update orig, SaveChoice self)
        {
            TryFlushPendingSaveChoiceReflow(self);
            EnsureCurrentSaveChoiceTitle(self);

            if (_multiplayerSaveMenuKind == MultiplayerSaveMenuKind.MultiplayerSlots)
            {
                var copyActionPressed = IsActionPressed(self?.controller, CopyActionCode);
                var literalXPressed = IsLiteralXPressed();

                if (self != null &&
                    (copyActionPressed || literalXPressed) &&
                    TryBeginMultiplayerSaveImportSelection(self))
                {
                    return;
                }
            }

            orig(self);
            if (self != null && _multiplayerSaveMenuKind == MultiplayerSaveMenuKind.MultiplayerSlots) RefreshImportControlLabel(self);
        }

        internal static dc.String Hook__Save_fileName(Hook__Save.orig_fileName orig, int? slot)
        {
            try
            {
                if (TwinCells.Pairs.PairMode.Enabled || ClosingClientWorld) return MakeHLString(GetMultiplayerSaveRelativeFilePath(slot));
                if (!ShouldUseMultiplayerSaveStore()) return orig(slot);
                TwinCells.Story.ManualStoryRuntime.Cold(ResolveSaveSlotNumber(slot));
                EnsureMultiplayerSaveFolderExists();
                return MakeHLString(GetMultiplayerSaveRelativeFilePath(slot));
            }
            catch (Exception ex)
            {
                StorageFailure(ex);
                return MakeHLString(TwinCells.Pairs.PairNativeIO.RefusedPath);
            }
        }

        private static void HookStoryDelete(Hook__Save.orig_delete orig, int? slot)
        {
            int deleted;
            try
            {
                if (TwinCells.Pairs.PairMode.Enabled) throw new InvalidOperationException("Cannot delete pair progress through slot API");
                if (!ShouldUseMultiplayerSaveStore()) { orig(slot); return; }
                deleted = ResolveSaveSlotNumber(slot);
                lock (TwinCells.Story.ManualStoryRuntime.Gate)
                    if (!TwinCells.Story.ManualStoryRuntime.Replaced(deleted, null)) orig(slot);
            }
            catch(Exception ex) { StorageFailure(ex); return; }
            MUser.ClearCoopId(deleted);
            _importLabelOccupied = null; // the same slot is selected, but now it is empty
            NotifyMultiplayerSaveSlotChanged();
        }

        internal static bool ShouldUseMultiplayerSaveStore()
        {
            if (ClosingClientWorld) return true;
            if (_multiplayerSaveMenuKind == MultiplayerSaveMenuKind.OriginalSourceSelection)
                return false;

            return _forceMultiplayerSaveStore || _role != NetRole.None || _multiplayerSaveMenuKind == MultiplayerSaveMenuKind.MultiplayerSlots || _multiplayerSaveMenuOpening;
        }

        internal static int ResolveSaveSlotNumber(int? slot)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return 0;
            if (slot.HasValue && slot.Value >= 0)
                return slot.Value;

            try
            {
                var current = dc.Main.Class.ME?.options?.curSlot;
                if (current.HasValue && current.Value >= 0)
                    return current.Value;
            }
            catch
            {
            }

            return 0;
        }

        internal static string GetSaveRootPath()
        {
            try
            {
                var saveRoot = dc.tool.File.Class.PATH?.ToString();
                if (!string.IsNullOrWhiteSpace(saveRoot))
                    return IOPath.GetFullPath(saveRoot);
            }
            catch
            {
            }

            try
            {
                return IOPath.GetFullPath("save");
            }
            catch
            {
                return IOPath.Combine(Environment.CurrentDirectory, "save");
            }
        }

        internal static string GetOriginalSaveRelativeFilePath(int? slot)
        {
            return $"user_{ResolveSaveSlotNumber(slot)}.dat";
        }

        internal static string GetMultiplayerSaveRelativeFilePath(int? slot)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return TwinCells.Pairs.PairMode.Current.Prefix + TwinCells.Pairs.PairStore.World;
            return $"{MultiplayerSaveFolderName}/user_{ResolveSaveSlotNumber(slot)}.dat";
        }

        internal static string GetAbsoluteSavePath(string relativePath)
        {
            var normalized = relativePath
                .Replace('/', IOPath.DirectorySeparatorChar)
                .Replace('\\', IOPath.DirectorySeparatorChar);

            return IOPath.GetFullPath(IOPath.Combine(GetSaveRootPath(), normalized));
        }

        internal static void EnsureMultiplayerSaveFolderExists()
        {
            IODirectory.CreateDirectory(GetAbsoluteSavePath(MultiplayerSaveFolderName));
        }

        internal static void ConfigureMultiplayerSaveChoice(SaveChoice self)
        {
            if (self == null)
                return;
            if (self.title != null)
                self.title.set_text(MakeHLString(ResolveSavedGamesTitle()));

            SetControlLabelVisible(self, 0, true);
            _importLabelOccupied = null;
            EnsureImportControlLabel(self);
            TrySelectPreferredMultiplayerSlot(self);
            self.fControlLabel?.reflow();
        }

        internal static void ConfigureOriginalSourceSaveChoice(SaveChoice self)
        {
            if (self == null)
                return;
            if (self.title != null)
                self.title.set_text(MakeHLString(Localize("Choose original save to copy")));

            SetControlLabelVisible(self, 0, false);
            _multiplayerSaveImportControlLabel?.set_visible(false);
            self.fControlLabel?.reflow();
        }

        internal static void SwitchSaveChoiceStore(SaveChoice self, MultiplayerSaveMenuKind kind)
        {
            if (self == null)
                return;

            _multiplayerSaveMenuKind = kind;
            _pendingSaveChoiceReflow = true;
            _pendingSaveChoiceReflowKind = kind;
            TryRebuildSaveChoice(self, kind);

            try
            {
                switch (kind)
                {
                    case MultiplayerSaveMenuKind.MultiplayerSlots:
                        ConfigureMultiplayerSaveChoice(self);
                        break;
                    case MultiplayerSaveMenuKind.OriginalSourceSelection:
                        ConfigureOriginalSourceSaveChoice(self);
                        break;
                }

                EnsureValidSaveChoiceSelection(self);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to switch save choice store to {Kind}: {Message}", kind, ex.Message);
            }
        }

        internal static void TryFlushPendingSaveChoiceReflow(SaveChoice self)
        {
            if (!_pendingSaveChoiceReflow || self == null)
                return;
            if (_pendingSaveChoiceReflowKind != MultiplayerSaveMenuKind.None &&
                _pendingSaveChoiceReflowKind != _multiplayerSaveMenuKind)
            {
                _pendingSaveChoiceReflow = false;
                _pendingSaveChoiceReflowKind = MultiplayerSaveMenuKind.None;
                return;
            }

            TryRebuildSaveChoice(self, _multiplayerSaveMenuKind);
        }

        internal static void TryRebuildSaveChoice(SaveChoice self, MultiplayerSaveMenuKind kind)
        {
            try
            {
                self.fSave?.reflow();
                _pendingSaveChoiceReflow = false;
                _pendingSaveChoiceReflowKind = MultiplayerSaveMenuKind.None;
            }
            catch (Exception ex)
            {
                if (!IsBenignSaveRebuildException(ex))
                    _log?.Warning("[NetMod] Failed to rebuild save choice for {Kind}: {Message}", kind, ex.Message);
            }
        }

        internal static void AttachSaveChoiceActionBridge(SaveChoice self)
        {
            var controller = self?.controller;
            if (controller == null)
                return;

            var previousOnActPressed = controller.onActPressed;
            controller.onActPressed = new HlAction<int, bool>((act, isKey) =>
            {
                previousOnActPressed?.Invoke(act, isKey);
                if (self != null)
                    HandleSaveChoiceActionPressed(self, act);
            });
        }

        internal static void HandleSaveChoiceActionPressed(SaveChoice self, int act)
        {
            if (act != CopyActionCode)
                return;
            if (_multiplayerSaveMenuKind != MultiplayerSaveMenuKind.MultiplayerSlots)
                return;

            try
            {
                TryBeginMultiplayerSaveImportSelection(self);
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to handle multiplayer save import action: {Message}", ex.Message);
            }
        }

        internal static bool TryBeginMultiplayerSaveImportSelection(SaveChoice self)
        {
            if (_multiplayerSaveMenuKind != MultiplayerSaveMenuKind.MultiplayerSlots)
                return false;
            // The delete question is open: its Yes must still mean the co-op slot under it, never a solo save.
            if (self?.controller is { } controller && !TwinCells.UI.CoopMenuInput.Owns(controller))
                return false;
            if (!TryResolveImportTargetSlot(self!, out var targetSlot))
                targetSlot = ResolveSaveSlotNumber(null);
            if (targetSlot < 0)
                targetSlot = 0;

            TwinCells.Story.ManualStoryRuntime.BeforeSwitch(targetSlot);
            _multiplayerSaveImportTargetSlot = targetSlot;
            _preferredMultiplayerSaveSlot = targetSlot;
            SwitchSaveChoiceStore(self!, MultiplayerSaveMenuKind.OriginalSourceSelection);
            return true;
        }

        internal static bool TryResolveImportTargetSlot(SaveChoice self, out int slot)
        {
            slot = 0;
            if (TryGetSelectedSaveSlot(self, out slot))
                return true;

            var curSaveId = self?.curSaveId;
            if (curSaveId.HasValue && curSaveId.Value >= 0)
            {
                slot = curSaveId.Value;
                return true;
            }

            try
            {
                var current = dc.Main.Class.ME?.options?.curSlot;
                if (current.HasValue && current.Value >= 0)
                {
                    slot = current.Value;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        internal static void TryCaptureDefaultSaveTitle(SaveChoice self)
        {
            if (_hasCapturedMultiplayerSaveDefaultTitle)
                return;
            if (_multiplayerSaveMenuKind == MultiplayerSaveMenuKind.OriginalSourceSelection)
                return;

            var title = self?.title?.rawText?.ToString();
            if (string.IsNullOrWhiteSpace(title))
                return;
            if (string.Equals(title, Localize("Choose original save to copy"), StringComparison.OrdinalIgnoreCase))
                return;

            _multiplayerSaveDefaultTitle = title;
            _hasCapturedMultiplayerSaveDefaultTitle = true;
        }

        internal static string ResolveSavedGamesTitle()
        {
            try
            {
                var localized = dc.Lang.Class.t?.get(MakeHLString(SavedGamesTitleLocalizationKey), null)?.ToString();
                if (!string.IsNullOrWhiteSpace(localized))
                {
                    _multiplayerSaveDefaultTitle = localized;
                    _hasCapturedMultiplayerSaveDefaultTitle = true;
                    return localized;
                }
            }
            catch
            {
            }

            return string.IsNullOrWhiteSpace(_multiplayerSaveDefaultTitle)
                ? Localize("Saved games")
                : _multiplayerSaveDefaultTitle;
        }

        internal static void EnsureCurrentSaveChoiceTitle(SaveChoice self)
        {
            var title = self?.title;
            if (title == null)
                return;

            try
            {
                switch (_multiplayerSaveMenuKind)
                {
                    case MultiplayerSaveMenuKind.OriginalSourceSelection:
                        if (!string.Equals(title.rawText?.ToString(), Localize("Choose original save to copy"), StringComparison.Ordinal))
                            title.set_text(MakeHLString(Localize("Choose original save to copy")));
                        break;
                    case MultiplayerSaveMenuKind.MultiplayerSlots:
                        if (string.Equals(title.rawText?.ToString(), Localize("Choose original save to copy"), StringComparison.OrdinalIgnoreCase))
                            title.set_text(MakeHLString(ResolveSavedGamesTitle()));
                        break;
                }
            }
            catch
            {
            }
        }

        internal static bool IsBenignSaveRebuildException(Exception ex)
        {
            var message = ex?.Message;
            return !string.IsNullOrEmpty(message) &&
                   message.IndexOf("Null access ._getCdObject", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool IsActionPressed(ControllerAccess? controllerAccess, int actionCode)
        {
            if (controllerAccess == null)
                return false;
            if (controllerAccess.manualLock)
                return false;

            var controller = controllerAccess.parent;
            if (controller == null)
                return false;
            if (controller.isLocked)
                return false;
            if (controller.exclusiveId != null && controller.exclusiveId != controllerAccess.id)
                return false;
            if (!(GetCurrentUnixTimeSeconds() >= controller.suspendTimer))
                return false;

            return IsPressed(controller, controller.get_bindings().padA, actionCode, isGamepad: true) ||
                   IsPressed(controller, controller.get_bindings().padB, actionCode, isGamepad: true) ||
                   IsPressed(controller, controller.get_bindings().padC, actionCode, isGamepad: true) ||
                   IsPressed(controller, controller.get_bindings().primary, actionCode, isGamepad: false) ||
                   IsPressed(controller, controller.get_bindings().secondary, actionCode, isGamepad: false) ||
                   IsPressed(controller, controller.get_bindings().third, actionCode, isGamepad: false);
        }

        internal static bool IsLiteralXPressed()
        {
            return Key.Class.isPressed.Invoke(LiteralKeyboardXKeyCode);
        }

        internal static bool IsPressed(Controller controller, ArrayBytes_Int? bindings, int actionCode, bool isGamepad)
        {
            var keyCode = GetBinding(bindings, actionCode);
            if (keyCode < 0)
                return false;

            if (isGamepad)
                return controller.padIsPressed(keyCode);

            return (controller.mode & Controller.Class.ENABLE_KEY) != 0 && Key.Class.isPressed.Invoke(keyCode);
        }

        internal static int GetBinding(ArrayBytes_Int? bindings, int actionCode)
        {
            if (bindings == null)
                return -1;
            if ((uint)actionCode >= (uint)bindings.length)
                return 0;

            return Marshal.ReadInt32(bindings.bytes, actionCode << 2);
        }

        internal static double GetCurrentUnixTimeSeconds()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        }

        internal static void EnsureValidSaveChoiceSelection(SaveChoice self)
        {
            if (self == null)
                return;
            var saves = self.saves;
            if (saves == null || saves.length <= 0)
                return;

            if (_multiplayerSaveMenuKind == MultiplayerSaveMenuKind.MultiplayerSlots)
            {
                TrySelectPreferredMultiplayerSlot(self);
                return;
            }

            var targetIndex = self.curSaveId;
            if (targetIndex < 0)
                targetIndex = 0;
            if (targetIndex >= saves.length)
                targetIndex = saves.length - 1;

            try
            {
                var instant = true;
                self.select(targetIndex, Ref<bool>.From(ref instant));
            }
            catch
            {
                self.curSaveId = targetIndex;
                self.moveSelection();
                self.fControlLabel?.reflow();
            }
        }

        internal static void EnsureImportControlLabel(SaveChoice self)
        {
            if (self?.fControlLabel == null)
                return;

            var existing = _multiplayerSaveImportControlLabel;
            if (existing == null || existing.parent != self.fControlLabel)
                existing = FindImportControlLabel(self);

            if (existing != null)
            {
                _multiplayerSaveImportControlLabel = existing;
                RemoveDuplicateImportControlLabels(self, existing);
                existing.set_visible(true);
                existing.tfLabel?.set_text(MakeHLString(ImportLabelText(self)));
                existing.reflow();
                self.fControlLabel.reflow();
                return;
            }

            var importLabel = new ControlLabel(CreateActionArray(CopyActionCode), MakeHLString(ImportLabelText(self)), null, null, null, null);
            importLabel.set_visible(true);
            importLabel.reflow();
            _multiplayerSaveImportControlLabel = importLabel;
            self.fControlLabel.addChild(importLabel);
            self.fControlLabel.reflow();
        }

        internal static ControlLabel? FindImportControlLabel(SaveChoice self)
        {
            var children = self?.fControlLabel?.children;
            if (children == null)
                return null;

            for (var i = 0; i < children.length; i++)
            {
                if (children.getDyn(i) is not ControlLabel label)
                    continue;

                if (IsImportLabel(label.tfLabel?.rawText?.ToString()))
                    return label;
            }

            return null;
        }

        internal static void RemoveDuplicateImportControlLabels(SaveChoice self, ControlLabel keep)
        {
            var controlParent = self?.fControlLabel;
            var children = controlParent?.children;
            if (children == null || controlParent == null)
                return;

            for (var i = children.length - 1; i >= 0; i--)
            {
                if (children.getDyn(i) is not ControlLabel label || ReferenceEquals(label, keep))
                    continue;

                if (!IsImportLabel(label.tfLabel?.rawText?.ToString()))
                    continue;

                controlParent.removeChild(label);
            }
        }

        internal static void SetControlLabelVisible(SaveChoice self, int index, bool visible)
        {
            var controlLabel = GetControlLabel(self, index);
            if (controlLabel == null)
                return;

            controlLabel.set_visible(visible);
            controlLabel.reflow();
        }

        internal static ControlLabel? GetControlLabel(SaveChoice self, int index)
        {
            var children = self?.fControlLabel?.children;
            if (children == null || index < 0 || index >= children.length)
                return null;

            // The raw HashlinkArray indexer yields HashlinkObject. getDyn (#71) unwraps its GameProxy.
            return children.getDyn(index) as ControlLabel;
        }

        internal static ArrayBytes_Int CreateActionArray(int actionCode)
        {
            var values = new ArrayBytes_Int();
            try
            {
                values.push(actionCode);
            }
            catch
            {
                values.pushDyn(actionCode);
            }

            return values;
        }

        internal static void TrySelectPreferredMultiplayerSlot(SaveChoice self)
        {
            if (self == null || !_preferredMultiplayerSaveSlot.HasValue)
                return;

            var targetSlot = _preferredMultiplayerSaveSlot.Value;
            var saves = self.saves;
            if (saves == null)
                return;

            if (targetSlot >= 0 && targetSlot < saves.length)
            {
                try
                {
                    var instant = true;
                    self.select(targetSlot, Ref<bool>.From(ref instant));
                }
                catch
                {
                    self.curSaveId = targetSlot;
                    self.moveSelection();
                    self.fControlLabel?.reflow();
                }

                return;
            }

            for (var i = 0; i < saves.length; i++)
            {
                if (saves.getDyn(i) is not SaveWindow window || window.si == null || window.si.index != targetSlot)
                    continue;

                try
                {
                    var instant = true;
                    self.select(i, Ref<bool>.From(ref instant));
                }
                catch
                {
                    self.curSaveId = i;
                }

                return;
            }
        }

        internal static bool TryGetSelectedSaveWindow(SaveChoice self, out SaveWindow? window)
        {
            window = null;
            if (self == null)
                return false;
            var saves = self.saves;
            if (saves == null)
                return false;

            var selectedIndex = self.curSaveId;
            if (selectedIndex < 0 || selectedIndex >= saves.length)
                return false;

            window = saves.getDyn(selectedIndex) as SaveWindow;
            return window != null;
        }

        internal static bool TryGetSelectedSaveSlot(SaveChoice self, out int slot)
        {
            slot = 0;
            if (TryGetSelectedSaveWindow(self, out var window) && window?.si != null)
            {
                slot = window.si.index;
                return slot >= 0;
            }

            return TryGetSelectedSaveIndex(self, out slot);
        }

        internal static bool TryGetSelectedSourceSaveSlot(SaveChoice self, out int slot)
        {
            slot = 0;
            if (TryGetSelectedSaveWindow(self, out var window) && window?.si != null)
            {
                if (!window.si.exists || !window.si.usable)
                    return false;

                slot = window.si.index;
                return slot >= 0;
            }

            if (!TryGetSelectedSaveIndex(self, out slot))
                return false;

            return dc.tool.File.Class.exists.Invoke(MakeHLString(GetOriginalSaveRelativeFilePath(slot)));
        }

        internal static bool TryGetSelectedSaveIndex(SaveChoice self, out int slot)
        {
            slot = 0;
            if (self == null)
                return false;
            var saves = self.saves;
            if (saves == null)
                return false;

            var selectedIndex = self.curSaveId;
            if (selectedIndex < 0 || selectedIndex >= saves.length)
                return false;

            slot = selectedIndex;
            return true;
        }

        internal static bool CopyOriginalSaveIntoMultiplayerSlot(int sourceSlot, int targetSlot)
        {
            _importKeptCopy = null;
            if (TwinCells.Pairs.PairMode.Enabled) return false;
            try
            {
                var sourceRelativePath = GetOriginalSaveRelativeFilePath(sourceSlot);
                if (!dc.tool.File.Class.exists.Invoke(MakeHLString(sourceRelativePath)))
                {
                    _log?.Warning("[NetMod] No original save found for multiplayer import: {Path}", GetAbsoluteSavePath(sourceRelativePath));
                    return false;
                }

                var sourceBytes = dc.tool.File.Class.getBytes.Invoke(MakeHLString(sourceRelativePath));
                if (sourceBytes == null)
                {
                    _log?.Warning("[NetMod] Failed to read original save for multiplayer import: {Path}", GetAbsoluteSavePath(sourceRelativePath));
                    return false;
                }

                EnsureMultiplayerSaveFolderExists();
                var targetRelativePath = GetMultiplayerSaveRelativeFilePath(targetSlot);
                lock (TwinCells.Story.ManualStoryRuntime.Gate)
                {
                    _importKeptCopy = BackUpMultiplayerSlot(targetSlot);
                    if (!TwinCells.Story.ManualStoryRuntime.Replaced(targetSlot, TwinCells.Story.V35StoryUsers.Copy(sourceBytes)))
                        dc.tool.File.Class.saveBytes.Invoke(MakeHLString(targetRelativePath), sourceBytes);
                }
                MUser.ClearCoopId(targetSlot);
                return true;
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to import original save into multiplayer slot: {Message}", ex.Message);
                return false;
            }
        }

        internal static bool MultiplayerSlotHasSave(int slot) =>
            dc.tool.File.Class.exists.Invoke(MakeHLString(GetMultiplayerSaveRelativeFilePath(slot)));

        // The co-op save that an import replaces. SaveGuard's .bak files rotate at the next launch, and no menu restores them.
        // The bytes come through the game's file layer because a save can also live in Steam Cloud. A failure stops the import.
        // False: the slot is empty and there is nothing to copy.
        internal static bool BackUpMultiplayerSlot(int slot)
        {
            var live = GetMultiplayerSaveRelativeFilePath(slot);
            if (!dc.tool.File.Class.exists.Invoke(MakeHLString(live)))
                return false;
            var bytes = dc.tool.File.Class.getBytes.Invoke(MakeHLString(live)) ??
                throw new System.IO.IOException("The co-op slot could not be read for its backup");
            WriteSlotBackup(slot, TwinCells.Story.V35StoryUsers.Copy(bytes));
            return true;
        }

        internal static void WriteSlotBackup(int slot, byte[] save)
        {
            var folder = GetAbsoluteSavePath(SaveBackupFolder);
            IODirectory.CreateDirectory(folder);
            var name = IOPath.Combine(folder, $"user_{slot}.{DateTime.Now:yyyyMMdd-HHmmss}");
            System.IO.File.WriteAllBytes(name + ".dat", save);
            var identity = IOPath.ChangeExtension(GetMultiplayerSaveLivePath(slot), ".coop.json");
            if (System.IO.File.Exists(identity))
                System.IO.File.Copy(identity, name + ".coop.json", overwrite: true);
            _log?.Information("[NetMod] Co-op slot {Slot} copied to {Path} before the import", slot + 1, name + ".dat");
        }

        private const string SaveBackupFolder = MultiplayerSaveFolderName + "/backup";

        private static string ReplaceQuestion(int sourceSlot, int targetSlot)
        {
            var saved = string.Empty;
            try
            {
                var live = GetMultiplayerSaveLivePath(targetSlot);
                if (System.IO.File.Exists(live))
                    saved = " (" + System.IO.File.GetLastWriteTime(live).ToString("yyyy-MM-dd HH:mm") + ")";
            }
            catch
            {
            }
            return SaveText(
                $"Co-op slot {targetSlot + 1} already has a save{saved}. Solo slot {sourceSlot + 1} will replace it: the unlocks and the run of that co-op slot are lost.\n\nA copy of the old save stays in {SaveBackupFolder} in the save folder.",
                $"В слоте кооператива {targetSlot + 1} уже есть сохранение{saved}. Одиночный слот {sourceSlot + 1} заменит его: открытия и забег этого слота пропадут.\n\nКопия старого сохранения останется в папке сохранений, в {SaveBackupFolder}.",
                $"合作槽位 {targetSlot + 1} 已有存档{saved}。单人槽位 {sourceSlot + 1} 将替换它：该合作槽位的解锁内容和进行中的游戏将丢失。\n\n旧存档的副本会保留在存档文件夹的 {SaveBackupFolder} 中。",
                $"La ranura cooperativa {targetSlot + 1} ya tiene una partida{saved}. La ranura individual {sourceSlot + 1} la reemplazará: se perderán los desbloqueos y la partida en curso de esa ranura cooperativa.\n\nUna copia de la partida anterior queda en {SaveBackupFolder}, en la carpeta de guardado.");
        }

        // Null: the last import stopped before it touched the slot. Otherwise it had begun to write, and the value says whether
        // the slot had a save that was copied first. A slot with a story folder finishes a write that has begun by itself
        // later (ManualStorySlot.FinishReplacement), and a plain slot can hold half a file.
        private static bool? _importKeptCopy;

        private static string ImportFailedText(int slot) => _importKeptCopy switch
        {
            null => SaveText(
                "The save was not copied. The co-op slot is unchanged. See the log for details.",
                "Сохранение не скопировано. Слот кооператива не изменён. Подробности в журнале.",
                "存档未复制。合作槽位没有改变。详情请查看日志。",
                "No se copió la partida. La ranura cooperativa no ha cambiado. Revisa el registro."),
            true => SaveText(
                $"The import did not finish. Co-op slot {slot + 1} can hold the old save, the new one or a damaged file.\n\nA copy of the old save is in {SaveBackupFolder} in the save folder. See the log for details.",
                $"Импорт не завершён. В слоте кооператива {slot + 1} может быть старое сохранение, новое или повреждённый файл.\n\nКопия старого сохранения лежит в папке сохранений, в {SaveBackupFolder}. Подробности в журнале.",
                $"导入未完成。合作槽位 {slot + 1} 中可能是旧存档、新存档或损坏的文件。\n\n旧存档的副本在存档文件夹的 {SaveBackupFolder} 中。详情请查看日志。",
                $"La importación no terminó. La ranura cooperativa {slot + 1} puede tener la partida anterior, la nueva o un archivo dañado.\n\nHay una copia de la partida anterior en {SaveBackupFolder}, en la carpeta de guardado. Revisa el registro."),
            false => SaveText(
                $"The import did not finish. Check co-op slot {slot + 1} before you play. See the log for details.",
                $"Импорт не завершён. Проверьте слот кооператива {slot + 1} перед игрой. Подробности в журнале.",
                $"导入未完成。游戏前请检查合作槽位 {slot + 1}。详情请查看日志。",
                $"La importación no terminó. Comprueba la ranura cooperativa {slot + 1} antes de jugar. Revisa el registro.")
        };

        // The neighbouring texts of the save chooser are in the packaged table in these languages too.
        private static string SaveText(string en, string ru, string zh, string es) =>
            LobbyText.Lang switch { "ru" => ru, "zh" => zh, "es" or "es-es" => es, _ => en };

        // The game's own question box: it takes the controls from the chooser and works with every input device.
        // No action: a message with one button.
        private static void AskSaveQuestion(SaveChoice self, string text, Action? onYes)
        {
            var yes = new HlAction(() =>
            {
                try { onYes?.Invoke(); }
                catch (Exception ex) { _log?.Warning("[NetMod] Save import failed: {Message}", ex.Message); }
            });
            _ = new Confirmation(self, MakeHLString(text), yes, onYes == null ? null! : new HlAction(() => { }),
                MakeHLString(onYes == null ? Localize("OK") : SaveText("Replace", "Заменить", "替换", "Reemplazar")), null!, null!);
        }

        private static bool? _importLabelOccupied;

        /// <summary>What the copy button does with the selected slot. An occupied slot is replaced, and the label says so.</summary>
        private static string ImportLabelText(SaveChoice self) => Occupied(self) ? ReplaceLabelText : Localize("Copy your save in that slot");

        private static bool Occupied(SaveChoice self) =>
            TryGetSelectedSaveWindow(self, out var window) && window?.si is { exists: true };

        private static string ReplaceLabelText => SaveText("Replace", "Заменить", "替换", "Reemplazar");

        private static bool IsImportLabel(string? text) => text != null &&
            (text == Localize("Copy your save in that slot") || text == ReplaceLabelText);

        private static void RefreshImportControlLabel(SaveChoice self)
        {
            if (_multiplayerSaveImportControlLabel is not { } label)
                return;
            bool occupied = Occupied(self);
            if (_importLabelOccupied == occupied) return;
            _importLabelOccupied = occupied;
            label.tfLabel?.set_text(MakeHLString(occupied ? ReplaceLabelText : Localize("Copy your save in that slot")));
            label.reflow();
            self.fControlLabel?.reflow();
        }

        internal static void SetCurrentSaveSlot(int slot)
        {
            if (TwinCells.Pairs.PairMode.Enabled) return;
            try
            {
                TwinCells.Story.ManualStoryRuntime.BeforeSwitch(slot);
                var options = dc.Main.Class.ME?.options;
                if (options == null)
                    return;

                options.curSlot = slot;
                options.save();
            }
            catch (Exception ex)
            {
                _log?.Warning("[NetMod] Failed to set multiplayer save slot {Slot}: {Message}", slot + 1, ex.Message);
            }
        }
    }
}
