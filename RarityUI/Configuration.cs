using Dalamud.Configuration;
using System;

namespace RarityUI;

[Serializable]
/// <summary>
/// Saved plugin settings (stored by Dalamud as JSON in the pluginConfigs folder).
/// Add new user options here, then expose them in ConfigWindow. Still the sample template values for now.
/// </summary>
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;

    public bool IsConfigWindowMovable { get; set; } = true;
    public bool SomePropertyToBeSavedAndWithADefault { get; set; } = true;

    // The below exists just to make saving less cumbersome
    public void Save()
    {
        Plugin.PluginInterface.SavePluginConfig(this);
    }
}
