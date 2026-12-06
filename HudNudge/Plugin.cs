using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using System;
using System.Runtime.InteropServices;

namespace HudNudge;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/hudnudge";

    [PluginService]
    internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    [PluginService]
    internal static ICommandManager CommandManager { get; private set; } = null!;

    [PluginService]
    internal static IGameGui GameGui { get; private set; } = null!;

    [PluginService]
    internal static IFramework Framework { get; private set; } = null!;

    [PluginService]
    internal static IPluginLog Log { get; private set; } = null!;

    [PluginService]
    internal static IKeyState KeyState { get; private set; } = null!;

    private readonly WindowSystem windowSystem = new("HudNudge");
    private readonly Configuration configuration;
    private readonly HudLayoutController hudLayout;
    private readonly HudEditorWindow hudEditorWindow;

    private readonly HoldRepeat arrowKeyRepeat = new();
    private bool undoKeysHeld;
    private bool redoKeysHeld;
    private bool copyKeysHeld;
    private bool pasteKeysHeld;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public Plugin()
    {
        configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        hudLayout = new HudLayoutController();
        hudEditorWindow = new HudEditorWindow(hudLayout, new HudSnapController(hudLayout), configuration);

        windowSystem.AddWindow(hudEditorWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the HUD Layout editor."
        });

        PluginInterface.UiBuilder.Draw += Draw;
        PluginInterface.UiBuilder.OpenMainUi += OpenHudLayoutEditor;
        Framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        PluginInterface.UiBuilder.OpenMainUi -= OpenHudLayoutEditor;
        PluginInterface.UiBuilder.Draw -= Draw;
        CommandManager.RemoveHandler(CommandName);

        windowSystem.RemoveAllWindows();
    }

    private static bool IsPhysicalKeyDown(VirtualKey key)
        => (GetAsyncKeyState((int)key) & 0x8000) != 0;

    private void Draw()
    {
        hudEditorWindow.IsOpen = hudLayout.IsHudLayoutOpen;
        windowSystem.Draw();
    }

    private void OpenHudLayoutEditor()
    {
        hudLayout.OpenHudLayoutEditor();
    }

    private void OnCommand(string command, string args)
    {
        OpenHudLayoutEditor();
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        hudLayout.Update();

        if (!ShouldHandleKeyboard())
            return;

        if (HandleHotkey(VirtualKey.Z, ref undoKeysHeld, hudLayout.UndoLastMove)
            || HandleHotkey(VirtualKey.Y, ref redoKeysHeld, hudLayout.RedoLastMove)
            || HandleHotkey(VirtualKey.C, ref copyKeysHeld, hudEditorWindow.CopyPosition)
            || HandleHotkey(VirtualKey.V, ref pasteKeysHeld, hudEditorWindow.PastePosition))
            return;

        HandleArrowKeys();
    }

    /// <summary>Ctrl plus <paramref name="key"/>: runs <paramref name="action"/> once per press.</summary>
    private static bool HandleHotkey(VirtualKey key, ref bool held, Action action)
    {
        if (!IsPhysicalKeyDown(VirtualKey.CONTROL) || !IsPhysicalKeyDown(key))
        {
            held = false;
            return false;
        }

        // Keep the game from also acting on the key, such as a camera keybind on V. The arrow keys do
        // nothing while a shortcut is held, so they're kept from the game too.
        KeyState[key] = false;
        BlockGameArrowKeyInput();

        if (!held)
        {
            held = true;
            action();
        }

        return true;
    }

    /// <summary>The arrow keys move the selected element by the step size, repeating while held.</summary>
    private void HandleArrowKeys()
    {
        var left = IsPhysicalKeyDown(VirtualKey.LEFT);
        var right = IsPhysicalKeyDown(VirtualKey.RIGHT);
        var up = IsPhysicalKeyDown(VirtualKey.UP);
        var down = IsPhysicalKeyDown(VirtualKey.DOWN);
        var anyHeld = left || right || up || down;

        if (anyHeld)
            BlockGameArrowKeyInput();

        if (!arrowKeyRepeat.Update(anyHeld, ImGui.GetTime()))
            return;

        var step = configuration.MoveStep;
        var dx = 0;
        var dy = 0;

        if (left) dx -= step;
        if (right) dx += step;
        if (up) dy -= step;
        if (down) dy += step;

        hudLayout.MoveSelected(dx, dy);
    }

    // The keys are read straight from the keyboard, so only while the game has focus: not while you
    // type in another window or an ImGui text field.
    private bool ShouldHandleKeyboard()
    {
        return hudLayout.IsHudLayoutOpen
               && !ImGui.GetIO().WantTextInput
               && Util.ApplicationIsActivated();
    }

    private static void BlockGameArrowKeyInput()
    {
        KeyState[VirtualKey.LEFT] = false;
        KeyState[VirtualKey.RIGHT] = false;
        KeyState[VirtualKey.UP] = false;
        KeyState[VirtualKey.DOWN] = false;
    }
}
