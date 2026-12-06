# HudNudge

HudNudge is a Dalamud plugin that makes the native HUD Layout editor easier to use without replacing vanilla HUD editing. It adds snapping, undo/redo, precise coordinate placement, and pixel placement with arrow buttons or keyboard arrow keys.

## Features

- Keeps the native HUD Layout workflow intact.
- Opens next to the HUD Layout window and stays attached to it. Dragging either window moves both.
- Moves the selected HUD element pixel-by-pixel with on-screen arrows or keyboard arrow keys.
- Supports configurable movement step size.
- Tracks undo and redo for HudNudge moves and native HUD Layout drags, with Ctrl+Z and Ctrl+Y.
- Lets you edit the selected element position by anchor point: top left, top right, bottom left, bottom right or center.
- Snaps HUD elements to nearby HUD elements, the screen center, or both, within a configurable distance.
- Temporarily enables snapping with Shift, or keeps snapping enabled while dragging.
- Includes debug tools for HUD element selection and HUD Layout event logging.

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
- Undo/redo first selects the moved element, through the native HUD editor list, or by clicking it when the list can't. If it can't be selected, the step stays in the history and the editor window says so; select the element yourself and press Undo again.
- The history starts fresh every time HUD Layout opens, because closing it saves or discards the changes.

## Commands

- `/hudnudge` opens the native HUD Layout editor.
- `/hudnudge save` clicks the native HUD Layout save button.
- `/hudnudge undo` restores the last tracked movement.
- `/hudnudge redo` reapplies the last undone movement.
- `/hudnudge move <dx> <dy>` moves the selected HUD element by a pixel delta. Alias: `delta`.
- `/hudnudge position <x> <y>` places the selected HUD element at absolute top-left screen coordinates. Aliases: `pos`, `set`.
- `/hudnudge debug` opens the debug tools window. Alias: `dev`.
- `/hudnudge logevents` toggles HUD Layout event logging.

## Research tools

This branch keeps the tools used while building HudNudge. They aren't part of the released plugin.

- `/hudnudge debug` opens the debug window: an element picker and HUD Layout event logging. Note: its picker sends Hud sheet rows, which is wrong for anything past the pet hotbar (see below).
- `tools/hudtable.py` prints the game's HUD layout table straight from `ffxiv_dx11.exe`: table position, Hud sheet row, flags and addon name. The HUD editor's element list selects by **table position**; the Hud sheet row only matches it for hotbars 1-10 and the pet hotbar.

  ```powershell
  python tools/hudtable.py "<game folder>\game\ffxiv_dx11.exe"
  ```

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

HudNudge is licensed under the GNU General Public License v3.0 or later.

Copyright (C) 2026 Plati

When redistributing or modifying this project, preserve the original copyright notice and attribution.

See [LICENSE](LICENSE) for the full license text.