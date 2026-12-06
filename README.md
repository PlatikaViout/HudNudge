# HudNudge

HudNudge is a Dalamud plugin that makes the native HUD Layout editor easier to use without replacing vanilla HUD editing. It adds snapping, undo/redo, precise coordinate placement, pixel nudging and keyboard shortcuts.

## Features

- Keeps the native HUD Layout workflow intact.
- Opens next to the HUD Layout window and stays attached to it. Dragging either window moves both.
- Moves the selected HUD element by a set number of pixels (the step size) with on-screen arrows or the arrow keys.
- Tracks undo and redo for HudNudge moves and native HUD Layout drags, with Ctrl+Z and Ctrl+Y.
- Lets you edit the selected element's position by anchor point: top left, top right, bottom left, bottom right or center. Press Enter in X or Y to apply, or scroll the mouse wheel over them to nudge.
- Copies one element's position and pastes it onto another, with the buttons or Ctrl+C and Ctrl+V.
- Snaps a dragged HUD element to nearby HUD elements, the screen center, or both, once you stop moving it. Hold Shift while dragging to snap, or turn on "Snap while dragging" to snap every drag. The snap distance is configurable.
- Remembers your step size, anchor and snap settings between sessions.

## Keyboard shortcuts

These work while HUD Layout is open, the game window has focus and you're not typing in a text field.

| Keys | Action |
| --- | --- |
| Arrow keys | Move the selected element by the step size. Hold to repeat. |
| Ctrl+Z | Undo the last move. |
| Ctrl+Y | Redo the last undone move. |
| Ctrl+C | Copy the selected element's position. |
| Ctrl+V | Move the selected element to the copied position. |
| Shift (hold) | Snap the element you're dragging once you stop moving it, even when "Snap while dragging" is off. |

The on-screen arrow buttons also repeat while held.

## Undo and redo

- Each step is one move of one element: a drag (with the snap that follows it), a typed or pasted position, or a burst of nudges with the arrow keys, the arrow buttons or the mouse wheel. A burst that ends where it started isn't a step.
- Undo/redo first selects the moved element through the native HUD editor list. If it can't be selected, the step stays in the history and the editor window says so; select the element yourself and press Undo again.
- The history starts fresh every time HUD Layout opens or you switch to another HUD layout, because both save or discard the changes.

## Commands

- `/hudnudge` opens the native HUD Layout editor.

## Research tools

The debug window used while building HudNudge (HUD element picker and HUD Layout event logging) is on the [`research` branch](https://github.com/PlatikaViout/HudNudge/tree/research). It isn't part of the released plugin.

## Installation

Add this URL in Dalamud settings:

`/xlsettings → Experimental → Custom Repositories`

```text
https://raw.githubusercontent.com/PlatikaViout/xiv-tools/main/pluginmaster.json
```

Then open `/xlplugins`, search for **HudNudge**, and install.

## Development

Build the plugin with:

```powershell
dotnet build HudNudge.sln --configuration Release
```

The packaged Release output is written to:

```text
HudNudge\bin\x64\Release\HudNudge\
```

## License

Licensed under the [GNU General Public License v3.0 or later](LICENSE).
