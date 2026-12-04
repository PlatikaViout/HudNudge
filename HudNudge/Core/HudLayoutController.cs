using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace HudNudge
{
    public readonly record struct HudEditorElement(uint Id, string AddonName);

    public readonly record struct HudUndoEntry(
        Vector2 Position,
        uint NodeId,
        ushort AddonId,
        string Name);

    public unsafe sealed class HudLayoutController
    {
        private const uint SaveButtonNodeId = 16;
        private const int HudNodeIdMin = 20000;
        private const int HudNodeIdMax = 20100;
        private const int MinSnapNodeSize = 20;
        private const int MaxUndoHistory = 100;
        private const int UndoRestoreMaxWaitFrames = 30;
        private const double VanillaMoveSettleDelay = 0.35;

        public bool IsHudLayoutOpen => Plugin.GameGui.GetAddonByName("_HudLayoutScreen") != nint.Zero;

        private readonly List<HudUndoEntry> undoHistory = new();
        private readonly List<HudUndoEntry> redoHistory = new();
        private string lastUndoReason = string.Empty;
        private List<HudEditorElement>? hudEditorElements;
        private Dictionary<string, uint>? hudEditorIdsByAddonName;
        private HudUndoEntry? pendingUndoRestore;
        private bool pendingUndoRestoreIsRedo;
        private HudUndoEntry? lastObservedEntry;
        private HudUndoEntry? pendingVanillaMoveStart;
        private HudUndoEntry? pendingVanillaMoveLatest;
        private int pendingUndoRestoreWaitFrames;
        private double lastVanillaMoveTime;
        private bool wasLeftMouseDown;
        private bool isRestoringUndo;
        private bool suppressNextObservedMovement;

        public int UndoCount => undoHistory.Count + (pendingUndoRestore.HasValue ? 1 : 0);
        public int RedoCount => redoHistory.Count;
        public bool LogHudNudgeDebugActions { get; set; }
        public int HistoryRestoreVersion { get; private set; }

        /// <summary>
        /// HUD editor list entries, read once from the game's static HUD layout addon table.
        /// The editor's list IDs are the rows of the Hud sheet, which this table maps to addon names.
        /// </summary>
        public IReadOnlyList<HudEditorElement> HudEditorElements
        {
            get
            {
                EnsureHudEditorElements();
                return hudEditorElements!;
            }
        }

        private void LogDebug(string message)
        {
            if (LogHudNudgeDebugActions)
                Plugin.Log.Information(message);
        }

        public void OpenHudLayoutEditor()
        {
            var agent = AgentHUDLayout.Instance();

            if (agent == null)
            {
                LogDebug("HUD layout agent is not available.");
                return;
            }

            agent->Show();
        }

        public void HandleCommand(string args)
        {
            args = args.Trim();

            if (args.Equals("save", StringComparison.OrdinalIgnoreCase))
            {
                ClickHudSave();
                return;
            }

            if (args.Equals("undo", StringComparison.OrdinalIgnoreCase))
            {
                UndoLastMove();
                return;
            }

            if (args.Equals("redo", StringComparison.OrdinalIgnoreCase))
            {
                RedoLastMove();
                return;
            }

            var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (parts.Length == 3
                && (parts[0].Equals("move", StringComparison.OrdinalIgnoreCase)
                    || parts[0].Equals("delta", StringComparison.OrdinalIgnoreCase))
                && int.TryParse(parts[1], out var dx)
                && int.TryParse(parts[2], out var dy))
            {
                MoveSelected(dx, dy);
                return;
            }

            if (parts.Length == 3
                && (parts[0].Equals("position", StringComparison.OrdinalIgnoreCase)
                    || parts[0].Equals("pos", StringComparison.OrdinalIgnoreCase)
                    || parts[0].Equals("set", StringComparison.OrdinalIgnoreCase))
                && int.TryParse(parts[1], out var x)
                && int.TryParse(parts[2], out var y))
            {
                SetSelectedScreenPosition(x, y);
            }
        }

        public void MoveSelected(int dx, int dy)
        {
            if (dx == 0 && dy == 0)
                return;

            var screen = GetHudLayoutScreen();

            if (screen == null)
                return;

            if (!TryGetSelected(screen, out var info, out var unit))
                return;

            RecordUndoSnapshot();
            MoveOverlayByDelta(screen, dx, dy);
            unit->SetPosition((short)(unit->X + dx), (short)(unit->Y + dy));
            suppressNextObservedMovement = true;
            MarkChanged(info);
            ActivateSaveButton();
        }

        public void ClickHudSave()
        {
            var window = GetHudLayoutWindow();

            if (window == null)
                return;

            window->FireCallbackInt(8);
        }

        public bool SelectHudEditorElementById(uint hudId)
        {
            var window = GetHudLayoutCallbackWindow();

            if (window == null)
                return false;

            var values = stackalloc AtkValue[2];
            values[0].SetInt(3);
            values[1].SetInt((int)hudId);
            window->FireCallback(2, values, true);
            return true;
        }

        private bool TrySelectHudEditorElementByName(string addonName)
        {
            EnsureHudEditorElements();

            if (!hudEditorIdsByAddonName!.TryGetValue(addonName, out var hudId))
                return false;

            return SelectHudEditorElementById(hudId);
        }

        private void EnsureHudEditorElements()
        {
            if (hudEditorElements != null)
                return;

            hudEditorElements = new List<HudEditorElement>();
            hudEditorIdsByAddonName = new Dictionary<string, uint>(StringComparer.Ordinal);

            try
            {
                if (HudLayoutAddon.GetArrayPointer() == null)
                {
                    Plugin.Log.Warning("HUD layout addon table is not available; undo/redo will select elements by clicking them.");
                    return;
                }

                foreach (ref readonly var entry in HudLayoutAddon.GetSpan())
                {
                    if (!entry.AddonName.HasValue)
                        continue;

                    var name = entry.AddonName.ToString();

                    if (string.IsNullOrWhiteSpace(name) || !hudEditorIdsByAddonName.TryAdd(name, entry.HudRowId))
                        continue;

                    hudEditorElements.Add(new HudEditorElement(entry.HudRowId, name));
                }

                hudEditorElements.Sort((a, b) => a.Id != b.Id
                                                      ? a.Id.CompareTo(b.Id)
                                                      : string.CompareOrdinal(a.AddonName, b.AddonName));
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Failed to read the HUD layout addon table.");
            }
        }

        public bool TryGetHudLayoutWindowBounds(out Vector2 pos, out Vector2 size)
        {
            pos = default;
            size = default;

            var window = GetHudLayoutWindow();

            if (window == null || window->RootNode == null)
                return false;

            var node = window->RootNode;
            var scale = node->ScaleX;

            pos = new Vector2(window->X, window->Y);
            size = new Vector2(node->Width * scale, node->Height * scale);

            return true;
        }

        public bool SetHudLayoutWindowPosition(Vector2 pos)
        {
            var window = GetHudLayoutWindow();

            if (window == null)
                return false;

            var x = (short)Math.Clamp((int)MathF.Round(pos.X), short.MinValue, short.MaxValue);
            var y = (short)Math.Clamp((int)MathF.Round(pos.Y), short.MinValue, short.MaxValue);
            window->SetPosition(x, y);
            return true;
        }

        public (int width, int height) GetScreenDimensions()
        {
            var screen = GetHudLayoutScreen();
            if (screen == null || screen->RootNode == null)
                return (0, 0);

            var scale = screen->RootNode->ScaleX;
            return (
                       (int)(screen->RootNode->Width * scale),
                       (int)(screen->RootNode->Height * scale)
                   );
        }

        public bool TryGetSelectedScreenPosition(string anchor, out string name, out float screenX, out float screenY)
        {
            name = string.Empty;
            screenX = 0;
            screenY = 0;

            if (!TryGetSelectedOverlay(out var unit, out var node))
                return false;

            name = unit->NameString;
            screenX = node->X;
            screenY = node->Y;

            ApplyAnchorOffset(anchor, node, ref screenX, ref screenY);

            return true;
        }

        public bool SetSelectedScreenPosition(float x, float y, string anchor = "TopLeft")
        {
            if (!TryGetSelectedOverlay(out _, out var node))
                return false;

            var targetX = x;
            var targetY = y;

            ApplyReverseAnchorOffset(anchor, node, ref targetX, ref targetY);

            var dx = (int)MathF.Round(targetX - node->X);
            var dy = (int)MathF.Round(targetY - node->Y);

            MoveSelected(dx, dy);
            return true;
        }

        public bool TryGetSelectedBounds(out HudSnapRect rect)
        {
            rect = default;

            if (!TryGetSelectedOverlay(out var unit, out var node))
                return false;

            rect = new HudSnapRect(
                unit->NameString,
                node->X,
                node->Y,
                node->Width,
                node->Height);

            return true;
        }

        public bool TryGetSelectedNodeId(out uint nodeId)
        {
            nodeId = 0;

            if (!TryGetSelectedOverlay(out _, out var node))
                return false;

            nodeId = node->NodeId;
            return true;
        }

        public IReadOnlyList<HudSnapRect> GetVisibleHudElementBounds()
        {
            var result = new List<HudSnapRect>();
            var screen = GetHudLayoutScreen();

            if (screen == null || screen->RootNode == null)
                return result;

            var selectedNode = screen->SelectedOverlayNode == null
                                   ? null
                                   : &screen->SelectedOverlayNode->AtkResNode;

            CollectBounds(screen->RootNode, result, selectedNode);

            return result;
        }

        private static AddonHudLayoutScreen* GetHudLayoutScreen()
        {
            var ptr = Plugin.GameGui.GetAddonByName("_HudLayoutScreen");
            return ptr == nint.Zero ? null : (AddonHudLayoutScreen*)ptr.Address;
        }

        private static AtkUnitBase* GetHudLayoutWindow()
        {
            var ptr = Plugin.GameGui.GetAddonByName("_HudLayoutWindow");
            return ptr == nint.Zero ? null : (AtkUnitBase*)ptr.Address;
        }

        private static AtkUnitBase* GetHudLayoutCallbackWindow()
        {
            var ptr = Plugin.GameGui.GetAddonByName("HudLayout");
            if (ptr != nint.Zero)
                return (AtkUnitBase*)ptr.Address;

            return GetHudLayoutWindow();
        }

        private static bool TryGetSelected(
            AddonHudLayoutScreen* screen,
            out MoveableAddonInfoStruct* info,
            out AtkUnitBase* unit)
        {
            info = screen->SelectedAddon;
            unit = info == null ? null : info->SelectedAtkUnit;

            return unit != null;
        }

        private static bool TryGetSelectedOverlay(out AtkUnitBase* unit, out AtkResNode* node)
        {
            unit = null;
            node = null;

            var screen = GetHudLayoutScreen();

            if (screen == null)
                return false;

            if (!TryGetSelected(screen, out _, out unit))
                return false;

            if (screen->SelectedOverlayNode == null)
                return false;

            node = &screen->SelectedOverlayNode->AtkResNode;
            return true;
        }

        private static void MoveOverlayByDelta(AddonHudLayoutScreen* screen, int dx, int dy)
        {
            if (screen->SelectedOverlayNode == null)
                return;

            var node = &screen->SelectedOverlayNode->AtkResNode;
            node->SetPositionFloat(node->X + dx, node->Y + dy);
        }

        private static void MarkChanged(MoveableAddonInfoStruct* info)
        {
            info->PositionHasChanged = 1;

            var agent = AgentHUDLayout.Instance();

            if (agent != null)
                agent->NeedToSave = true;
        }

        private static void ActivateSaveButton()
        {
            var window = GetHudLayoutWindow();

            if (window == null || window->RootNode == null)
                return;

            var node = FindNode(window->RootNode, SaveButtonNodeId);

            if (node == null || (int)node->Type != 1001)
                return;

            var component = ((AtkComponentNode*)node)->Component;

            if (component == null)
                return;

            component->SetEnabledState(true);
        }

        private static void ApplyAnchorOffset(string anchor, AtkResNode* node, ref float x, ref float y)
        {
            switch (anchor)
            {
                case "TopRight":
                    x += node->Width;
                    break;

                case "BottomLeft":
                    y += node->Height;
                    break;

                case "BottomRight":
                    x += node->Width;
                    y += node->Height;
                    break;

                case "Center":
                    x += node->Width / 2f;
                    y += node->Height / 2f;
                    break;
            }
        }

        private static void ApplyReverseAnchorOffset(string anchor, AtkResNode* node, ref float x, ref float y)
        {
            switch (anchor)
            {
                case "TopRight":
                    x -= node->Width;
                    break;

                case "BottomLeft":
                    y -= node->Height;
                    break;

                case "BottomRight":
                    x -= node->Width;
                    y -= node->Height;
                    break;

                case "Center":
                    x -= node->Width / 2f;
                    y -= node->Height / 2f;
                    break;
            }
        }

        private static AtkResNode* FindNode(AtkResNode* node, uint id, bool visibleHudElementOnly = false)
        {
            if (node == null)
                return null;

            if (node->NodeId == id && (!visibleHudElementOnly || IsVisibleHudElement(node)))
                return node;

            for (var child = node->ChildNode; child != null; child = child->PrevSiblingNode)
            {
                var found = FindNode(child, id, visibleHudElementOnly);

                if (found != null)
                    return found;
            }

            return null;
        }

        private static void CollectBounds(AtkResNode* node, List<HudSnapRect> result, AtkResNode* selectedNode)
        {
            if (node == null)
                return;

            if (node != selectedNode && IsVisibleHudElement(node))
            {
                result.Add(new HudSnapRect(
                               $"node_{node->NodeId}",
                               node->X,
                               node->Y,
                               node->Width,
                               node->Height));
            }

            for (var child = node->ChildNode; child != null; child = child->PrevSiblingNode)
                CollectBounds(child, result, selectedNode);
        }

        private static bool IsVisibleHudElement(AtkResNode* node)
        {
            return node->IsVisible()
                   && node->Width > MinSnapNodeSize
                   && node->Height > MinSnapNodeSize
                   && node->NodeId >= HudNodeIdMin
                   && node->NodeId <= HudNodeIdMax;
        }

        /// <summary>
        /// Fallback selection for elements missing from the HUD layout addon table:
        /// clicks the center of the element's overlay in the HUD layout screen.
        /// </summary>
        private bool TryClickHudElementOverlay(uint nodeId)
        {
            if (nodeId < HudNodeIdMin || nodeId > HudNodeIdMax)
                return false;

            var screen = GetHudLayoutScreen();

            if (screen == null || screen->RootNode == null)
                return false;

            var node = FindNode(screen->RootNode, nodeId, true);

            if (node == null)
                return false;

            var centerX = (int)MathF.Round(node->X + node->Width / 2f);
            var centerY = (int)MathF.Round(node->Y + node->Height / 2f);

            Plugin.ClickScreenPosition(centerX, centerY);
            LogDebug($"Clicked HUD overlay node {nodeId} at ({centerX}, {centerY}).");
            return true;
        }

        public void UndoLastMove()
        {
            if (pendingUndoRestore.HasValue)
            {
                RestorePosition(pendingUndoRestore.Value, pendingUndoRestoreIsRedo);
                return;
            }

            if (undoHistory.Count == 0)
                return;

            var entry = undoHistory[^1];
            undoHistory.RemoveAt(undoHistory.Count - 1);
            lastUndoReason = string.Empty;
            RestorePosition(entry, false);
        }

        public void RedoLastMove()
        {
            if (redoHistory.Count == 0)
                return;

            var entry = redoHistory[^1];
            redoHistory.RemoveAt(redoHistory.Count - 1);
            RestorePosition(entry, true);
        }

        public void ContinuePendingUndoRestore()
        {
            if (!pendingUndoRestore.HasValue)
                return;

            var entry = pendingUndoRestore.Value;
            if (TryGetSelectedOverlay(out var selectedUnit, out _)
                && IsSameHudElement(entry, selectedUnit))
            {
                RestorePosition(entry, pendingUndoRestoreIsRedo);
                pendingUndoRestoreWaitFrames = 0;
                return;
            }

            pendingUndoRestoreWaitFrames++;
            if (pendingUndoRestoreWaitFrames > UndoRestoreMaxWaitFrames)
            {
                LogDebug($"Undo restore timed out waiting for {entry.Name}.");
                pendingUndoRestore = null;
                pendingUndoRestoreIsRedo = false;
                pendingUndoRestoreWaitFrames = 0;
            }
        }

        public void UpdateExternalMovementTracking()
        {
            var now = Dalamud.Bindings.ImGui.ImGui.GetTime();
            var isLeftMouseDown = Dalamud.Bindings.ImGui.ImGui.IsMouseDown(Dalamud.Bindings.ImGui.ImGuiMouseButton.Left);
            var leftMouseReleased = wasLeftMouseDown && !isLeftMouseDown;
            wasLeftMouseDown = isLeftMouseDown;

            if (!TryCreateUndoEntry(out var current))
            {
                FlushPendingVanillaMove();
                lastObservedEntry = null;
                suppressNextObservedMovement = false;
                return;
            }

            if (!lastObservedEntry.HasValue || !IsSameUndoTarget(lastObservedEntry.Value, current))
            {
                FlushPendingVanillaMove();
                lastObservedEntry = current;
                suppressNextObservedMovement = false;
                return;
            }

            var previous = lastObservedEntry.Value;
            if (Vector2.DistanceSquared(previous.Position, current.Position) < 0.01f)
            {
                if (pendingVanillaMoveStart.HasValue
                    && (leftMouseReleased || now - lastVanillaMoveTime >= VanillaMoveSettleDelay))
                {
                    FlushPendingVanillaMove();
                }

                return;
            }

            if (suppressNextObservedMovement || isRestoringUndo)
            {
                suppressNextObservedMovement = false;
                lastObservedEntry = current;
                return;
            }

            pendingVanillaMoveStart ??= previous;
            pendingVanillaMoveLatest = current;
            lastVanillaMoveTime = now;
            lastObservedEntry = current;

            if (leftMouseReleased)
                FlushPendingVanillaMove();
        }

        private void RecordUndoSnapshot()
        {
            FlushPendingVanillaMove();

            if (isRestoringUndo || !TryCreateUndoEntry(out var entry))
                return;

            RecordUndoEntry(entry, "HudNudge move", true);
        }

        private void FlushPendingVanillaMove()
        {
            if (!pendingVanillaMoveStart.HasValue)
                return;

            var start = pendingVanillaMoveStart.Value;
            var latest = pendingVanillaMoveLatest ?? start;
            pendingVanillaMoveStart = null;
            pendingVanillaMoveLatest = null;

            if (Vector2.DistanceSquared(start.Position, latest.Position) < 0.01f)
                return;

            RecordUndoEntry(start, "vanilla move", false);
        }

        private void RecordUndoEntry(HudUndoEntry entry, string reason, bool skipSameTarget)
        {
            if (skipSameTarget
                && undoHistory.Count > 0
                && lastUndoReason == reason
                && IsSameUndoTarget(undoHistory[^1], entry))
            {
                return;
            }

            PushUndoEntry(entry, reason, true);
        }

        private void PushUndoEntry(HudUndoEntry entry, string reason, bool clearRedo)
        {
            undoHistory.Add(entry);
            lastUndoReason = reason;

            if (clearRedo)
                redoHistory.Clear();

            if (undoHistory.Count > MaxUndoHistory)
                undoHistory.RemoveAt(0);

            LogDebug($"Undo write ({reason}): {FormatUndoEntry(entry)}. Undo count: {UndoCount}.");
        }

        private void PushRedoEntry(HudUndoEntry entry)
        {
            redoHistory.Add(entry);

            if (redoHistory.Count > MaxUndoHistory)
                redoHistory.RemoveAt(0);
        }

        private static bool IsSameUndoTarget(HudUndoEntry left, HudUndoEntry right)
        {
            if (left.AddonId == right.AddonId && left.AddonId != 0)
                return true;

            return left.Name.Equals(right.Name, StringComparison.Ordinal);
        }

        private bool TryCreateUndoEntry(out HudUndoEntry entry)
        {
            entry = default;

            if (!TryGetSelectedOverlay(out var unit, out var node))
                return false;

            entry = new HudUndoEntry(
                new Vector2(node->X, node->Y),
                node->NodeId,
                unit->Id,
                unit->NameString);
            return true;
        }

        private void RestorePosition(HudUndoEntry entry, bool isRedo)
        {
            if (TryGetSelectedOverlay(out var selectedUnit, out _)
                && IsSameHudElement(entry, selectedUnit))
            {
                if (TryCreateUndoEntry(out var inverseEntry))
                {
                    if (isRedo)
                        PushUndoEntry(inverseEntry, "redo inverse", false);
                    else
                        PushRedoEntry(inverseEntry);
                }

                isRestoringUndo = true;
                SetSelectedScreenPosition(entry.Position.X, entry.Position.Y);
                isRestoringUndo = false;
                pendingUndoRestore = null;
                pendingUndoRestoreIsRedo = false;
                HistoryRestoreVersion++;
                LogDebug($"{(isRedo ? "Redo" : "Undo")}: restored {FormatUndoEntry(entry)}. Undo left: {UndoCount}. Redo left: {RedoCount}.");
                return;
            }

            // The target is not selected yet: select it, then finish the restore in ContinuePendingUndoRestore.
            pendingUndoRestore = entry;
            pendingUndoRestoreIsRedo = isRedo;
            pendingUndoRestoreWaitFrames = 0;

            if (TrySelectHudEditorElementByName(entry.Name))
            {
                LogDebug($"{(isRedo ? "Redo" : "Undo")}: selecting {entry.Name} in the HUD editor list.");
            }
            else if (!TryClickHudElementOverlay(entry.NodeId))
            {
                LogDebug($"{(isRedo ? "Redo" : "Undo")}: could not select {entry.Name}.");
            }
        }

        private static bool IsSameHudElement(HudUndoEntry entry, AtkUnitBase* unit)
        {
            if (entry.AddonId != 0 && unit->Id == entry.AddonId)
                return true;

            return unit->NameString.Equals(entry.Name, StringComparison.Ordinal);
        }

        private static string FormatUndoEntry(HudUndoEntry entry)
            => $"{entry.Name} (addon {entry.AddonId}, node {entry.NodeId}) at ({entry.Position.X}, {entry.Position.Y})";
    }
}
