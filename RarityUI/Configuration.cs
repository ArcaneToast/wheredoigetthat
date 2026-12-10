using Dalamud.Configuration;
using System;

namespace RarityUI;

/// <summary>
/// Saved plugin settings (stored by Dalamud as JSON in the pluginConfigs folder).
/// Add new user options here, then expose them in ConfigWindow.
/// </summary>
[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    // Tooltip features. ItemTooltip reads these on every tooltip refresh, so changes apply on the next hover.
    public bool ShowSourceLine { get; set; } = true;        // cyan "Source: ..." line under the item name
    public bool ShowRarityDecorations { get; set; } = true; // rarity bar + bracket frame

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
