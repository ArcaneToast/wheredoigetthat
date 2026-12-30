using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using Dalamud.Utility;
using Lumina.Excel.Sheets;

namespace RarityUI.Windows;

/// <summary>
/// "Where Do I Get That?" window, opened from an item's right-click menu (see ItemContextMenu).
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
    private static readonly Vector4 InfoLineBackgroundColour = new(0.15f, 0.15f, 0.15f, 1f); // dark grey band behind the level line
    private const float InfoLinePadding = 4;  // space above / below the text inside the grey band

    // Garland Tools "Source" section
    private const float SourceIconSize = 32;       // quest genre / duty icons
    private const float SmallIconSize = 20;        // required item / currency icons
    private static readonly Vector4 SectionTitleColour = new(1f, 0.85f, 0.45f, 1f);  // gold, like in-game headings
    private static readonly Vector4 DetailColour = new(0.7f, 0.7f, 0.7f, 1f);

    private readonly Plugin plugin;
    private readonly GarlandTools garland = new(); // downloads + caches item sources from garlandtools.org
    private uint itemId;   // base item id (no HQ/collectable offset); 0 = nothing selected yet
    private bool isHq;
    private readonly Stack<(uint ItemId, bool Hq)> history = new(); // items we came from, for the Back button
    private int chipCounter; // gives each item chip a unique ImGui ID within a frame

    // "###" keeps the ImGui window ID constant even if the visible title changes.
    public MainWindow(Plugin plugin) : base("Where Do I Get That?###WDIGTItemWindow")
    {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(500, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void Dispose() => garland.Dispose();

    /// <summary>Show this item in the window and open it.</summary>
    public void ShowItem(uint baseItemId, bool hq)
    {
        history.Clear(); // opened fresh from a right-click menu
        itemId = baseItemId;
        isHq = hq;
        IsOpen = true;
    }

    public override void Draw()
    {
        if (itemId == 0 || !Plugin.DataManager.GetExcelSheet<Item>().TryGetRow(itemId, out var item))
        {
            ImGui.TextDisabled("Right-click an item and choose \"Where Do I Get That?\".");
            return;
        }

        var info = plugin.EdbLookup.Get(itemId); // null if the item isn't in eorzeadatabase.json
        var scale = ImGuiHelpers.GlobalScale;
        chipCounter = 0;

        // Back to the previous item after following a required item / currency from the Source section
        if (history.Count > 0)
        {
            if (ImGui.SmallButton("< Back"))
            {
                (itemId, isHq) = history.Pop();
                return; // draw the previous item next frame
            }
            ImGui.Spacing();
        }

        DrawHeader(item, info, scale);
        ImGui.Spacing();
        DrawRarityBar(info, scale);
        ImGui.Spacing();
        DrawInfoLine(item, scale);

        // ---- Acquisition details from Garland Tools
        DrawGarlandSources(scale);

        // ---- Our own note about the item, from eorzeadatabase.json
        DrawCustomComment(info);
    }

    /// <summary>"Custom Comment" heading (same gold as the Source heading) + the item's customComment. Hidden if empty.</summary>
    private static void DrawCustomComment(ItemSourceInfo? info)
    {
        if (string.IsNullOrWhiteSpace(info?.Comment))
            return;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextColored(SectionTitleColour, "Custom Comment");
        ImGui.PushTextWrapPos(0); // wrap at the window's right edge
        ImGui.TextUnformatted(info.Comment);
        ImGui.PopTextWrapPos();
    }

    /// <summary>Icon on the left; Name, Source, Rarity and description on the right.</summary>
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
            ImGui.TextColored(info.RarityColour, $"Rarity: {info?.RarityName ?? "Unknown"}");
        }

        // In-game description (plain text; game formatting codes stripped).
        ImGui.Spacing();
        ImGui.PushTextWrapPos(0); // wrap at the window's right edge
        ImGui.TextUnformatted(item.Description.ExtractText());
        ImGui.PopTextWrapPos();

        ImGui.EndGroup();
    }

    /// <summary>
    /// "Level 100 • Item Level 730 • Gunbreaker's Arm", centred on a full-width dark grey band.
    /// Level and item level only for gear; any part that's missing is left out, and the line is skipped if all are.
    /// </summary>
    private static void DrawInfoLine(Item item, float scale)
    {
        var parts = new List<string>();
        var isGear = item.EquipSlotCategory.RowId != 0; // only equippable items show levels in-game
        if (isGear && item.LevelEquip > 0)
            parts.Add($"Level {item.LevelEquip}");
        if (isGear && item.LevelItem.RowId > 0)
            parts.Add($"Item Level {item.LevelItem.RowId}");
        var category = item.ItemUICategory.ValueNullable?.Name.ExtractText();
        if (!string.IsNullOrEmpty(category))
            parts.Add(category);
        if (parts.Count == 0)
            return;

        var text = string.Join(" \u2022 ", parts);
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var padding = InfoLinePadding * scale;
        var textSize = ImGui.CalcTextSize(text);
        var bandHeight = textSize.Y + padding * 2;

        // Background band across the whole width, then the text centred on it
        ImGui.GetWindowDrawList().AddRectFilled(start, start + new Vector2(width, bandHeight),
                                                ImGui.GetColorU32(InfoLineBackgroundColour));
        ImGui.SetCursorScreenPos(start + new Vector2(Math.Max(0, (width - textSize.X) / 2), padding));
        ImGui.TextUnformatted(text);

        // Move the cursor below the band so the next section starts after it
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(width, bandHeight));
        ImGui.Spacing();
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

    // ================================================================ Garland Tools "Source" section

    /// <summary>Quests, duties, exchanges etc. that give this item, downloaded from Garland Tools.</summary>
    private void DrawGarlandSources(float scale)
    {
        ImGui.Separator();
        ImGui.TextColored(SectionTitleColour, "Source");

        var result = garland.Get(itemId);
        switch (result.Status)
        {
            case GarlandStatus.Loading:
                ImGui.TextDisabled("Loading from Garland Tools...");
                return;
            case GarlandStatus.NotFound:
                ImGui.TextDisabled("Garland Tools has no entry for this item.");
                return;
            case GarlandStatus.Failed:
                ImGui.TextDisabled($"Couldn't reach Garland Tools ({result.Error}).");
                ImGui.SameLine();
                if (ImGui.SmallButton("Retry"))
                    garland.Retry(itemId);
                return;
        }

        var sources = result.Sources!;
        var expansion = GarlandTools.ExpansionName(sources.Patch);
        if (expansion.Length > 0)
            ImGui.TextColored(DetailColour, $"Added in {expansion} (Patch {sources.Patch:0.0#})");

        if (sources.IsEmpty)
            ImGui.TextDisabled("No known source (it may be from an event, the Mog Station, or not obtainable).");

        foreach (var quest in sources.Quests)
            DrawQuest(quest, scale);
        foreach (var duty in sources.Duties)
            DrawDuty(duty, scale);
        foreach (var shop in sources.Shops)
            DrawShop(shop, scale);
        DrawOtherSources(sources);

        ImGui.Spacing();
        if (ImGui.SmallButton("Open on Garland Tools"))
            Util.OpenLink($"https://www.garlandtools.org/db/#item/{itemId}");
    }

    /// <summary>Genre icon, then quest name / level / expansion / location, required items and prerequisite quests.</summary>
    private void DrawQuest(GarlandQuest quest, float scale)
    {
        ImGui.Spacing();
        DrawIcon(QuestGenreIcon(quest.GenreId), SourceIconSize, scale);
        ImGui.SameLine();
        ImGui.BeginGroup();

        ImGui.TextUnformatted($"Quest: {quest.Name}");

        var details = new List<string>();
        if (quest.Level > 0)
        {
            var job = JobCategoryName(quest.JobCategoryId);
            details.Add(job.Length > 0 && job != "All Classes" ? $"Lv. {quest.Level} {job}" : $"Lv. {quest.Level}");
        }
        var expansion = GarlandTools.ExpansionName(quest.Patch);
        if (expansion.Length > 0)
            details.Add(expansion);
        if (quest.Location.Length > 0)
            details.Add(quest.Location);
        if (details.Count > 0)
            ImGui.TextColored(DetailColour, string.Join(" • ", details));

        if (quest.RequiredItems.Count > 0)
        {
            ImGui.TextColored(DetailColour, "Requires:");
            foreach (var required in quest.RequiredItems)
            {
                ImGui.SameLine();
                DrawItemChip(required, scale);
            }
        }

        if (quest.PreviousQuests.Count > 0)
        {
            ImGui.PushTextWrapPos(0);
            ImGui.TextColored(DetailColour, $"After: {string.Join(", ", quest.PreviousQuests)}");
            ImGui.PopTextWrapPos();
        }

        ImGui.EndGroup();
    }

    /// <summary>Duty category icon, then duty name, type and level range.</summary>
    private static void DrawDuty(GarlandDuty duty, float scale)
    {
        ImGui.Spacing();
        DrawIcon(duty.Icon, SourceIconSize, scale);
        ImGui.SameLine();
        ImGui.BeginGroup();

        ImGui.TextUnformatted($"Duty: {duty.Name}");
        var details = new List<string>();
        if (duty.Category.Length > 0)
            details.Add(duty.Category);
        if (duty.MinLevel > 0)
            details.Add(duty.MaxLevel > duty.MinLevel ? $"Lv. {duty.MinLevel}-{duty.MaxLevel}" : $"Lv. {duty.MinLevel}");
        if (details.Count > 0)
            ImGui.TextColored(DetailColour, string.Join(" • ", details));

        ImGui.EndGroup();
    }

    /// <summary>"Exchange: Shop name" followed by the items it costs.</summary>
    private void DrawShop(GarlandShop shop, float scale)
    {
        ImGui.Spacing();
        ImGui.TextUnformatted(shop.Name.Length > 0 ? $"Exchange: {shop.Name}" : "Exchange");
        ImGui.TextColored(DetailColour, "Costs:");
        foreach (var cost in shop.Cost)
        {
            ImGui.SameLine();
            DrawItemChip(cost, scale);
        }
    }

    /// <summary>One summary line for crafting, gil vendors, monster drops, gathering etc.</summary>
    private static void DrawOtherSources(GarlandItemSources sources)
    {
        var parts = new List<string>();
        foreach (var (jobId, level) in sources.Crafts)
            parts.Add($"Crafted ({JobAbbreviation(jobId)} Lv. {level})");
        if (sources.GilVendorCount > 0)
            parts.Add(Plural(sources.GilVendorCount, "gil vendor"));
        if (sources.MonsterDropCount > 0)
            parts.Add($"Dropped by {Plural(sources.MonsterDropCount, "monster")}");
        if (sources.GatheringNodeCount > 0)
            parts.Add($"Gathered ({Plural(sources.GatheringNodeCount, "node")})");
        if (sources.VentureCount > 0)
            parts.Add("Retainer venture");
        if (sources.TreasureCount > 0)
            parts.Add($"Found in {Plural(sources.TreasureCount, "coffer/container", "coffers/containers")}");
        if (sources.DesynthCount > 0)
            parts.Add($"Desynthesis ({Plural(sources.DesynthCount, "item")})");
        if (parts.Count == 0)
            return;

        ImGui.Spacing();
        ImGui.PushTextWrapPos(0);
        ImGui.TextUnformatted(string.Join(" • ", parts));
        ImGui.PopTextWrapPos();
    }

    /// <summary>
    /// Small item icon + "Name xN". Right-click gives an item menu with "Where Do I Get That?" (like the game's
    /// item right-click menu); left-click is a shortcut for it.
    /// </summary>
    private void DrawItemChip(GarlandItemAmount entry, float scale)
    {
        if (!Plugin.DataManager.GetExcelSheet<Item>().TryGetRow(entry.ItemId, out var item))
        {
            ImGui.TextUnformatted($"Item #{entry.ItemId}");
            return;
        }

        var name = item.Name.ExtractText();
        ImGui.PushID(chipCounter++);

        ImGui.BeginGroup();
        DrawIcon(item.Icon, SmallIconSize, scale);
        ImGui.SameLine(0, 4 * scale);
        ImGui.TextUnformatted(entry.Amount > 1 ? $"{name} x{entry.Amount}" : name);
        ImGui.EndGroup();

        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            ImGui.SetTooltip($"{name}\nClick or right-click: Where Do I Get That?");
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
            FollowItem(entry.ItemId);

        if (ImGui.BeginPopupContextItem("##itemMenu"))
        {
            ImGui.TextDisabled(name);
            ImGui.Separator();
            if (ImGui.MenuItem("Where Do I Get That?"))
                FollowItem(entry.ItemId);
            if (ImGui.MenuItem("Copy Item Name"))
                ImGui.SetClipboardText(name);
            if (ImGui.MenuItem("Open on Garland Tools"))
                Util.OpenLink($"https://www.garlandtools.org/db/#item/{entry.ItemId}");
            ImGui.EndPopup();
        }

        ImGui.PopID();
    }

    /// <summary>Switch the window to another item, remembering the current one for the Back button.</summary>
    private void FollowItem(uint newItemId)
    {
        if (newItemId == itemId)
            return;
        history.Push((itemId, isHq));
        itemId = newItemId;
        isHq = false;
    }

    private static void DrawIcon(uint iconId, float size, float scale)
    {
        if (iconId == 0)
        {
            ImGui.Dummy(new Vector2(size, size) * scale);
            return;
        }
        var icon = Plugin.TextureProvider.GetFromGameIcon(new GameIconLookup(iconId)).GetWrapOrEmpty();
        ImGui.Image(icon.Handle, new Vector2(size, size) * scale);
    }

    /// <summary>The journal icon for a quest genre (main scenario, job quest, side quest...).</summary>
    private static uint QuestGenreIcon(uint genreId) =>
        Plugin.DataManager.GetExcelSheet<JournalGenre>().TryGetRow(genreId, out var genre) && genre.Icon > 0
            ? (uint)genre.Icon
            : 0;

    /// <summary>Garland quest requirements use ClassJobCategory rows ("ALC", "Disciple of War", "All Classes"...).</summary>
    private static string JobCategoryName(uint categoryId) =>
        categoryId != 0 && Plugin.DataManager.GetExcelSheet<ClassJobCategory>().TryGetRow(categoryId, out var category)
            ? category.Name.ExtractText()
            : "";

    /// <summary>Garland recipes use ClassJob rows (8 = CRP ... 15 = CUL).</summary>
    private static string JobAbbreviation(uint jobId) =>
        Plugin.DataManager.GetExcelSheet<ClassJob>().TryGetRow(jobId, out var job)
            ? job.Abbreviation.ExtractText()
            : $"Job {jobId}";

    private static string Plural(int count, string singular, string? plural = null) =>
        $"{count} {(count == 1 ? singular : plural ?? singular + "s")}";
}
