# HudNudge

HudNudge is a Dalamud plugin that makes the native HUD Layout editor easier to use without replacing vanilla HUD editing. It adds snapping, undo/redo, precise coordinate placement, pixel nudging and keyboard shortcuts.

## Features

- Keeps the native HUD Layout workflow intact.
- Opens next to the HUD Layout window and stays attached to it. Dragging either window moves both.
- Moves the selected HUD element pixel-by-pixel with on-screen arrows or keyboard arrow keys.
- Supports configurable movement step size.
- Tracks undo and redo for HudNudge moves and native HUD Layout drags, with Ctrl+Z and Ctrl+Y.
- Lets you edit the selected element position by anchor point: top left, top right, bottom left, bottom right or center. Press Enter in X or Y to apply, or scroll the mouse wheel over them to nudge.
- Copies one element's position and pastes it onto another.
- Snaps HUD elements to nearby HUD elements, the screen center, or both, within a configurable distance.
- Temporarily enables snapping with Shift, or keeps snapping enabled while dragging.
- Remembers your step size, anchor and snap settings between sessions.

## Keyboard shortcuts

These work while HUD Layout is open and you're not typing in a text field.

| Keys | Action |
| --- | --- |
| Arrow keys | Move the selected element by the step size. Hold to repeat. |
| Ctrl+Z | Undo the last move. |
| Ctrl+Y | Redo the last undone move. |
| Shift (hold) | Snap while dragging, even when snapping is off. |

The on-screen arrow buttons also repeat while held.

## Undo and redo

- Each step is one move of one element: a drag, a burst of arrow-key or arrow-button nudges, or typed coordinates. A snap belongs to the move before it.
- Undo/redo first selects the moved element through the native HUD editor list. If it can't be selected, the step stays in the history and the editor window says so; select the element yourself and press Undo again.
- The history starts fresh every time HUD Layout opens, because closing it saves or discards the changes.

## Commands

- `/hudnudge` opens the native HUD Layout editor.
- `/hudnudge save` clicks the native HUD Layout save button.
- `/hudnudge undo` restores the last tracked movement.
- `/hudnudge redo` reapplies the last undone movement.
- `/hudnudge move <dx> <dy>` moves the selected HUD element by a pixel delta. Alias: `delta`.
- `/hudnudge position <x> <y>` places the selected HUD element at absolute top-left screen coordinates. Aliases: `pos`, `set`.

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
