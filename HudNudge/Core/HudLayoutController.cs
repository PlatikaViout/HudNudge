using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace HudNudge
{
    /// <summary>
    /// An entry of the game's HUD layout table: the addon, its Hud sheet row, and its position in the
    /// table. One of the two numbers is the id the HUD editor list selects it by.
    /// </summary>
    public readonly record struct HudEditorElement(uint Id, string AddonName, int TableIndex);

    public unsafe sealed class HudLayoutController
    {
        private const uint SaveButtonNodeId = 16;
        private const int HudNodeIdMin = 20000;
        private const int HudNodeIdMax = 20100;
        private const int MinSnapNodeSize = 20;

        // How long to wait for a selection to show before trying the next way.
        private const int ListSelectWaitFrames = 8;
        private const int ClickSelectWaitFrames = 12;

        // A native move without the mouse ends after the element stays put this long (seconds).
        private const double DragSettleDelay = 0.35;

        public bool IsHudLayoutOpen => Plugin.GameGui.GetAddonByName("_HudLayoutScreen") != nint.Zero;

        private readonly HudUndoHistory history = new();
        private List<HudEditorElement>? hudEditorElements;
        private Dictionary<string, HudEditorElement>? hudEditorElementsByName;

        // Which id the HUD editor list turned out to select by (ListRowId until seen otherwise).
        private SelectMethod listIdMethod = SelectMethod.ListRowId;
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

        private bool TryGetHudEditorElement(string addonName, out HudEditorElement element)
        {
            EnsureHudEditorElements();
            return hudEditorElementsByName!.TryGetValue(addonName, out element);
        }

        private void EnsureHudEditorElements()
        {
            if (hudEditorElements != null)
                return;

            hudEditorElements = new List<HudEditorElement>();
            hudEditorElementsByName = new Dictionary<string, HudEditorElement>(StringComparer.Ordinal);

            try
            {
                if (HudLayoutAddon.GetArrayPointer() == null)
                {
                    Plugin.Log.Warning("HUD layout addon table is not available; undo/redo will select elements by clicking them.");
                    return;
                }

                var table = HudLayoutAddon.GetSpan();

                for (var i = 0; i < table.Length; i++)
                {
                    ref readonly var entry = ref table[i];

                    if (!entry.AddonName.HasValue)
                        continue;

                    var name = entry.AddonName.ToString();
                    var element = new HudEditorElement(entry.HudRowId, name, i);

                    if (string.IsNullOrWhiteSpace(name) || !hudEditorElementsByName.TryAdd(name, element))
                        continue;

                    hudEditorElements.Add(element);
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
            pendingRestore = new PendingRestore(move, isRedo, BuildSelectAttempts(move.Element));
            NextSelectAttempt();
        }

        /// <summary>
        /// Ways to select an element, best first. The HUD editor list is told which entry to select with
        /// an id. The game's HUD layout table has two candidates for that id (its Hud sheet row and its
        /// position in the table); whichever is seen to work is tried first from then on. Clicking the
        /// element's overlay comes last, as it only works when the element is visible and not covered.
        /// </summary>
        private Queue<SelectAttempt> BuildSelectAttempts(HudElementRef element)
        {
            var attempts = new List<SelectAttempt>();

            if (TryGetHudEditorElement(element.Name, out var listEntry))
            {
                var byRow = new SelectAttempt(SelectMethod.ListRowId, listEntry.Id);
                var byIndex = new SelectAttempt(SelectMethod.ListTableIndex, (uint)listEntry.TableIndex);

                if (byRow.Value == byIndex.Value)
                {
                    attempts.Add(byRow);
                }
                else if (listIdMethod == SelectMethod.ListTableIndex)
                {
                    attempts.Add(byIndex);
                    attempts.Add(byRow);
                }
                else
                {
                    attempts.Add(byRow);
                    attempts.Add(byIndex);
                }
            }

            attempts.Add(new SelectAttempt(SelectMethod.ClickOverlay, element.NodeId));
            return new Queue<SelectAttempt>(attempts);
        }

        private void NextSelectAttempt()
        {
            var pending = pendingRestore!;

            while (pending.Attempts.Count > 0)
            {
                var attempt = pending.Attempts.Dequeue();
                pending.Current = attempt;
                pending.Frames = 0;

                var fired = attempt.Method == SelectMethod.ClickOverlay
                                ? TryClickHudElementOverlay(attempt.Value)
                                : SelectHudEditorElementById(attempt.Value);

                if (fired)
                {
                    LogDebug($"{Verb(pending.IsRedo)}: selecting {pending.Move.Element.Name} ({attempt}).");
                    return;
                }
            }

            FailRestore();
        }

        private void ContinuePendingRestore()
        {
            if (pendingRestore is not { } pending)
                return;

            if (IsSelected(pending.Move.Element))
            {
                LearnListIdMethod(pending.Current);
                Apply(pending.Move, pending.IsRedo);
                return;
            }

            pending.Frames++;

            var wait = pending.Current.Method == SelectMethod.ClickOverlay ? ClickSelectWaitFrames : ListSelectWaitFrames;

            if (pending.Frames < wait)
                return;

            var selected = TryGetSelectedState(out var other, out _) ? other.Name : "nothing";
            LogDebug($"{Verb(pending.IsRedo)}: {pending.Current} selected {selected}, not {pending.Move.Element.Name}.");
            NextSelectAttempt();
        }

        /// <summary>Remembers which list id worked, so it is tried first next time.</summary>
        private void LearnListIdMethod(SelectAttempt attempt)
        {
            if (attempt.Method == SelectMethod.ClickOverlay || attempt.Method == listIdMethod)
                return;

            listIdMethod = attempt.Method;
            Plugin.Log.Information($"HUD editor list selects by {(attempt.Method == SelectMethod.ListRowId ? "Hud sheet row" : "HUD layout table position")}.");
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
        private void FailRestore()
        {
            var pending = pendingRestore!;
            pendingRestore = null;
            history.Return(pending.Move, pending.IsRedo);

            HistoryMessage = $"Couldn't select {pending.Move.Element.Name}. Select it, then press {Verb(pending.IsRedo)} again.";
            Plugin.Log.Warning($"{Verb(pending.IsRedo)}: could not select {pending.Move.Element}.");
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

            element = new HudElementRef(unit->Id, unit->NameString, node->NodeId);
            position = new Vector2(node->X, node->Y);
            return true;
        }

        private static string Verb(bool isRedo) => isRedo ? "Redo" : "Undo";

        private enum SelectMethod
        {
            ListRowId,
            ListTableIndex,
            ClickOverlay,
        }

        private readonly record struct SelectAttempt(SelectMethod Method, uint Value)
        {
            public override string ToString() => Method switch
            {
                SelectMethod.ListRowId => $"list id {Value} (Hud row)",
                SelectMethod.ListTableIndex => $"list id {Value} (table position)",
                _ => $"click on overlay node {Value}",
            };
        }

        private sealed class PendingRestore(HudMove move, bool isRedo, Queue<SelectAttempt> attempts)
        {
            public HudMove Move { get; } = move;
            public bool IsRedo { get; } = isRedo;
            public Queue<SelectAttempt> Attempts { get; } = attempts;
            public SelectAttempt Current { get; set; }
            public int Frames { get; set; }
        }
    }
}
