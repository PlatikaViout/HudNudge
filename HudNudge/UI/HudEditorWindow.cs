using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using System;
using System.Numerics;

namespace HudNudge;

/// <summary>
/// The HudNudge window, docked next to HUD Layout: move, position and snap controls. It also draws a
/// cross on the selected element's anchor point, and the snap guides.
/// </summary>
public sealed class HudEditorWindow : Window
{
    // A drag snaps once you let go and the element has been still this long (seconds).
    private const double SnapApplyDelay = 0.25;

    // How long a snap guide stays up: a preview, so it doesn't flicker, and a snap that was made.
    // (Seconds.)
    private const double SnapPreviewDuration = 0.15;
    private const double SnapGuideDuration = 0.45;

    // This window docks to the right of the HUD Layout window, this far below its top (pixels).
    private const float DockOffsetY = 4f;

    // Control widths before UI scaling.
    private const float NumberInputWidth = 96f;
    private const float ComboWidth = 120f;

    private static readonly Vector4 HistoryMessageColor = new(1f, 0.6f, 0.3f, 1f);
    private static readonly Vector4 CrossColor = new(1f, 1f, 1f, 1f);
    private static readonly Vector4 CrossGlowColor = new(1f, 0.5f, 0.1f, 1f);
    private static readonly Vector4 SnapGuideColor = new(0.75f, 0.75f, 0.75f, 0.6f);
    private static readonly Vector4 SnapPointColor = new(0.75f, 0.75f, 0.75f, 0.8f);

    private static readonly HudAnchor[] Anchors = { HudAnchor.TopLeft, HudAnchor.TopRight, HudAnchor.BottomLeft, HudAnchor.BottomRight, HudAnchor.Center };
    private static readonly string[] AnchorNames = { "Top left", "Top right", "Bottom left", "Bottom right", "Center" };

    private static readonly HudSnapMode[] SnapModes = { HudSnapMode.Both, HudSnapMode.Elements, HudSnapMode.ScreenCenter };
    private static readonly string[] SnapModeNames = { "Both", "HUD elements", "Screen center" };

    private readonly HudLayoutController hudLayout;
    private readonly HudSnapController hudSnap;
    private readonly Configuration config;
    private readonly HoldRepeat moveButtonRepeat = new();

    // Docking: where both windows were last frame.
    private bool hasWindowPlacement;
    private Vector2 lastHudLayoutWindowPos;
    private Vector2 lastEditorFollowPos;

    // X and Y, and the element, anchor and position they were last filled in from.
    private int screenXInput;
    private int screenYInput;
    private bool inputsInitialized;
    private bool isEditingPositionInput;
    private bool positionInputsDirty;
    private string lastSelectedName = string.Empty;
    private HudAnchor lastAnchor;
    private Vector2 lastPosition;

    private CopiedPosition? copiedPosition;

    // The drag a snap was last decided for (its last move time), and whether snapping has been on
    // (Shift or the setting) at any point during the current drag.
    private double decidedDragMoveTime = double.NegativeInfinity;
    private bool snapRequested;

    // The snap guide on screen, and until when it stays.
    private HudSnapResult shownSnap;
    private double showSnapGuideUntil;

    public HudEditorWindow(HudLayoutController hudLayout, HudSnapController hudSnap, Configuration config)
        : base("HudNudge##HudNudgeEditor")
    {
        this.hudLayout = hudLayout;
        this.hudSnap = hudSnap;
        this.config = config;

        ShowCloseButton = false;
        AllowPinning = false;
        AllowClickthrough = false;
        AllowBackgroundBlur = false;

        // Not collapsible: a collapsed window isn't drawn, so it would stop following HUD Layout.
        Flags |= ImGuiWindowFlags.NoSavedSettings
                 | ImGuiWindowFlags.NoScrollWithMouse
                 | ImGuiWindowFlags.AlwaysAutoResize
                 | ImGuiWindowFlags.NoCollapse;
    }

    private static float Scale => ImGuiHelpers.GlobalScale;

    public override void Draw()
    {
        UpdateWindowPlacement();

        var hasSelection = hudLayout.TryGetSelectedScreenPosition(config.Anchor, out var selectedName, out var position);
        UpdatePositionInputs(hasSelection, selectedName, position);
        UpdateSnap(hasSelection);

        if (hasSelection)
        {
            DrawCross(position);

            if (ImGui.GetTime() < showSnapGuideUntil)
                DrawSnapGuide(shownSnap);
        }

        DrawTopBar();
        DrawPrimaryControls(hasSelection);
    }

    private void DrawTopBar()
    {
        ImGui.BeginDisabled(hudLayout.UndoCount == 0);
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Undo, $"Undo ({hudLayout.UndoCount})"))
            hudLayout.UndoLastMove();
        ImGui.EndDisabled();
        DrawItemTooltip("Undo the last move (Ctrl+Z).");

        ImGui.SameLine();

        ImGui.BeginDisabled(hudLayout.RedoCount == 0);
        if (ImGuiComponents.IconButtonWithText(FontAwesomeIcon.Redo, $"Redo ({hudLayout.RedoCount})"))
            hudLayout.RedoLastMove();
        ImGui.EndDisabled();
        DrawItemTooltip("Redo the last undone move (Ctrl+Y).");

        if (!string.IsNullOrEmpty(hudLayout.HistoryMessage))
            ImGui.TextColored(HistoryMessageColor, hudLayout.HistoryMessage);

        ImGui.Separator();
    }

    private void DrawPrimaryControls(bool hasSelection)
    {
        if (!ImGui.BeginTable("primary_controls", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.BordersInnerV))
            return;

        ImGui.TableNextRow();

        ImGui.TableSetColumnIndex(0);
        DrawMoveControls(hasSelection);

        ImGui.TableSetColumnIndex(1);
        DrawPositionControls(hasSelection);

        ImGui.TableSetColumnIndex(2);
        DrawSnapControls();

        ImGui.EndTable();
    }

    private void DrawMoveControls(bool hasSelection)
    {
        DrawSectionHeader(
            "Move",
            "Moves the selected element by the step size. The arrow keys on your keyboard do the same.");

        var labelWidth = GetLabelWidth("Step");
        DrawFormLabel("Step", labelWidth);
        var step = config.MoveStep;
        ImGui.SetNextItemWidth(NumberInputWidth * Scale);
        if (ImGui.InputInt("##step", ref step))
        {
            config.MoveStep = Math.Max(1, step);
            config.Save();
        }

        DrawUnit();

        ImGui.BeginDisabled(!hasSelection);
        DrawDpad();
        ImGui.EndDisabled();
    }

    private void DrawPositionControls(bool hasSelection)
    {
        DrawSectionHeader(
            "Position",
            "The anchor decides which point of the selected element X and Y refer to.\n"
            + "Press Enter in X or Y to apply, or scroll over them to nudge by the step size.");

        ImGui.BeginDisabled(!hasSelection);

        var labelWidth = GetLabelWidth("Anchor", "X", "Y");
        DrawFormLabel("Anchor", labelWidth);
        var anchorIndex = AnchorIndex(config.Anchor);
        ImGui.SetNextItemWidth(ComboWidth * Scale);
        if (ImGui.Combo("##anchor", ref anchorIndex, AnchorNames, AnchorNames.Length))
        {
            config.Anchor = Anchors[anchorIndex];
            config.Save();
        }

        DrawFormLabel("X", labelWidth);
        var editingX = DrawCoordinateInput("##x", ref screenXInput, 1, 0);

        DrawFormLabel("Y", labelWidth);
        var editingY = DrawCoordinateInput("##y", ref screenYInput, 0, 1);

        isEditingPositionInput = editingX || editingY;

        if (ImGui.Button("Apply"))
            ApplyPositionInputs();
        DrawItemTooltip("Move the selected element to X and Y.");

        ImGui.SameLine();
        if (ImGuiComponents.IconButton("##copy", FontAwesomeIcon.Copy))
            CopyPosition();
        DrawItemTooltip("Copy the selected element's position (Ctrl+C).");

        ImGui.SameLine();
        ImGui.BeginDisabled(copiedPosition == null);
        if (ImGuiComponents.IconButton("##paste", FontAwesomeIcon.Paste))
            PastePosition();
        ImGui.EndDisabled();

        if (copiedPosition is { } pasted)
        {
            var anchorName = AnchorNames[AnchorIndex(pasted.Anchor)].ToLowerInvariant();
            DrawItemTooltip($"Paste {MathF.Round(pasted.Position.X)}, {MathF.Round(pasted.Position.Y)} ({anchorName}) (Ctrl+V).");
        }

        ImGui.EndDisabled();
    }

    /// <summary>Draws X or Y. Returns true while it's being edited.</summary>
    private bool DrawCoordinateInput(string label, ref int value, int scrollX, int scrollY)
    {
        ImGui.SetNextItemWidth(NumberInputWidth * Scale);
        if (ImGui.InputInt(label, ref value))
            positionInputsDirty = true;

        var editing = ImGui.IsItemActive();

        if (ImGui.IsItemDeactivated()
            && (ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter)))
        {
            ApplyPositionInputs();
        }

        var wheel = ImGui.GetIO().MouseWheel;
        if (!editing && wheel != 0 && ImGui.IsItemHovered())
        {
            var steps = MathF.Sign(wheel) * config.MoveStep;
            hudLayout.MoveSelected(scrollX * steps, scrollY * steps);
        }

        DrawUnit();
        return editing;
    }

    /// <summary>Remembers the selected element's exact position, with the current anchor.</summary>
    public void CopyPosition()
    {
        if (hudLayout.TryGetSelectedScreenPosition(config.Anchor, out _, out var position))
            copiedPosition = new CopiedPosition(position, config.Anchor);
    }

    /// <summary>Moves the selected element to the copied position, with the anchor it was copied with.</summary>
    public void PastePosition()
    {
        if (copiedPosition is not { } copied)
            return;

        hudLayout.SetSelectedScreenPosition(copied.Position, copied.Anchor);
        positionInputsDirty = false;
    }

    private void ApplyPositionInputs()
    {
        hudLayout.SetSelectedScreenPosition(new Vector2(screenXInput, screenYInput), config.Anchor);
        positionInputsDirty = false;
    }

    private void DrawSnapControls()
    {
        DrawSectionHeader(
            "Snap",
            "A dragged element snaps when you let go.\n"
            + "Hold Shift while dragging to snap, even when this is off.");

        var snapWhileDragging = config.SnapWhileDragging;
        if (ImGui.Checkbox("Snap while dragging", ref snapWhileDragging))
        {
            config.SnapWhileDragging = snapWhileDragging;
            config.Save();
        }

        var labelWidth = GetLabelWidth("Mode", "Distance");
        DrawFormLabel("Mode", labelWidth);
        var modeIndex = Math.Max(0, Array.IndexOf(SnapModes, config.SnapMode));
        ImGui.SetNextItemWidth(ComboWidth * Scale);
        if (ImGui.Combo("##snapMode", ref modeIndex, SnapModeNames, SnapModeNames.Length))
        {
            config.SnapMode = SnapModes[modeIndex];
            config.Save();
        }

        DrawItemTooltip(
            "HUD elements: snap to nearby HUD elements.\n"
            + "Screen center: snap to the middle of the screen.\n"
            + "Both: snap to either.");

        DrawFormLabel("Distance", labelWidth);
        var distance = config.SnapDistance;
        ImGui.SetNextItemWidth(NumberInputWidth * Scale);
        if (ImGui.InputInt("##snapDistance", ref distance))
        {
            config.SnapDistance = Math.Max(1, distance);
            config.Save();
        }

        DrawItemTooltip("How close the element has to get before it snaps.");
        DrawUnit();
    }

    private static int AnchorIndex(HudAnchor anchor) => Math.Max(0, Array.IndexOf(Anchors, anchor));

    private static void DrawSectionHeader(string title, string help)
    {
        ImGui.TextUnformatted(title);
        ImGui.SameLine();
        ImGuiComponents.HelpMarker(help);
    }

    /// <summary>Where a section's controls start: past its widest label.</summary>
    private static float GetLabelWidth(params string[] labels)
    {
        var width = 0f;
        foreach (var label in labels)
            width = MathF.Max(width, ImGui.CalcTextSize(label).X);

        return width + ImGui.GetStyle().ItemSpacing.X * 2f;
    }

    /// <summary>Draws a label on the left of a new row and moves to where its control goes.</summary>
    private static void DrawFormLabel(string label, float labelWidth)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(label);
        ImGui.SameLine(labelWidth);
    }

    private static void DrawUnit()
    {
        ImGui.SameLine();
        ImGui.TextDisabled("px");
    }

    private static void DrawItemTooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(text);
    }

    // Shown each time HUD Layout opens: start out next to its window again.
    public override void OnOpen() => hasWindowPlacement = false;

    /// <summary>
    /// Keeps this window docked to the right of the HUD Layout window. Dragging this window drags that
    /// one along.
    /// </summary>
    private void UpdateWindowPlacement()
    {
        if (!hudLayout.TryGetHudLayoutWindowBounds(out var hudPos, out var hudSize))
        {
            hasWindowPlacement = false;
            return;
        }

        var followPos = hudPos + new Vector2(hudSize.X, DockOffsetY);
        var currentPos = ImGui.GetWindowPos();
        var hudLayoutMoved = !hasWindowPlacement || HasMoved(hudPos, lastHudLayoutWindowPos);
        var editorMoved = hasWindowPlacement
                          && HasMoved(currentPos, lastEditorFollowPos)
                          && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows)
                          && ImGui.IsMouseDragging(ImGuiMouseButton.Left);

        if (editorMoved && !hudLayoutMoved)
        {
            var targetHudPos = currentPos - new Vector2(hudSize.X, DockOffsetY);
            if (hudLayout.SetHudLayoutWindowPosition(targetHudPos))
            {
                hudPos = targetHudPos;
                followPos = currentPos;
            }
        }
        else
        {
            ImGui.SetWindowPos(followPos, ImGuiCond.Always);
        }

        hasWindowPlacement = true;
        lastHudLayoutWindowPos = hudPos;
        lastEditorFollowPos = followPos;
    }

    private static bool HasMoved(Vector2 current, Vector2 previous)
        => Vector2.DistanceSquared(current, previous) > 1f;

    /// <summary>
    /// Keeps X and Y showing the selected element's position, unless you're typing new values. Selecting
    /// another element, changing the anchor or moving the element replaces what you typed.
    /// </summary>
    private void UpdatePositionInputs(bool hasSelection, string selectedName, Vector2 position)
    {
        if (!hasSelection)
        {
            inputsInitialized = false;
            return;
        }

        var changed = !inputsInitialized || lastSelectedName != selectedName || lastAnchor != config.Anchor;
        var moved = MathF.Abs(position.X - lastPosition.X) > 0.5f || MathF.Abs(position.Y - lastPosition.Y) > 0.5f;

        if (changed || moved)
        {
            inputsInitialized = true;
            lastSelectedName = selectedName;
            lastAnchor = config.Anchor;
            lastPosition = position;
            positionInputsDirty = false;
        }

        if (changed || moved || (!isEditingPositionInput && !positionInputsDirty))
        {
            screenXInput = (int)MathF.Round(position.X);
            screenYInput = (int)MathF.Round(position.Y);
        }
    }

    /// <summary>
    /// Snapping follows native drags only. While you drag with snapping on (Shift or the setting), a
    /// guide shows where the element would snap. Once you let go and it has been still for a moment,
    /// it snaps, once. Shift counts if it was held at any point during the drag.
    /// </summary>
    private void UpdateSnap(bool hasSelection)
    {
        var lastMove = hudLayout.LastDragMoveTime;

        // No drag since the last snap decision (or since HudNudge last moved the element itself).
        if (!hasSelection || double.IsNegativeInfinity(lastMove) || lastMove == decidedDragMoveTime)
        {
            snapRequested = false;
            return;
        }

        snapRequested |= IsSnapActive();

        var now = ImGui.GetTime();

        if (ImGui.IsMouseDown(ImGuiMouseButton.Left) || now - lastMove < SnapApplyDelay)
        {
            if (snapRequested && hudSnap.FindSelectedSnap(config.SnapDistance, config.SnapMode) is { Found: true } preview)
                ShowSnapGuide(preview, now + SnapPreviewDuration);

            return;
        }

        // Let go and still: this drag snaps now or not at all.
        decidedDragMoveTime = lastMove;

        if (!snapRequested)
            return;

        snapRequested = false;
        var snap = hudSnap.FindSelectedSnap(config.SnapDistance, config.SnapMode);

        if (!snap.Found)
            return;

        hudLayout.MoveSelected((int)MathF.Round(snap.Delta.X), (int)MathF.Round(snap.Delta.Y), HudMoveKind.Snap);
        ShowSnapGuide(snap, now + SnapGuideDuration);
    }

    private bool IsSnapActive() => config.SnapWhileDragging || ImGui.GetIO().KeyShift;

    private void ShowSnapGuide(HudSnapResult snap, double until)
    {
        shownSnap = snap;
        showSnapGuideUntil = until;
    }

    private void DrawDpad()
    {
        // Arrow buttons are square, one frame height wide, in a plus shape centered in the column.
        var size = ImGui.GetFrameHeight();
        var gap = 2f * Scale;
        var dpadWidth = size * 3f + gap * 2f;
        var startX = ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - dpadWidth) / 2f);
        var step = config.MoveStep;

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(gap, gap));

        (int X, int Y)? held = null;

        ImGui.SetCursorPosX(startX + size + gap);
        DrawMoveButton("##up", ImGuiDir.Up, (0, -step), ref held);

        ImGui.SetCursorPosX(startX);
        DrawMoveButton("##left", ImGuiDir.Left, (-step, 0), ref held);
        ImGui.SameLine(0, size + gap * 2f);
        DrawMoveButton("##right", ImGuiDir.Right, (step, 0), ref held);

        ImGui.SetCursorPosX(startX + size + gap);
        DrawMoveButton("##down", ImGuiDir.Down, (0, step), ref held);

        ImGui.PopStyleVar();

        if (moveButtonRepeat.Update(held.HasValue, ImGui.GetTime()) && held is { } move)
            hudLayout.MoveSelected(move.X, move.Y);
    }

    /// <summary>Draws an arrow button; while it's held down, <paramref name="held"/> is its move.</summary>
    private static void DrawMoveButton(string label, ImGuiDir direction, (int X, int Y) move, ref (int X, int Y)? held)
    {
        ImGui.ArrowButton(label, direction);

        if (ImGui.IsItemActive())
            held = move;
    }

    private static void DrawCross(Vector2 pos)
    {
        var drawList = ImGui.GetForegroundDrawList();

        var core = ImGui.GetColorU32(CrossColor);
        var glowOuter = ImGui.GetColorU32(CrossGlowColor with { W = 0.08f });
        var glowMid = ImGui.GetColorU32(CrossGlowColor with { W = 0.16f });
        var glowInner = ImGui.GetColorU32(CrossGlowColor with { W = 0.28f });

        DrawCrossLines(drawList, pos, 15f, 8f, glowOuter);
        DrawCrossLines(drawList, pos, 13f, 5f, glowMid);
        DrawCrossLines(drawList, pos, 11f, 3f, glowInner);
        DrawCrossLines(drawList, pos, 8f, 1.4f, core);
    }

    private static void DrawCrossLines(ImDrawListPtr drawList, Vector2 pos, float size, float thickness, uint color)
    {
        drawList.AddLine(new Vector2(pos.X - size, pos.Y), new Vector2(pos.X + size, pos.Y), color, thickness);
        drawList.AddLine(new Vector2(pos.X, pos.Y - size), new Vector2(pos.X, pos.Y + size), color, thickness);
    }

    private static void DrawSnapGuide(HudSnapResult snap)
    {
        var drawList = ImGui.GetForegroundDrawList();
        var viewport = ImGui.GetMainViewport();

        var guideColor = ImGui.GetColorU32(SnapGuideColor);
        var pointColor = ImGui.GetColorU32(SnapPointColor);

        var start = viewport.Pos;
        var end = viewport.Pos + viewport.Size;
        var target = snap.Target;

        if (MathF.Abs(snap.Delta.X) > 0.01f)
            drawList.AddLine(new Vector2(target.X, start.Y), new Vector2(target.X, end.Y), guideColor, 1.5f);

        if (MathF.Abs(snap.Delta.Y) > 0.01f)
            drawList.AddLine(new Vector2(start.X, target.Y), new Vector2(end.X, target.Y), guideColor, 1.5f);

        drawList.AddCircleFilled(target, 3f, pointColor);
        DrawCrossLines(drawList, target, 5f, 1.5f, pointColor);
    }

    /// <summary>A copied position, with the anchor it was copied with.</summary>
    private readonly record struct CopiedPosition(Vector2 Position, HudAnchor Anchor);
}
