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

    // Loot window (NeedGreed). LootWindow reads these every frame the window is open, so changes apply immediately.
    public bool ShowLootWindowRarity { get; set; } = true;                    // Enable/disable the rarity functionality on loot windows
    public LootIconShape LootIconShape { get; set; } = LootIconShape.Brackets; // what to draw around each item icon
    public bool PlayLootSound { get; set; } = true;                           // play a sound when a Superb+ item drops
    public int LootSoundEffect { get; set; } = 0;                              // which sound: an id from LootSound.Options

    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}

/// <summary>Shape drawn around each item's icon in the loot window. Add new shapes here, then handle them in LootWindow.</summary>
public enum LootIconShape
{
    Brackets = 0, // thin [ ] in the rarity colour
}

