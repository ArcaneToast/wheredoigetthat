using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;

namespace RarityUI.Windows;

/// <summary>
/// "Where Do I Get This?" window, opened from an item's right-click menu (see Plugin.OnContextMenuOpened).
/// </summary>
public class MainWindow : Window, IDisposable
{
    private const float IconSize = 96;
    private const float NameFontScale = 1.6f;
    private const float BarSegmentHeight = 6;
    private const float BarPadding = 8;   // space around the segments inside the bar's background band

    private static readonly Vector4 SourceColour = new(0f, 1f, 1f, 1f);            // same cyan as the tooltip
    private static readonly Vector4 UnlitSegmentColour = new(0.25f, 0.25f, 0.25f, 1f);
    private static readonly Vector4 BarBackgroundColour = new(0.12f, 0.13f, 0.2f, 1f);

    private readonly Plugin plugin;
    private uint itemId;   // base item id (no HQ/collectable offset); 0 = nothing selected yet
    private bool isHq;

    // "###" keeps the ImGui window ID constant even if the visible title changes.
    public MainWindow(Plugin plugin) : base("Where Do I Get This?###WDIGTItemWindow")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(500, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void Dispose() { }

    /// <summary>Show this item in the window and open it.</summary>
    public void ShowItem(uint baseItemId, bool hq)
    {
        itemId = baseItemId;
        isHq = hq;
        IsOpen = true;
    }

    public override void Draw()
    {
        if (itemId == 0 || !Plugin.DataManager.GetExcelSheet<Item>().TryGetRow(itemId, out var item))
        {
            ImGui.TextDisabled("Right-click an item and choose \"Where Do I Get This?\".");
            return;
        }

        var info = plugin.EdbLookup.Get(itemId); // null if the item isn't in eorzeadatabase.json
        var scale = ImGuiHelpers.GlobalScale;

        DrawHeader(item, info, scale);
        ImGui.Spacing();
        DrawRarityBar(info, scale);
        ImGui.Spacing();

        // ---- Acquisition details (placeholder)
        ImGui.TextWrapped("Comes from duty: to be implemented maybe with garland tools or something idk");
    }

    /// <summary>Icon on the left; name, Source • Rarity and description on the right.</summary>
    private void DrawHeader(Item item, ItemSourceInfo? info, float scale)
    {
        var icon = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(item.Icon, isHq)).GetWrapOrEmpty();
        ImGui.Image(icon.Handle, new Vector2(IconSize, IconSize) * scale);

        ImGui.SameLine();
        ImGui.BeginGroup();

        // Name, drawn larger than normal text.
        ImGui.SetWindowFontScale(NameFontScale);
        ImGui.TextUnformatted(item.Name.ExtractText() + (isHq ? " (HQ)" : ""));
        ImGui.SetWindowFontScale(1f);

        // "Source: X • Rarity" on one line, each part in its own colour.
        ImGui.TextColored(SourceColour, $"Source: {info?.SourceName ?? "Unknown"}");
        if (info is { RarityName.Length: > 0 })
        {
            ImGui.SameLine(0, 0);
            ImGui.TextUnformatted(" • ");
            ImGui.SameLine(0, 0);
            ImGui.TextColored(info.RarityColour, info.RarityName);
        }

        // In-game description (plain text; game formatting codes stripped).
        ImGui.Spacing();
        ImGui.PushTextWrapPos(0); // wrap at the window's right edge
        ImGui.TextUnformatted(item.Description.ExtractText());
        ImGui.PopTextWrapPos();

        ImGui.EndGroup();
    }

    /// <summary>Full-width band with 7 segments; tier N lights N+1 segments in the rarity colour.</summary>
    private static void DrawRarityBar(ItemSourceInfo? info, float scale)
    {
        var drawList = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var padding = BarPadding * scale;
        var bandHeight = BarSegmentHeight * scale + padding * 2;

        // Background band
        drawList.AddRectFilled(start, start + new Vector2(width, bandHeight), ImGui.GetColorU32(BarBackgroundColour));

        // Segments
        const int count = RarityDecorations.SegmentCount;
        var gap = padding;
        var segmentWidth = (width - padding * 2 - gap * (count - 1)) / count;
        for (var i = 0; i < count; i++)
        {
            var lit = info != null && i <= info.RarityTier;
            var colour = lit ? info!.RarityColour : UnlitSegmentColour;
            var min = start + new Vector2(padding + i * (segmentWidth + gap), padding);
            drawList.AddRectFilled(min, min + new Vector2(segmentWidth, BarSegmentHeight * scale), ImGui.GetColorU32(colour));
        }

        // Reserve the space we just drew into so the next ImGui item goes below it.
        ImGui.Dummy(new Vector2(width, bandHeight));
    }
}
