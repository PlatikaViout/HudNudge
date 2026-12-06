using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using HudNudge.Windows;
using System;
using System.Runtime.InteropServices;

namespace HudNudge;

public unsafe sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/hudnudge";
    private const double FirstRepeatDelay = 0.50;
    private const double RepeatDelay = 0.10;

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

    public readonly WindowSystem WindowSystem = new("HudNudge");

    internal Configuration Configuration { get; }

    private readonly HudEditorWindow hudEditorWindow;
    private readonly HudLayoutController hudLayout;
    private readonly HudSnapController hudSnap;

    private bool movementKeysHeld;
    private bool undoKeysHeld;
    private bool redoKeysHeld;
    private double lastMovementTime;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        hudLayout = new HudLayoutController();
        hudSnap = new HudSnapController(hudLayout);
        hudEditorWindow = new HudEditorWindow(hudLayout, hudSnap, Configuration);

        WindowSystem.AddWindow(hudEditorWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the HUD editor."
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

        WindowSystem.RemoveAllWindows();
    }

    private static bool IsPhysicalKeyDown(VirtualKey key)
        => (GetAsyncKeyState((int)key) & 0x8000) != 0;

    private void Draw()
    {
        hudEditorWindow.IsOpen = hudLayout.IsHudLayoutOpen;
        hudEditorWindow.HideExtraTitleBarButtons();
        WindowSystem.Draw();
    }

    private void OpenHudLayoutEditor()
    {
        hudLayout.OpenHudLayoutEditor();
    }

    private void OnCommand(string command, string args)
    {
        args = args.Trim();

        if (string.IsNullOrEmpty(args))
        {
            OpenHudLayoutEditor();
            return;
        }

        hudLayout.HandleCommand(args);
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        hudLayout.Update();

        if (!ShouldHandleKeyboardMovement())
            return;

        if (HandleUndoHotkey())
            return;

        if (HandleRedoHotkey())
            return;

        var left = IsPhysicalKeyDown(VirtualKey.LEFT);
        var right = IsPhysicalKeyDown(VirtualKey.RIGHT);
        var up = IsPhysicalKeyDown(VirtualKey.UP);
        var down = IsPhysicalKeyDown(VirtualKey.DOWN);

        if (!left && !right && !up && !down)
        {
            movementKeysHeld = false;
            return;
        }

        BlockGameArrowKeyInput();

        if (!ShouldMoveNow())
            return;

        var step = hudEditorWindow.MoveStep;
        var dx = 0;
        var dy = 0;

        if (left) dx -= step;
        if (right) dx += step;
        if (up) dy -= step;
        if (down) dy += step;

        hudLayout.MoveSelected(dx, dy);
    }

    private bool HandleUndoHotkey()
    {
        var isUndoDown = IsPhysicalKeyDown(VirtualKey.CONTROL) && IsPhysicalKeyDown(VirtualKey.Z);

        if (!isUndoDown)
        {
            undoKeysHeld = false;
            return false;
        }

        BlockGameArrowKeyInput();
        if (undoKeysHeld)
            return true;

        undoKeysHeld = true;
        hudLayout.UndoLastMove();
        return true;
    }

    private bool HandleRedoHotkey()
    {
        var isRedoDown = IsPhysicalKeyDown(VirtualKey.CONTROL) && IsPhysicalKeyDown(VirtualKey.Y);

        if (!isRedoDown)
        {
            redoKeysHeld = false;
            return false;
        }

        BlockGameArrowKeyInput();
        if (redoKeysHeld)
            return true;

        redoKeysHeld = true;
        hudLayout.RedoLastMove();
        return true;
    }

    private bool ShouldHandleKeyboardMovement()
    {
        return hudLayout.IsHudLayoutOpen
               && hudEditorWindow.IsOpen
               && !ImGui.GetIO().WantTextInput;
    }

    private bool ShouldMoveNow()
    {
        var now = ImGui.GetTime();

        if (!movementKeysHeld)
        {
            movementKeysHeld = true;
            lastMovementTime = now;
            return true;
        }

        if (now - lastMovementTime < FirstRepeatDelay + RepeatDelay)
            return false;

        lastMovementTime = now - FirstRepeatDelay;
        return true;
    }

    private static void BlockGameArrowKeyInput()
    {
        KeyState[VirtualKey.LEFT] = false;
        KeyState[VirtualKey.RIGHT] = false;
        KeyState[VirtualKey.UP] = false;
        KeyState[VirtualKey.DOWN] = false;
    }
}
