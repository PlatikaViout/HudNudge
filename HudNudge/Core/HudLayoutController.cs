using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace HudNudge;

/// <summary>The point of an element that a screen position refers to.</summary>
public enum HudAnchor
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
    Center,
}

/// <summary>A rectangle on screen, in pixels: an element's overlay in the HUD editor.</summary>
public readonly record struct HudRect(Vector2 Position, Vector2 Size)
{
    /// <summary>A point on the rectangle: (0, 0) is its top left, (1, 1) its bottom right.</summary>
    public Vector2 Point(Vector2 fraction) => Position + fraction * Size;
}

/// <summary>
/// Works with the game's HUD Layout editor: reads and moves the selected element, selects elements,
/// and keeps the undo history, including drags made in the editor itself. All of HudNudge's game
/// memory access is in this class.
/// </summary>
public sealed unsafe class HudLayoutController
{
    private const uint SaveButtonNodeId = 16;

    // Node ids of the element overlays on the HUD editor screen.
    private const uint HudNodeIdMin = 20000;
    private const uint HudNodeIdMax = 20100;

    // How long an undo/redo waits for its element to be selected (seconds). Selecting can take
    // several frames, so this is a time rather than a frame count.
    private const double SelectTimeout = 1.0;

    // A native drag with no mouse release seen ends after the element stays put this long (seconds).
    private const double DragSettleDelay = 0.35;

    private readonly HudUndoHistory history = new();

    // HUD editor list ids (positions in the game's HUD layout table) by addon name, read once.
    private Dictionary<string, uint>? hudEditorIdsByAddonName;
    private PendingRestore? pendingRestore;

    // The selected element as last seen, and the start of a native drag in progress.
    private HudElementRef? observedElement;
    private Vector2 observedPosition;
    private Vector2 observedSize;
    private Vector2? dragStart;

    private bool wasLeftMouseDown;
    private bool wasHudLayoutOpen;
    private int? lastHudLayout;

    // Moves made by undo/redo themselves are not recorded.
    private bool isRestoring;

    public bool IsHudLayoutOpen => GetHudLayoutScreen() != null;

    // A step waiting for its element to be selected still counts on its stack.
    public int UndoCount => history.UndoCount + (pendingRestore is { IsRedo: false } ? 1 : 0);
    public int RedoCount => history.RedoCount + (pendingRestore is { IsRedo: true } ? 1 : 0);

    /// <summary>Why the last undo/redo didn't happen, for the editor window; empty otherwise.</summary>
    public string HistoryMessage { get; private set; } = string.Empty;

    /// <summary>
    /// When a native drag last moved the selected element (ImGui time), for snapping; negative infinity
    /// when there's no drag. Selecting another element, or any move HudNudge makes itself, ends it.
    /// </summary>
    public double LastDragMoveTime { get; private set; } = double.NegativeInfinity;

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

    /// <summary>
    /// Moves the selected element and records the move as an undo step (not while undo/redo itself
    /// moves it). <paramref name="kind"/> decides what the step merges with.
    /// </summary>
    public void MoveSelected(int dx, int dy, HudMoveKind kind = HudMoveKind.Nudge)
    {
        if (dx == 0 && dy == 0)
            return;

        var screen = GetHudLayoutScreen();

        if (screen == null || !TryGetSelected(screen, out var info, out var unit) || screen->SelectedOverlayNode == null)
            return;

        var now = ImGui.GetTime();

        // A native drag still in progress is its own step, before this one.
        FlushDrag(now);

        var overlay = &screen->SelectedOverlayNode->AtkResNode;
        var element = ElementOf(unit);
        var from = new Vector2(overlay->X, overlay->Y);

        overlay->SetPositionFloat(overlay->X + dx, overlay->Y + dy);
        unit->SetPosition((short)(unit->X + dx), (short)(unit->Y + dy));
        MarkChanged(info);

        var to = new Vector2(overlay->X, overlay->Y);

        // Our move, not the native editor's: the tracker doesn't record it again, and it isn't
        // snapped after.
        observedElement = element;
        observedPosition = to;
        observedSize = Bounds(overlay).Size;
        LastDragMoveTime = double.NegativeInfinity;

        if (!isRestoring)
            Record(new HudMove(element, from, to, kind), now);
    }

    /// <summary>Selects an element like picking it in the HUD editor's element list.</summary>
    private static bool SelectHudEditorElementById(uint hudId)
    {
        // The HudLayout addon opens with the editor and handles its list callbacks.
        var addon = GetAddon<AtkUnitBase>("HudLayout");

        if (addon == null)
            return false;

        var values = stackalloc AtkValue[2];
        values[0].SetInt(3);
        values[1].SetInt((int)hudId);
        addon->FireCallback(2, values, true);
        return true;
    }

    /// <summary>
    /// The HUD editor list id of an addon: its position in the game's static HUD layout table.
    /// (Not its Hud sheet row, which the table also holds: the two only match for the first entries,
    /// hotbars 1-10 and the pet hotbar. Checked against the table in the game executable.)
    /// </summary>
    private bool TryGetHudEditorId(string addonName, out uint hudId)
    {
        hudEditorIdsByAddonName ??= ReadHudEditorIds();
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

    /// <summary>The size of the HUD editor screen, in the same coordinates as the element overlays.</summary>
    public Vector2 GetScreenSize()
    {
        var screen = GetHudLayoutScreen();

        if (screen == null || screen->RootNode == null)
            return Vector2.Zero;

        return new Vector2(screen->RootNode->Width, screen->RootNode->Height);
    }

    /// <summary>The selected element's name, and where its anchor point is on screen.</summary>
    public bool TryGetSelectedScreenPosition(HudAnchor anchor, out string name, out Vector2 position)
    {
        name = string.Empty;
        position = default;

        if (!TryGetSelectedOverlay(out var unit, out var node))
            return false;

        name = unit->NameString;
        position = new Vector2(node->X, node->Y) + AnchorOffset(anchor, node);
        return true;
    }

    /// <summary>
    /// Moves the selected element so its anchor point is at <paramref name="position"/>, as a step of
    /// its own (typed coordinates, a paste).
    /// </summary>
    public bool SetSelectedScreenPosition(Vector2 position, HudAnchor anchor)
    {
        if (!TryGetSelectedOverlay(out _, out var node))
            return false;

        var delta = position - AnchorOffset(anchor, node) - new Vector2(node->X, node->Y);
        MoveSelected((int)MathF.Round(delta.X), (int)MathF.Round(delta.Y), HudMoveKind.Place);
        return true;
    }

    public bool TryGetSelectedBounds(out HudRect bounds)
    {
        bounds = default;

        if (!TryGetSelectedOverlay(out _, out var node))
            return false;

        bounds = Bounds(node);
        return true;
    }

    /// <summary>The overlays of the other visible HUD elements: what the selected one can snap to.</summary>
    public IReadOnlyList<HudRect> GetVisibleHudElementBounds()
    {
        var result = new List<HudRect>();
        var screen = GetHudLayoutScreen();

        if (screen == null)
            return result;

        var selectedNode = screen->SelectedOverlayNode == null ? null : &screen->SelectedOverlayNode->AtkResNode;
        var nodes = screen->UldManager.NodeList;

        for (var i = 0; i < screen->UldManager.NodeListCount; i++)
        {
            var node = nodes[i];

            if (node != null
                && node != selectedNode
                && node->IsVisible()
                && node->NodeId is >= HudNodeIdMin and <= HudNodeIdMax)
            {
                result.Add(Bounds(node));
            }
        }

        return result;
    }

    private static HudRect Bounds(AtkResNode* node)
        => new(new Vector2(node->X, node->Y), new Vector2(node->Width, node->Height));

    private static HudElementRef ElementOf(AtkUnitBase* unit) => new(unit->Id, unit->NameString);

    private static T* GetAddon<T>(string name) where T : unmanaged
        => (T*)Plugin.GameGui.GetAddonByName(name).Address;

    private static AddonHudLayoutScreen* GetHudLayoutScreen() => GetAddon<AddonHudLayoutScreen>("_HudLayoutScreen");

    private static AtkUnitBase* GetHudLayoutWindow() => GetAddon<AtkUnitBase>("_HudLayoutWindow");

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

        if (screen == null || !TryGetSelected(screen, out _, out unit) || screen->SelectedOverlayNode == null)
            return false;

        node = &screen->SelectedOverlayNode->AtkResNode;
        return true;
    }

    /// <summary>
    /// Marks the layout as changed, the way the editor's own drags do: the element counts as moved and
    /// Save becomes clickable.
    /// </summary>
    private static void MarkChanged(MoveableAddonInfoStruct* info)
    {
        info->PositionHasChanged = 1;

        var agent = AgentHUDLayout.Instance();

        if (agent != null)
            agent->NeedToSave = true;

        var window = GetHudLayoutWindow();
        var saveButton = window == null ? null : window->GetComponentByNodeId(SaveButtonNodeId);

        if (saveButton != null)
            saveButton->SetEnabledState(true);
    }

    /// <summary>How far the anchor point is from the overlay's top left corner.</summary>
    private static Vector2 AnchorOffset(HudAnchor anchor, AtkResNode* node)
    {
        var fraction = anchor switch
        {
            HudAnchor.TopRight => new Vector2(1, 0),
            HudAnchor.BottomLeft => new Vector2(0, 1),
            HudAnchor.BottomRight => new Vector2(1, 1),
            HudAnchor.Center => new Vector2(0.5f, 0.5f),
            _ => Vector2.Zero,
        };

        return fraction * new Vector2(node->Width, node->Height);
    }

    /// <summary>
    /// Once per frame. Starts a fresh history each time the HUD editor opens or switches to another
    /// layout (both save or discard the changes, so old steps no longer match), finishes a pending
    /// undo/redo, and records moves made with the native editor.
    /// </summary>
    public void Update()
    {
        var isOpen = IsHudLayoutOpen;
        var layout = GetCurrentHudLayout();

        if (isOpen != wasHudLayoutOpen)
        {
            wasHudLayoutOpen = isOpen;
            ResetHistory(isOpen ? "HUD editor opened" : "HUD editor closed");
        }
        else if (isOpen && layout != lastHudLayout)
        {
            ResetHistory($"switched to HUD layout {layout + 1}");
        }

        lastHudLayout = layout;

        if (!isOpen)
            return;

        ContinuePendingRestore();
        TrackNativeMoves();
    }

    public void UndoLastMove() => StartRestore(false);

    public void RedoLastMove() => StartRestore(true);

    /// <summary>The active HUD layout (0-3), or null if it can't be read.</summary>
    private static int? GetCurrentHudLayout()
    {
        var config = AddonConfig.Instance();
        return config == null || config->ActiveDataSet == null ? null : config->ActiveDataSet->CurrentHudLayout;
    }

    private void ResetHistory(string reason)
    {
        history.Clear();
        pendingRestore = null;
        observedElement = null;
        dragStart = null;
        LastDragMoveTime = double.NegativeInfinity;
        HistoryMessage = string.Empty;
        LogDebug($"Undo history cleared: {reason}.");
    }

    private void StartRestore(bool isRedo)
    {
        if (!IsHudLayoutOpen || pendingRestore != null)
            return;

        FlushDrag(ImGui.GetTime());

        if (!history.TryTake(isRedo, out var move))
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

        pendingRestore = new PendingRestore(move, isRedo, ImGui.GetTime());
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

        if (ImGui.GetTime() - pending.StartTime < SelectTimeout)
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

        // The history holds overlay positions: the top left corner.
        isRestoring = true;
        try
        {
            moved = SetSelectedScreenPosition(target, HudAnchor.TopLeft);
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
    /// Records drags in the native editor by watching the selected element's overlay. A drag is one
    /// step. It ends when the mouse is released (or, if no release was seen, once the element has
    /// stayed put for a moment), when HudNudge moves the element, when the element is resized, or when
    /// another element is selected.
    /// </summary>
    private void TrackNativeMoves()
    {
        var now = ImGui.GetTime();
        var mouseDown = ImGui.IsMouseDown(ImGuiMouseButton.Left);
        var mouseReleased = wasLeftMouseDown && !mouseDown;
        wasLeftMouseDown = mouseDown;

        if (!TryGetSelectedState(out var element, out var bounds))
        {
            FlushDrag(now);
            observedElement = null;
            return;
        }

        if (observedElement is not { } previous || !previous.IsSame(element))
        {
            FlushDrag(now);
            observedElement = element;
            observedPosition = bounds.Position;
            observedSize = bounds.Size;
            LastDragMoveTime = double.NegativeInfinity;
            return;
        }

        // Selection jumps while an undo selects its element aren't moves. (Our own moves update the
        // observed position themselves, in MoveSelected.)
        if (pendingRestore != null)
        {
            observedPosition = bounds.Position;
            observedSize = bounds.Size;
            return;
        }

        // A scale or hotbar shape change resizes the overlay, which moves its corner too. That isn't a
        // drag, so it's not recorded.
        if (bounds.Size != observedSize)
        {
            FlushDrag(now);
            observedPosition = bounds.Position;
            observedSize = bounds.Size;
            return;
        }

        if (Vector2.DistanceSquared(observedPosition, bounds.Position) >= 0.01f)
        {
            dragStart ??= observedPosition;
            LastDragMoveTime = now;
            observedPosition = bounds.Position;
        }

        if (dragStart.HasValue && (mouseReleased || (!mouseDown && now - LastDragMoveTime >= DragSettleDelay)))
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

    private static bool IsSelected(HudElementRef element)
        => TryGetSelectedState(out var selected, out _) && selected.IsSame(element);

    private static bool TryGetSelectedState(out HudElementRef element, out HudRect bounds)
    {
        element = default;
        bounds = default;

        if (!TryGetSelectedOverlay(out var unit, out var node))
            return false;

        element = ElementOf(unit);
        bounds = Bounds(node);
        return true;
    }

    private static string Verb(bool isRedo) => isRedo ? "Redo" : "Undo";

    private sealed record PendingRestore(HudMove Move, bool IsRedo, double StartTime);
}
