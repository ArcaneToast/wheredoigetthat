using System;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace RarityUI.Windows;

/// <summary>
/// Settings window, opened from the plugin installer's cog button.
/// Each checkbox saves immediately; the tooltip picks the change up the next time you hover an item.
/// </summary>
public class ConfigWindow : Window, IDisposable
{
    private readonly Configuration configuration;

    // "###" keeps the ImGui window ID constant even if the visible title changes.
    public ConfigWindow(Plugin plugin) : base("Where Do I Get That? Settings###RarityUIConfig")
    {
        Flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize;
        configuration = plugin.Configuration;
    }

    public void Dispose() { }

    public override void Draw()
    {
        ImGui.TextUnformatted("Item tooltips");
        ImGui.Separator();

        var showSource = configuration.ShowSourceLine;
        if (ImGui.Checkbox("Show item source", ref showSource))
        {
            configuration.ShowSourceLine = showSource;
            configuration.Save();
        }
        HelpText("Adds a line under the item name saying where the item comes from.");

        var showRarity = configuration.ShowRarityDecorations;
        if (ImGui.Checkbox("Show rarity bar and frame", ref showRarity))
        {
            configuration.ShowRarityDecorations = showRarity;
            configuration.Save();
        }
        HelpText("Adds a rarity-coloured bar and bracket frame to the tooltip header.");
    }

    private static void HelpText(string text)
    {
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }
}
