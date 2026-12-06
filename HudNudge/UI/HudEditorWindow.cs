using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using System;
using System.Numerics;

namespace HudNudge.Windows
{
    public sealed class HudEditorWindow : Window
    {
        private const double SnapPreviewDuration = 0.15;
        private const double SnapGuideDuration = 0.45;
        private const double SnapApplyDelay = 0.25;
        private const double SnapMoveWindow = 0.75;
        private const double MoveButtonFirstRepeatDelay = 0.50;
        private const double MoveButtonRepeatDelay = 0.10;
        private const float OffsetX = 0f;
        private const float OffsetY = 4f;
        private const float MinWindowHeight = 180f;

        // Control widths before UI scaling.
        private const float NumberInputWidth = 96f;
        private const float ComboWidth = 120f;

        private static readonly Vector4 HistoryMessageColor = new(1f, 0.6f, 0.3f, 1f);

        private readonly HudLayoutController hudLayout;
        private readonly HudSnapController hudSnap;
        private readonly Configuration config;

        private readonly string[] anchorKeys = { "TopLeft", "TopRight", "BottomLeft", "BottomRight", "Center" };
        private readonly string[] anchorNames = { "Top left", "Top right", "Bottom left", "Bottom right", "Center" };

        private readonly HudSnapMode[] snapModes = { HudSnapMode.Both, HudSnapMode.Elements, HudSnapMode.ScreenCenter };
        private readonly string[] snapModeNames = { "Both", "HUD elements", "Screen center" };

        private bool wasHudLayoutOpen;
        private float targetWindowHeight = MinWindowHeight;
        private bool hasWindowPlacement;
        private Vector2 lastHudLayoutWindowPos;
        private Vector2 lastEditorFollowPos;

        private int anchorIndex;
        private int screenXInput;
        private int screenYInput;

        private bool inputsInitialized;
        private bool isEditingPositionInput;
        private bool positionInputsDirty;
        private string lastSelectedName = string.Empty;
        private int lastAnchorIndex = -1;

        private CopiedPosition? copiedPosition;

        private float lastScreenX;
        private float lastScreenY;
        private double lastMoveTime;
        private double suppressSnapUntil;
        private double showSnapGuideUntil;
        private int observedHistoryRestoreVersion;
        private string activeMoveButton = string.Empty;
        private double moveButtonHoldStartTime;
        private double lastMoveButtonRepeatTime;
        private bool moveButtonMovedThisHold;

        private HudSnapResult activeSnap;
        private HudSnapResult lastVisibleSnap;

        public int MoveStep => config.MoveStep;

        public HudEditorWindow(HudLayoutController hudLayout, HudSnapController hudSnap, Configuration config)
            : base("HudNudge##HudNudgeEditor")
        {
            this.hudLayout = hudLayout;
            this.hudSnap = hudSnap;
            this.config = config;

            anchorIndex = Math.Max(0, Array.IndexOf(anchorKeys, config.Anchor));
            HideExtraTitleBarButtons();

            Flags |= ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoScrollWithMouse;
        }

        private static float Scale => ImGuiHelpers.GlobalScale;

        internal void HideExtraTitleBarButtons()
        {
            ShowCloseButton = false;
            AllowPinning = false;
            AllowClickthrough = false;
            AllowBackgroundBlur = false;
            IsPinned = false;
            IsClickthrough = false;
        }

        public override void Draw()
        {
            UpdateWindowPlacement();

            var hasSelection = hudLayout.TryGetSelectedScreenPosition(
                anchorKeys[anchorIndex],
                out var selectedName,
                out var posX,
                out var posY);
            UpdateSelectionState(hasSelection, selectedName, posX, posY);

            if (hasSelection)
                UpdateMovementTimer(posX, posY);

            SuppressSnapAfterHistoryRestore();

            var snapPreview = HandleSnapPreviewAndDelayedSnap(hasSelection);

            if (hasSelection)
            {
                DrawCross(posX, posY, new Vector4(1f, 0.5f, 0.1f, 1f));
                DrawSnapPreview(snapPreview);
            }

            DrawTopBar();
            DrawPrimaryControls(hasSelection);

            // Width 0 makes ImGui fit the width to the content; the height follows HUD Layout.
            ImGui.SetWindowSize(new Vector2(0, targetWindowHeight), ImGuiCond.Always);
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

            if (BeginFormTable("move_form"))
            {
                DrawFormLabel("Step");
                var step = config.MoveStep;
                ImGui.SetNextItemWidth(NumberInputWidth * Scale);
                if (ImGui.InputInt("##step", ref step))
                {
                    config.MoveStep = Math.Max(1, step);
                    config.Save();
                }

                DrawUnit();
                ImGui.EndTable();
            }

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

            if (BeginFormTable("position_form"))
            {
                DrawFormLabel("Anchor");
                ImGui.SetNextItemWidth(ComboWidth * Scale);
                if (ImGui.Combo("##anchor", ref anchorIndex, anchorNames, anchorNames.Length))
                {
                    config.Anchor = anchorKeys[anchorIndex];
                    config.Save();
                }

                DrawFormLabel("X");
                var editingX = DrawCoordinateInput("##x", ref screenXInput, 1, 0);

                DrawFormLabel("Y");
                var editingY = DrawCoordinateInput("##y", ref screenYInput, 0, 1);

                isEditingPositionInput = editingX || editingY;
                ImGui.EndTable();
            }

            if (ImGui.Button("Apply"))
                ApplyPositionInputs();
            DrawItemTooltip("Move the selected element to X and Y.");

            ImGui.SameLine();
            if (ImGuiComponents.IconButton("##copy", FontAwesomeIcon.Copy))
                copiedPosition = new CopiedPosition(screenXInput, screenYInput, anchorIndex);
            DrawItemTooltip("Copy this position.");

            ImGui.SameLine();
            ImGui.BeginDisabled(copiedPosition == null);
            if (ImGuiComponents.IconButton("##paste", FontAwesomeIcon.Paste) && copiedPosition is { } copied)
            {
                hudLayout.SetSelectedScreenPosition(copied.X, copied.Y, anchorKeys[copied.AnchorIndex]);
                positionInputsDirty = false;
            }
            ImGui.EndDisabled();

            if (copiedPosition is { } pasted)
                DrawItemTooltip($"Paste {pasted.X}, {pasted.Y} ({anchorNames[pasted.AnchorIndex].ToLowerInvariant()}).");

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
                MoveSelectedFromButton(scrollX * steps, scrollY * steps);
            }

            DrawUnit();
            return editing;
        }

        private void ApplyPositionInputs()
        {
            hudLayout.SetSelectedScreenPosition(screenXInput, screenYInput, anchorKeys[anchorIndex]);
            positionInputsDirty = false;
        }

        private void DrawSnapControls()
        {
            DrawSectionHeader("Snap", "Hold Shift while dragging to snap, even when this is off.");

            var snapWhileDragging = config.SnapWhileDragging;
            if (ImGui.Checkbox("Snap while dragging", ref snapWhileDragging))
            {
                config.SnapWhileDragging = snapWhileDragging;
                config.Save();
            }

            if (BeginFormTable("snap_form"))
            {
                DrawFormLabel("Mode");
                var modeIndex = Math.Max(0, Array.IndexOf(snapModes, config.SnapMode));
                ImGui.SetNextItemWidth(ComboWidth * Scale);
                if (ImGui.Combo("##snapMode", ref modeIndex, snapModeNames, snapModeNames.Length))
                {
                    config.SnapMode = snapModes[modeIndex];
                    config.Save();
                }

                DrawItemTooltip(
                    "HUD elements: snap to nearby HUD elements.\n"
                    + "Screen center: snap to the middle of the screen.\n"
                    + "Both: snap to either.");

                DrawFormLabel("Distance");
                var distance = config.SnapDistance;
                ImGui.SetNextItemWidth(NumberInputWidth * Scale);
                if (ImGui.InputInt("##snapDistance", ref distance))
                {
                    config.SnapDistance = Math.Max(1, distance);
                    config.Save();
                }

                DrawItemTooltip("How close an edge has to be before it snaps.");
                DrawUnit();
                ImGui.EndTable();
            }
        }

        private static void DrawSectionHeader(string title, string help)
        {
            ImGui.TextUnformatted(title);
            ImGui.SameLine();
            ImGuiComponents.HelpMarker(help);
        }

        /// <summary>A two-column table: labels on the left, controls on the right.</summary>
        private static bool BeginFormTable(string id)
        {
            if (!ImGui.BeginTable(id, 2, ImGuiTableFlags.SizingFixedFit))
                return false;

            ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("Control", ImGuiTableColumnFlags.WidthFixed);
            return true;
        }

        private static void DrawFormLabel(string label)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(label);
            ImGui.TableSetColumnIndex(1);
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

        private void UpdateWindowPlacement()
        {
            var isHudLayoutOpen = hudLayout.IsHudLayoutOpen;

            if (isHudLayoutOpen && !wasHudLayoutOpen)
                hasWindowPlacement = false;

            wasHudLayoutOpen = isHudLayoutOpen;

            if (!hudLayout.TryGetHudLayoutWindowBounds(out var hudPos, out var hudSize))
            {
                wasHudLayoutOpen = false;
                hasWindowPlacement = false;
                return;
            }

            targetWindowHeight = MathF.Max(MinWindowHeight, hudSize.Y);
            var followPos = hudPos + new Vector2(hudSize.X + OffsetX, OffsetY);
            var currentPos = ImGui.GetWindowPos();
            var hudLayoutMoved = !hasWindowPlacement || HasMoved(hudPos, lastHudLayoutWindowPos);
            var editorMoved = hasWindowPlacement
                              && HasMoved(currentPos, lastEditorFollowPos)
                              && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows)
                              && ImGui.IsMouseDragging(ImGuiMouseButton.Left);

            if (editorMoved && !hudLayoutMoved)
            {
                var targetHudPos = currentPos - new Vector2(hudSize.X + OffsetX, OffsetY);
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

        private void UpdateSelectionState(bool hasSelection, string selectedName, float screenX, float screenY)
        {
            if (!hasSelection)
            {
                inputsInitialized = false;
                positionInputsDirty = false;
                lastSelectedName = string.Empty;
                lastAnchorIndex = -1;
                activeSnap = default;
                lastVisibleSnap = default;
                return;
            }

            if (inputsInitialized && lastSelectedName == selectedName && lastAnchorIndex == anchorIndex)
            {
                SyncPositionInputs(screenX, screenY);
                return;
            }

            SetPositionInputs(screenX, screenY);
            positionInputsDirty = false;
            lastSelectedName = selectedName;
            lastAnchorIndex = anchorIndex;
            inputsInitialized = true;

            lastScreenX = screenX;
            lastScreenY = screenY;
            lastMoveTime = ImGui.GetTime();
        }

        private void SyncPositionInputs(float screenX, float screenY)
        {
            if (isEditingPositionInput || positionInputsDirty)
                return;

            SetPositionInputs(screenX, screenY);
        }

        private void SetPositionInputs(float screenX, float screenY)
        {
            screenXInput = (int)MathF.Round(screenX);
            screenYInput = (int)MathF.Round(screenY);
        }

        private void UpdateMovementTimer(float screenX, float screenY)
        {
            var moved =
                MathF.Abs(screenX - lastScreenX) > 0.5f ||
                MathF.Abs(screenY - lastScreenY) > 0.5f;

            if (!moved)
                return;

            lastScreenX = screenX;
            lastScreenY = screenY;
            positionInputsDirty = false;
            SetPositionInputs(screenX, screenY);
            lastMoveTime = ImGui.GetTime();
        }

        private void SuppressSnapAfterHistoryRestore()
        {
            if (observedHistoryRestoreVersion == hudLayout.HistoryRestoreVersion)
                return;

            observedHistoryRestoreVersion = hudLayout.HistoryRestoreVersion;
            activeSnap = default;
            lastVisibleSnap = default;
            showSnapGuideUntil = 0;
            suppressSnapUntil = ImGui.GetTime() + SnapMoveWindow + SnapApplyDelay;
            lastMoveTime = double.NegativeInfinity;
        }

        private HudSnapResult HandleSnapPreviewAndDelayedSnap(bool hasSelection)
        {
            if (!hasSelection || !IsSnapActive())
            {
                activeSnap = default;
                return default;
            }

            var now = ImGui.GetTime();

            if (now < suppressSnapUntil)
            {
                if (now < showSnapGuideUntil && lastVisibleSnap.Found)
                    return lastVisibleSnap;

                return default;
            }

            if (now - lastMoveTime >= SnapMoveWindow)
            {
                activeSnap = default;
                return default;
            }

            var snap = hudSnap.PreviewSelectedSnap(config.SnapDistance, config.SnapMode);

            if (!snap.Found)
            {
                activeSnap = default;
                return default;
            }

            activeSnap = snap;

            if (now - lastMoveTime < SnapApplyDelay)
                return activeSnap;

            ApplySnap(activeSnap, now);
            return lastVisibleSnap;
        }

        private bool IsSnapActive()
        {
            return config.SnapWhileDragging || ImGui.IsKeyDown(ImGuiKey.LeftShift) || ImGui.IsKeyDown(ImGuiKey.RightShift);
        }

        private void ApplySnap(HudSnapResult snap, double now)
        {
            var moveX = (int)MathF.Round(snap.DeltaX);
            var moveY = (int)MathF.Round(snap.DeltaY);

            if (moveX != 0 || moveY != 0)
                hudLayout.MoveSelected(moveX, moveY, HudMoveKind.Snap);

            lastVisibleSnap = snap;
            showSnapGuideUntil = now + SnapGuideDuration;
            suppressSnapUntil = now + SnapGuideDuration;
            activeSnap = default;
        }

        private void DrawSnapPreview(HudSnapResult snapPreview)
        {
            if (snapPreview.Found)
            {
                lastVisibleSnap = snapPreview;
                showSnapGuideUntil = ImGui.GetTime() + SnapPreviewDuration;
                DrawSnapGuide(snapPreview);
                return;
            }

            if (ImGui.GetTime() < showSnapGuideUntil && lastVisibleSnap.Found)
                DrawSnapGuide(lastVisibleSnap);
        }

        private void DrawDpad()
        {
            if (!ImGui.BeginTable("dpad", 3, ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoPadInnerX))
                return;

            ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(2, 2) * Scale);

            // Arrow buttons are square, one frame height wide.
            var cellWidth = ImGui.GetFrameHeight();
            ImGui.TableSetupColumn("left", ImGuiTableColumnFlags.WidthFixed, cellWidth);
            ImGui.TableSetupColumn("middle", ImGuiTableColumnFlags.WidthFixed, cellWidth);
            ImGui.TableSetupColumn("right", ImGuiTableColumnFlags.WidthFixed, cellWidth);

            var step = config.MoveStep;

            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(1);
            DrawMoveButton("##up", ImGuiDir.Up, 0, -step);

            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            DrawMoveButton("##left", ImGuiDir.Left, -step, 0);
            ImGui.TableSetColumnIndex(2);
            DrawMoveButton("##right", ImGuiDir.Right, step, 0);

            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(1);
            DrawMoveButton("##down", ImGuiDir.Down, 0, step);

            ImGui.PopStyleVar();
            ImGui.EndTable();
        }

        private void DrawMoveButton(string label, ImGuiDir direction, int dx, int dy)
        {
            var pressed = ImGui.ArrowButton(label, direction);
            var isHeld = ImGui.IsItemActive() && ImGui.IsMouseDown(ImGuiMouseButton.Left);
            var now = ImGui.GetTime();

            if (isHeld)
            {
                if (activeMoveButton != label)
                {
                    activeMoveButton = label;
                    moveButtonHoldStartTime = now;
                    lastMoveButtonRepeatTime = now;
                    moveButtonMovedThisHold = false;
                }

                if (!moveButtonMovedThisHold)
                {
                    MoveSelectedFromButton(dx, dy);
                    moveButtonMovedThisHold = true;
                    return;
                }

                if (now - moveButtonHoldStartTime < MoveButtonFirstRepeatDelay
                    || now - lastMoveButtonRepeatTime < MoveButtonRepeatDelay)
                    return;

                MoveSelectedFromButton(dx, dy);
                lastMoveButtonRepeatTime = now;
                return;
            }

            if (pressed && activeMoveButton != label)
                MoveSelectedFromButton(dx, dy);

            if (activeMoveButton == label && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                activeMoveButton = string.Empty;
                moveButtonMovedThisHold = false;
            }
        }

        private void MoveSelectedFromButton(int dx, int dy)
        {
            positionInputsDirty = false;
            hudLayout.MoveSelected(dx, dy);
        }

        private static void DrawCross(float screenX, float screenY, Vector4 glowColor)
        {
            var drawList = ImGui.GetForegroundDrawList();
            var pos = new Vector2(screenX, screenY);

            var core = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f));
            var glowOuter = ImGui.GetColorU32(new Vector4(glowColor.X, glowColor.Y, glowColor.Z, 0.08f));
            var glowMid = ImGui.GetColorU32(new Vector4(glowColor.X, glowColor.Y, glowColor.Z, 0.16f));
            var glowInner = ImGui.GetColorU32(new Vector4(glowColor.X, glowColor.Y, glowColor.Z, 0.28f));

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

            var guideColor = ImGui.GetColorU32(new Vector4(0.75f, 0.75f, 0.75f, 0.6f));
            var pointColor = ImGui.GetColorU32(new Vector4(0.75f, 0.75f, 0.75f, 0.8f));

            var start = viewport.Pos;
            var end = viewport.Pos + viewport.Size;

            if (MathF.Abs(snap.DeltaX) > 0.01f)
            {
                drawList.AddLine(
                    new Vector2(snap.TargetX, start.Y),
                    new Vector2(snap.TargetX, end.Y),
                    guideColor,
                    1.5f);
            }

            if (MathF.Abs(snap.DeltaY) > 0.01f)
            {
                drawList.AddLine(
                    new Vector2(start.X, snap.TargetY),
                    new Vector2(end.X, snap.TargetY),
                    guideColor,
                    1.5f);
            }

            const float markerSize = 5f;
            var target = new Vector2(snap.TargetX, snap.TargetY);

            drawList.AddCircleFilled(target, 3f, pointColor);

            drawList.AddLine(
                new Vector2(target.X - markerSize, target.Y),
                new Vector2(target.X + markerSize, target.Y),
                pointColor,
                1.5f);

            drawList.AddLine(
                new Vector2(target.X, target.Y - markerSize),
                new Vector2(target.X, target.Y + markerSize),
                pointColor,
                1.5f);
        }

        /// <summary>A position copied with the copy button, in the anchor it was copied with.</summary>
        private readonly record struct CopiedPosition(int X, int Y, int AnchorIndex);
    }
}
