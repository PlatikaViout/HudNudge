using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace HudNudge
{
    public unsafe sealed class HudLayoutController
    {
        private const uint SaveButtonNodeId = 16;
        private const int HudNodeIdMin = 20000;
        private const int HudNodeIdMax = 20100;
        private const int MinSnapNodeSize = 20;

        // How long an undo/redo waits for its element to be selected (seconds). Selecting can take
        // several frames, so this is a time rather than a frame count.
        private const double SelectTimeout = 1.0;

        // A native move without the mouse ends after the element stays put this long (seconds).
        private const double DragSettleDelay = 0.35;

        public bool IsHudLayoutOpen => Plugin.GameGui.GetAddonByName("_HudLayoutScreen") != nint.Zero;

        private readonly HudUndoHistory history = new();

        // HUD editor list ids (positions in the game's HUD layout table) by addon name, read once.
        private Dictionary<string, uint>? hudEditorIdsByAddonName;
        private PendingRestore? pendingRestore;

        // The selected element as last seen, and the start of a native move in progress.
        private HudElementRef? observedElement;
        private Vector2 observedPosition;
        private Vector2? dragStart;
        private double lastDragMoveTime;

        private bool wasLeftMouseDown;
        private bool wasHudLayoutOpen;

        // Moves made by undo/redo themselves are not recorded.
        private bool isRestoring;

        // A step waiting for its element to be selected still counts on its stack.
        public int UndoCount => history.UndoCount + (pendingRestore is { IsRedo: false } ? 1 : 0);
        public int RedoCount => history.RedoCount + (pendingRestore is { IsRedo: true } ? 1 : 0);

        /// <summary>Why the last undo/redo didn't happen, for the editor window; empty otherwise.</summary>
        public string HistoryMessage { get; private set; } = string.Empty;

        public int HistoryRestoreVersion { get; private set; }

        // Shown in /xllog with the log level set to Debug.
        private static void LogDebug(string message) => Plugin.Log.Debug(message);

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

        /// <summary>
        /// Moves the selected element and records the move as an undo step (not while undo/redo itself
        /// moves it). <paramref name="kind"/> decides what the step merges with.
        /// </summary>
        public void MoveSelected(int dx, int dy, HudMoveKind kind = HudMoveKind.Nudge)
        {
            if (dx == 0 && dy == 0)
                return;

            var screen = GetHudLayoutScreen();

            if (screen == null)
                return;

            if (!TryGetSelected(screen, out var info, out var unit))
                return;

            var now = Dalamud.Bindings.ImGui.ImGui.GetTime();

            // A native drag still in progress is its own step, before this one.
            FlushDrag(now);

            var hasFrom = TryGetSelectedState(out var element, out var from);

            MoveOverlayByDelta(screen, dx, dy);
            unit->SetPosition((short)(unit->X + dx), (short)(unit->Y + dy));
            MarkChanged(info);
            ActivateSaveButton();

            if (!hasFrom || !TryGetSelectedState(out _, out var to))
                return;

            // Our move, not the native editor's: don't let the tracker record it again.
            observedElement = element;
            observedPosition = to;

            if (!isRestoring)
                Record(new HudMove(element, from, to, kind), now);
        }

        public void ClickHudSave()
        {
            var window = GetHudLayoutWindow();

            if (window == null)
                return;

            window->FireCallbackInt(8);
        }

        /// <summary>Selects an element like picking it in the HUD editor's element list.</summary>
        private static bool SelectHudEditorElementById(uint hudId)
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

        /// <summary>
        /// The HUD editor list id of an addon: its position in the game's static HUD layout table.
        /// (Not its Hud sheet row, which the table also holds: the two only match for the first entries,
        /// hotbars 1-10 and the pet hotbar. Checked against the table in the game executable.)
        /// </summary>
        private bool TryGetHudEditorId(string addonName, out uint hudId)
        {
            if (hudEditorIdsByAddonName == null)
                hudEditorIdsByAddonName = ReadHudEditorIds();

            return hudEditorIdsByAddonName.TryGetValue(addonName, out hudId);
        }

        private static Dictionary<string, uint> ReadHudEditorIds()
        {
            var ids = new Dictionary<string, uint>(StringComparer.Ordinal);

            try
            {
                if (HudLayoutAddon.GetArrayPointer() == null)
                {
                    Plugin.Log.Warning("HUD layout addon table is not available; undo/redo can't select elements.");
                    return ids;
                }

                var table = HudLayoutAddon.GetSpan();

                for (var i = 0; i < table.Length; i++)
                {
                    if (!table[i].AddonName.HasValue)
                        continue;

                    var name = table[i].AddonName.ToString();

                    if (!string.IsNullOrWhiteSpace(name))
                        ids.TryAdd(name, (uint)i);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.Warning(ex, "Failed to read the HUD layout addon table.");
            }

            return ids;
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

        public bool SetSelectedScreenPosition(float x, float y, string anchor = "TopLeft", HudMoveKind kind = HudMoveKind.Nudge)
        {
            if (!TryGetSelectedOverlay(out _, out var node))
                return false;

            var targetX = x;
            var targetY = y;

            ApplyReverseAnchorOffset(anchor, node, ref targetX, ref targetY);

            var dx = (int)MathF.Round(targetX - node->X);
            var dy = (int)MathF.Round(targetY - node->Y);

            MoveSelected(dx, dy, kind);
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

        private static AtkResNode* FindNode(AtkResNode* node, uint id)
        {
            if (node == null)
                return null;

            if (node->NodeId == id)
                return node;

            for (var child = node->ChildNode; child != null; child = child->PrevSiblingNode)
            {
                var found = FindNode(child, id);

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
        /// Once per frame. Starts a fresh history each time the HUD editor opens (closing it saves or
        /// discards the changes, so old steps no longer match), finishes a pending undo/redo, and
        /// records moves made with the native editor.
        /// </summary>
        public void Update()
        {
            var isOpen = IsHudLayoutOpen;

            if (isOpen != wasHudLayoutOpen)
            {
                wasHudLayoutOpen = isOpen;
                ResetHistory(isOpen ? "HUD editor opened" : "HUD editor closed");
            }

            if (!isOpen)
                return;

            ContinuePendingRestore();
            TrackNativeMoves();
        }

        public void UndoLastMove() => StartRestore(false);

        public void RedoLastMove() => StartRestore(true);

        private void ResetHistory(string reason)
        {
            history.Clear();
            pendingRestore = null;
            observedElement = null;
            dragStart = null;
            HistoryMessage = string.Empty;
            LogDebug($"Undo history cleared: {reason}.");
        }

        private void StartRestore(bool isRedo)
        {
            if (!IsHudLayoutOpen || pendingRestore != null)
                return;

            FlushDrag(Dalamud.Bindings.ImGui.ImGui.GetTime());

            HudMove move;
            var taken = isRedo ? history.TryTakeRedo(out move) : history.TryTakeUndo(out move);

            if (!taken)
                return;

            HistoryMessage = string.Empty;

            if (IsSelected(move.Element))
            {
                Apply(move, isRedo);
                return;
            }

            // Select the element first; ContinuePendingRestore applies the move once it is selected.
            if (!TryGetHudEditorId(move.Element.Name, out var hudId) || !SelectHudEditorElementById(hudId))
            {
                FailRestore(move, isRedo);
                return;
            }

            pendingRestore = new PendingRestore(move, isRedo, Dalamud.Bindings.ImGui.ImGui.GetTime());
            LogDebug($"{Verb(isRedo)}: selecting {move.Element.Name} (list id {hudId}).");
        }

        private void ContinuePendingRestore()
        {
            if (pendingRestore is not { } pending)
                return;

            if (IsSelected(pending.Move.Element))
            {
                Apply(pending.Move, pending.IsRedo);
                return;
            }

            if (Dalamud.Bindings.ImGui.ImGui.GetTime() - pending.StartTime < SelectTimeout)
                return;

            var selected = TryGetSelectedState(out var other, out _) ? other.Name : "nothing";
            LogDebug($"{Verb(pending.IsRedo)}: {selected} is selected, not {pending.Move.Element.Name}.");
            pendingRestore = null;
            FailRestore(pending.Move, pending.IsRedo);
        }

        private void Apply(HudMove move, bool isRedo)
        {
            var target = isRedo ? move.To : move.From;
            bool moved;

            isRestoring = true;
            try
            {
                moved = SetSelectedScreenPosition(target.X, target.Y);
            }
            finally
            {
                isRestoring = false;
            }

            pendingRestore = null;

            if (!moved)
            {
                history.Return(move, isRedo);
                HistoryMessage = $"{Verb(isRedo)} failed: {move.Element.Name} could not be moved.";
                Plugin.Log.Warning(HistoryMessage);
                return;
            }

            history.Applied(move, isRedo);
            HistoryRestoreVersion++;
            LogDebug($"{Verb(isRedo)}: {move}. Undo left: {UndoCount}. Redo left: {RedoCount}.");
        }

        /// <summary>The element could not be selected: the step stays in the history for another try.</summary>
        private void FailRestore(HudMove move, bool isRedo)
        {
            history.Return(move, isRedo);
            HistoryMessage = $"Couldn't select {move.Element.Name}. Select it, then press {Verb(isRedo)} again.";
            Plugin.Log.Warning($"{Verb(isRedo)}: could not select {move.Element}.");
        }

        /// <summary>
        /// Records moves made with the native editor (dragging, its own keyboard moves) by watching the
        /// selected element's overlay. A drag is one step: it ends when the mouse is released or, for
        /// moves without the mouse, once the element has stayed put for a moment.
        /// </summary>
        private void TrackNativeMoves()
        {
            var now = Dalamud.Bindings.ImGui.ImGui.GetTime();
            var mouseDown = Dalamud.Bindings.ImGui.ImGui.IsMouseDown(Dalamud.Bindings.ImGui.ImGuiMouseButton.Left);
            var mouseReleased = wasLeftMouseDown && !mouseDown;
            wasLeftMouseDown = mouseDown;

            if (!TryGetSelectedState(out var element, out var position))
            {
                FlushDrag(now);
                observedElement = null;
                return;
            }

            if (observedElement is not { } previous || !previous.IsSame(element))
            {
                FlushDrag(now);
                observedElement = element;
                observedPosition = position;
                return;
            }

            // Selection jumps while an undo selects its element aren't moves. (Our own moves update the
            // observed position themselves, in MoveSelected.)
            if (pendingRestore != null)
            {
                observedPosition = position;
                return;
            }

            if (Vector2.DistanceSquared(observedPosition, position) >= 0.01f)
            {
                dragStart ??= observedPosition;
                lastDragMoveTime = now;
                observedPosition = position;
            }

            if (dragStart.HasValue && (mouseReleased || (!mouseDown && now - lastDragMoveTime >= DragSettleDelay)))
                FlushDrag(now);
        }

        private void FlushDrag(double now)
        {
            if (dragStart is not { } start || observedElement is not { } element)
            {
                dragStart = null;
                return;
            }

            dragStart = null;
            Record(new HudMove(element, start, observedPosition, HudMoveKind.Drag), now);
        }

        private void Record(HudMove move, double now)
        {
            if (history.Record(move, now))
            {
                HistoryMessage = string.Empty;
                LogDebug($"Undo step: {move}. Undo count: {UndoCount}.");
            }
        }

        private bool IsSelected(HudElementRef element)
            => TryGetSelectedState(out var selected, out _) && selected.IsSame(element);

        private static bool TryGetSelectedState(out HudElementRef element, out Vector2 position)
        {
            element = default;
            position = default;

            if (!TryGetSelectedOverlay(out var unit, out var node))
                return false;

            element = new HudElementRef(unit->Id, unit->NameString);
            position = new Vector2(node->X, node->Y);
            return true;
        }

        private static string Verb(bool isRedo) => isRedo ? "Redo" : "Undo";

        private sealed record PendingRestore(HudMove Move, bool IsRedo, double StartTime);
    }
}
