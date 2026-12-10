using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RarityUI;

/// <summary>Everything the tooltip needs to know about one item, resolved from the Data/*.json files.</summary>
public sealed record ItemSourceInfo(
    uint ItemId,
    string ItemName,
    string SourceName,
    string RarityName,
    string RarityColour,
    string? Comment);

/// <summary>
/// Loads eorzeadatabase.json, genericsources.json and rarity.json once on startup
/// and answers "what do we know about this item id" lookups.
/// </summary>
public sealed class EdbLookup
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip, // genericsources.json has /* */ comments
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
    };

    // All items, keyed by base item id. Filled once in the constructor, read on every hover.
    private readonly Dictionary<uint, ItemSourceInfo> items = new();

    /// <summary>Reads the three JSON files from dataDirectory and joins them into the items dictionary.</summary>
    public EdbLookup(string dataDirectory)
    {
        var sources = new Dictionary<string, string>();
        foreach (var s in Read<GenericSourcesFile>(dataDirectory, "genericsources.json")?.GenericSources ?? [])
            sources[s.Id] = s.SourceName;

        var rarities = new Dictionary<string, RarityEntry>();
        foreach (var r in Read<RarityFile>(dataDirectory, "rarity.json")?.Rarity ?? [])
            rarities[r.Id] = r;

        foreach (var item in Read<EdbFile>(dataDirectory, "eorzeadatabase.json")?.Items ?? [])
        {
            if (!uint.TryParse(item.ItemId, out var id))
            {
                Plugin.Log.Warning($"eorzeadatabase.json: skipping entry with bad itemId '{item.ItemId}'");
                continue;
            }

            var sourceName = sources.GetValueOrDefault(item.Source ?? "", sources.GetValueOrDefault("-1", "Other"));
            rarities.TryGetValue(item.Rarity ?? "", out var rarity);

            items[id] = new ItemSourceInfo(
                id,
                item.ItemName ?? "",
                sourceName,
                rarity?.RarityName ?? "",
                rarity?.Colour ?? "#FFFFFF",
                item.CustomComment);
        }

        Plugin.Log.Information($"Loaded {items.Count} items from eorzeadatabase.json");
    }

    /// <summary>Look up the item from IGameGui.HoveredItem (handles HQ / collectable offsets).</summary>
    public ItemSourceInfo? Get(ulong hoveredItem)
    {
        /*
         * base items: 1 - 499999
         * HQ items: base + 500000
         * 1000000 - 1999999 collectables / visual variants
         * 2000000+ event items and other special entries
         * % 500000 strips the HQ / collectable offset back to the base id
         */
        if (hoveredItem == 0 || hoveredItem >= 2_000_000)
            return null;

        return items.GetValueOrDefault((uint)(hoveredItem % 500_000));
    }

    /// <summary>Deserialize one JSON file; logs and returns null if it's missing or malformed.</summary>
    private static T? Read<T>(string dir, string file)
    {
        var path = Path.Combine(dir, file);
        try
        {
            if (!File.Exists(path))
            {
                Plugin.Log.Error($"Data file not found: {path}");
                return default;
            }
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Failed to read {path}");
            return default;
        }
    }

    // ---- JSON shapes: these mirror the structure of the Data/*.json files (all values are strings) ----

    private sealed class EdbFile
    {
        [JsonPropertyName("items")] public List<EdbItem>? Items { get; set; }
    }

    private sealed class EdbItem
    {
        [JsonPropertyName("itemId")] public string ItemId { get; set; } = "";
        [JsonPropertyName("itemName")] public string? ItemName { get; set; }
        [JsonPropertyName("rarity")] public string? Rarity { get; set; }
        [JsonPropertyName("source")] public string? Source { get; set; }
        [JsonPropertyName("customComment")] public string? CustomComment { get; set; }
    }

    private sealed class GenericSourcesFile
    {
        [JsonPropertyName("genericSources")] public List<SourceEntry>? GenericSources { get; set; }
    }

    private sealed class SourceEntry
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("sourceName")] public string SourceName { get; set; } = "";
    }

    private sealed class RarityFile
    {
        [JsonPropertyName("rarity")] public List<RarityEntry>? Rarity { get; set; }
    }

    private sealed class RarityEntry
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("rarityName")] public string RarityName { get; set; } = "";
        [JsonPropertyName("colour")] public string Colour { get; set; } = "#FFFFFF";
    }
}
