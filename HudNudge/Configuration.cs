using Dalamud.Configuration;
using System;

namespace HudNudge;

/// <summary>Editor settings, saved as soon as they change.</summary>
[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public int MoveStep { get; set; } = 10;

    /// <summary>The anchor's key, such as "TopLeft".</summary>
    public string Anchor { get; set; } = "TopLeft";

    public bool SnapWhileDragging { get; set; }

    public HudSnapMode SnapMode { get; set; } = HudSnapMode.Both;

    public int SnapDistance { get; set; } = 30;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
