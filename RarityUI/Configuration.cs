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
    public bool ShowSourceLine { get; set; } = true;        // cyan "Source: ..." line under the item name
    public bool ShowRarityDecorations { get; set; } = true; // rarity bar + bracket frame

    public bool ShowLootWindowRarity { get; set; } = true; // Enable/disable the rarity functionality on loot windows

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
