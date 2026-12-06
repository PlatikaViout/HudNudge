using System;
using System.Collections.Generic;
using System.Numerics;

namespace HudNudge
{
    /// <summary>The HUD element a move belongs to: the addon's id and name, and its overlay node in the HUD editor.</summary>
    public readonly record struct HudElementRef(ushort AddonId, string Name, uint NodeId)
    {
        public bool IsSame(HudElementRef other)
            => (AddonId != 0 && AddonId == other.AddonId) || Name.Equals(other.Name, StringComparison.Ordinal);

        public override string ToString() => $"{Name} (addon {AddonId}, node {NodeId})";
    }

    public enum HudMoveKind
    {
        /// <summary>Arrow keys, arrow buttons or typed coordinates.</summary>
        Nudge,

        /// <summary>A drag (or keyboard move) in the native editor.</summary>
        Drag,

        /// <summary>The snap HudNudge applies after a move: part of that move.</summary>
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
    /// arrow button) is one step, and so is a move with the snap that follows it.
    /// </summary>
    public sealed class HudUndoHistory
    {
        private const int MaxSteps = 100;

        // Nudges this close together (seconds) on the same element are one step.
        private const double NudgeMergeWindow = 1.0;

        // A snap this soon after a move on the same element belongs to that move.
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
            if (Vector2.DistanceSquared(move.From, move.To) < 0.01f)
                return false;

            if (TryMerge(move, now))
            {
                undo[^1] = undo[^1] with { To = move.To };
            }
            else
            {
                undo.Add(move);
                if (undo.Count > MaxSteps)
                    undo.RemoveAt(0);
            }

            redo.Clear();
            lastRecordTime = now;
            canMerge = true;
            return true;
        }

        private bool TryMerge(HudMove move, double now)
        {
            if (!canMerge || undo.Count == 0)
                return false;

            var last = undo[^1];
            if (!last.Element.IsSame(move.Element))
                return false;

            return move.Kind switch
            {
                HudMoveKind.Nudge => last.Kind == HudMoveKind.Nudge && now - lastRecordTime <= NudgeMergeWindow,
                HudMoveKind.Snap => now - lastRecordTime <= SnapMergeWindow,
                _ => false,
            };
        }

        public bool TryTakeUndo(out HudMove move) => TryTake(undo, out move);

        public bool TryTakeRedo(out HudMove move) => TryTake(redo, out move);

        private bool TryTake(List<HudMove> stack, out HudMove move)
        {
            canMerge = false;

            if (stack.Count == 0)
            {
                move = null!;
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
}
