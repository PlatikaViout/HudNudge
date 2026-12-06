using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace HudNudge;

/// <summary>The HUD element a move belongs to: its addon's id and name.</summary>
public readonly record struct HudElementRef(ushort AddonId, string Name)
{
    public bool IsSame(HudElementRef other)
        => (AddonId != 0 && AddonId == other.AddonId) || Name.Equals(other.Name, StringComparison.Ordinal);

    public override string ToString() => $"{Name} (addon {AddonId})";
}

/// <summary>What made a move. It decides which moves merge into one undo step.</summary>
public enum HudMoveKind
{
    /// <summary>Arrow keys, arrow buttons or the mouse wheel over X or Y.</summary>
    Nudge,

    /// <summary>Typed coordinates or a paste: always a step of its own.</summary>
    Place,

    /// <summary>A move made with the native editor (a drag).</summary>
    Drag,

    /// <summary>The snap HudNudge applies after a drag: part of that drag.</summary>
    Snap,
}

/// <summary>One undo step: an element moved from one overlay position to another.</summary>
public sealed record HudMove(HudElementRef Element, Vector2 From, Vector2 To, HudMoveKind Kind)
{
    public override string ToString() => $"{Kind} {Element} ({From.X}, {From.Y}) -> ({To.X}, {To.Y})";
}

/// <summary>
/// Undo and redo stacks. Undo puts an element back at <see cref="HudMove.From"/>, redo at
/// <see cref="HudMove.To"/>. A burst of nudges on one element (holding an arrow key, clicking an
/// arrow button) is one step, and so is a drag with the snap that follows it.
/// </summary>
public sealed class HudUndoHistory
{
    private const int MaxSteps = 100;

    // Nudges this close together (seconds) on the same element are one step.
    private const double NudgeMergeWindow = 1.0;

    // A snap this soon after a drag of the same element belongs to that drag.
    private const double SnapMergeWindow = 3.0;

    private readonly List<HudMove> undo = new();
    private readonly List<HudMove> redo = new();
    private double lastRecordTime = double.NegativeInfinity;

    // False after an undo or redo, so the next move starts a new step.
    private bool canMerge;

    public int UndoCount => undo.Count;
    public int RedoCount => redo.Count;

    /// <summary>Adds a move done by the user. Returns false if it changed nothing.</summary>
    public bool Record(HudMove move, double now)
    {
        if (IsNoMove(move.From, move.To))
            return false;

        var merges = CanMergeWithLast(move, now);

        redo.Clear();
        lastRecordTime = now;
        canMerge = true;

        if (!merges)
        {
            undo.Add(move);
            if (undo.Count > MaxSteps)
                undo.RemoveAt(0);

            return true;
        }

        var merged = undo[^1] with { To = move.To };

        if (IsNoMove(merged.From, merged.To))
        {
            // Back where it started, such as a nudge right and then left: there's nothing to undo.
            undo.RemoveAt(undo.Count - 1);
            canMerge = false;
        }
        else
        {
            undo[^1] = merged;
        }

        return true;
    }

    private bool CanMergeWithLast(HudMove move, double now)
    {
        if (!canMerge || undo.Count == 0)
            return false;

        var last = undo[^1];
        if (!last.Element.IsSame(move.Element))
            return false;

        return move.Kind switch
        {
            HudMoveKind.Nudge => last.Kind == HudMoveKind.Nudge && now - lastRecordTime <= NudgeMergeWindow,
            HudMoveKind.Snap => last.Kind == HudMoveKind.Drag && now - lastRecordTime <= SnapMergeWindow,
            _ => false,
        };
    }

    private static bool IsNoMove(Vector2 from, Vector2 to) => Vector2.DistanceSquared(from, to) < 0.01f;

    /// <summary>Takes the last step off the undo stack, or off the redo stack for a redo.</summary>
    public bool TryTake(bool isRedo, [NotNullWhen(true)] out HudMove? move)
    {
        var stack = isRedo ? redo : undo;
        canMerge = false;

        if (stack.Count == 0)
        {
            move = null;
            return false;
        }

        move = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return true;
    }

    /// <summary>The move was undone (or redone): it goes on the other stack.</summary>
    public void Applied(HudMove move, bool wasRedo) => (wasRedo ? undo : redo).Add(move);

    /// <summary>The move couldn't be applied: it goes back where it came from.</summary>
    public void Return(HudMove move, bool wasRedo) => (wasRedo ? redo : undo).Add(move);

    public void Clear()
    {
        undo.Clear();
        redo.Clear();
        canMerge = false;
    }
}
