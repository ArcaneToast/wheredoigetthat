using System;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace RarityUI.Windows;

/// <summary>
/// Settings window, opened from the plugin installer's cog button.
/// Each checkbox saves immediately; the tooltip picks the change up the next time you hover an item.
/// </summary>
public class ConfigWindow : Window, IDisposable
{
    private readonly Configuration configuration;
    private readonly LootSound lootSound; // for the sound preview button

    // "###" keeps the ImGui window ID constant even if the visible title changes.
    public ConfigWindow(Plugin plugin) : base("Where Do I Get That? Settings###RarityUIConfig")
    {
        Flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize;
        configuration = plugin.Configuration;
        lootSound = plugin.LootSound;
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

        ImGui.Spacing();
        ImGui.TextUnformatted("Loot window");
        ImGui.Separator();

        var showLoot = configuration.ShowLootWindowRarity;
        if (ImGui.Checkbox("Show rarity in the loot window", ref showLoot))
        {
            configuration.ShowLootWindowRarity = showLoot;
            configuration.Save();
        }
        HelpText("Marks each item in the Need / Greed / Pass window with its rarity colour, without hovering it.");

        // Sub-options: which items get brackets, icon shape, sound on/off, which sound.
        // All greyed out while the feature is off.
        ImGui.Indent();
        using (ImRaii.Disabled(!showLoot))
        {
            ImGui.SetNextItemWidth(150);
            using (var filterCombo = ImRaii.Combo("Show brackets on", FilterName(configuration.LootIconFilter)))
            {
                if (filterCombo)
                {
                    foreach (var filter in Enum.GetValues<LootIconFilter>())
                    {
                        if (ImGui.Selectable(FilterName(filter), filter == configuration.LootIconFilter))
                        {
                            configuration.LootIconFilter = filter;
                            configuration.Save();
                        }
                    }
                }
            }
            HelpText("Which loot window items get rarity brackets around their icon. The sound below has its own setting.");

            using (ImRaii.Disabled(configuration.LootIconFilter == LootIconFilter.Off))
            {
                ImGui.SetNextItemWidth(150);
                using (var combo = ImRaii.Combo("Icon shape", ShapeName(configuration.LootIconShape)))
                {
                    if (combo)
                    {
                        foreach (var shape in Enum.GetValues<LootIconShape>())
                        {
                            if (ImGui.Selectable(ShapeName(shape), shape == configuration.LootIconShape))
                            {
                                configuration.LootIconShape = shape;
                                configuration.Save();
                            }
                        }
                    }
                }
            }

            // Sound for Superb+ drops, part of the loot window feature (greyed out with it).
            var playSound = configuration.PlayLootSound;
            if (ImGui.Checkbox("Play a sound for Superb or better items", ref playSound))
            {
                configuration.PlayLootSound = playSound;
                configuration.Save();
            }
            HelpText("Plays a sound when a Superb or rarer item appears in the loot window. Its volume follows the game's Master and System Sounds volume.");

            using (ImRaii.Disabled(!playSound))
            {
                ImGui.SetNextItemWidth(180);
                using (var soundCombo = ImRaii.Combo("##LootSoundEffect", LootSound.NameOf(configuration.LootSoundEffect)))
                {
                    if (soundCombo)
                    {
                        foreach (var (id, name) in LootSound.Options)
                        {
                            if (ImGui.Selectable(name, id == configuration.LootSoundEffect))
                            {
                                configuration.LootSoundEffect = id;
                                configuration.Save();
                            }
                        }
                    }
                }

                // Preview: plays the selected sound exactly as a Superb drop would.
                ImGui.SameLine();
                if (ImGuiComponents.IconButton(FontAwesomeIcon.Play))
                    lootSound.PlayEffect(configuration.LootSoundEffect);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Preview");
                ImGui.SameLine();
                ImGui.TextUnformatted("Sound effect");
            }
        }
        ImGui.Unindent();
    }

    /// <summary>Display name for each "Show brackets on" option in the dropdown.</summary>
    private static string FilterName(LootIconFilter filter) => filter switch
    {
        LootIconFilter.AllItems => "All items",
        LootIconFilter.SuperbOrHigher => "Superb or higher",
        LootIconFilter.Off => "None",
        _ => filter.ToString(),
    };

    /// <summary>Display name for each loot icon shape in the dropdown.</summary>
    private static string ShapeName(LootIconShape shape) => shape switch
    {
        LootIconShape.Brackets => "Brackets [ ]",
        _ => shape.ToString(),
    };

    private static void HelpText(string text)
    {
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }
}
