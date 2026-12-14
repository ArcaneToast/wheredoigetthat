using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RarityUI;

/// <summary>A quest that rewards the item, with the extra details from its own Garland Tools quest page.</summary>
public sealed record GarlandQuest(
    uint Id,
    string Name,
    uint GenreId,                               // JournalGenre row: its Icon is the quest's journal icon
    string Location,
    double Patch,                               // 0 if unknown
    int Level,                                  // class/job level needed, 0 if unknown
    uint JobCategoryId,                         // ClassJobCategory row (e.g. "ALC", "All Classes"), 0 if unknown
    IReadOnlyList<GarlandItemAmount> RequiredItems,   // items handed in / used during the quest
    IReadOnlyList<string> PreviousQuests);      // quests that must be done first

/// <summary>A duty (dungeon, trial, raid...) the item drops in.</summary>
public sealed record GarlandDuty(uint Id, string Name, string Category, uint Icon, int MinLevel, int MaxLevel);

/// <summary>A shop that trades the item for other items (tomestones, seals, tokens...).</summary>
public sealed record GarlandShop(string Name, IReadOnlyList<GarlandItemAmount> Cost);

public sealed record GarlandItemAmount(uint ItemId, int Amount);

/// <summary>Where Garland Tools says an item comes from.</summary>
public sealed record GarlandItemSources(
    double Patch,
    IReadOnlyList<GarlandQuest> Quests,
    IReadOnlyList<GarlandDuty> Duties,
    IReadOnlyList<GarlandShop> Shops,
    IReadOnlyList<(uint JobId, int Level)> Crafts,  // JobId is a ClassJob row (8 = CRP ... 15 = CUL)
    int GilVendorCount,
    int MonsterDropCount,
    int GatheringNodeCount,
    int VentureCount,
    int TreasureCount,         // coffers / containers that contain the item
    int DesynthCount)          // items that desynthesise into it
{
    public bool IsEmpty => Quests.Count == 0 && Duties.Count == 0 && Shops.Count == 0 && Crafts.Count == 0
                           && GilVendorCount == 0 && MonsterDropCount == 0 && GatheringNodeCount == 0
                           && VentureCount == 0 && TreasureCount == 0 && DesynthCount == 0;
}

public enum GarlandStatus { Loading, Loaded, NotFound, Failed }

/// <summary>Result of a lookup: Sources is set once Status is Loaded.</summary>
public sealed record GarlandResult(GarlandStatus Status, GarlandItemSources? Sources = null, string? Error = null);

/// <summary>
/// Fetches item sources from the Garland Tools database (https://www.garlandtools.org) in the background.
/// Results are cached per item for the session, so each item is only downloaded once.
/// Get() never blocks: it returns Loading until the download finishes, so it's safe to call from Draw().
/// </summary>
public sealed class GarlandTools : IDisposable
{
    private const string ItemUrl = "https://www.garlandtools.org/db/doc/item/en/3/{0}.json";
    private const string QuestUrl = "https://www.garlandtools.org/db/doc/quest/en/2/{0}.json";
    private const int MaxQuestsToLoad = 5; // a few items are rewards from dozens of quests; only detail the first few

    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly CancellationTokenSource cancel = new();
    private readonly Dictionary<uint, GarlandResult> cache = new();
    private readonly object cacheLock = new();

    public GarlandTools()
    {
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WhereDoIGetThat-DalamudPlugin");
    }

    /// <summary>Cached result for this item, starting a download the first time it's asked for.</summary>
    public GarlandResult Get(uint itemId)
    {
        lock (cacheLock)
        {
            if (cache.TryGetValue(itemId, out var result))
                return result;
            result = new GarlandResult(GarlandStatus.Loading);
            cache[itemId] = result;
        }

        Task.Run(() => LoadAsync(itemId));
        return new GarlandResult(GarlandStatus.Loading);
    }

    /// <summary>Forget a cached result (e.g. after a failure) so the next Get() downloads it again.</summary>
    public void Retry(uint itemId)
    {
        lock (cacheLock)
            cache.Remove(itemId);
    }

    private async Task LoadAsync(uint itemId)
    {
        GarlandResult result;
        try
        {
            using var doc = await GetJsonAsync(string.Format(ItemUrl, itemId));
            result = doc == null
                         ? new GarlandResult(GarlandStatus.NotFound)
                         : new GarlandResult(GarlandStatus.Loaded, await ParseItemAsync(doc.RootElement));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return; // plugin unloading
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, $"Garland Tools lookup failed for item {itemId}");
            result = new GarlandResult(GarlandStatus.Failed, Error: e.Message);
        }

        lock (cacheLock)
            cache[itemId] = result;
    }

    /// <summary>Download and parse a JSON document; null on 404.</summary>
    private async Task<JsonDocument?> GetJsonAsync(string url)
    {
        using var response = await http.GetAsync(url, cancel.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancel.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancel.Token);
    }

    private async Task<GarlandItemSources> ParseItemAsync(JsonElement root)
    {
        var item = root.GetProperty("item");
        var partials = ReadPartials(root);

        // ---- Duties: "instances" lists instance ids (sometimes repeated), details are in the partials
        var duties = new List<GarlandDuty>();
        foreach (var id in ReadIds(item, "instances").Distinct())
        {
            if (!partials.TryGetValue(("instance", id), out var p))
                continue;
            duties.Add(new GarlandDuty(id, Str(p, "n"), Str(p, "t"), UInt(p, "c"), Int(p, "min_lvl"), Int(p, "max_lvl")));
        }

        // ---- Exchange shops: what you hand over to get this item
        var shops = new List<GarlandShop>();
        if (item.TryGetProperty("tradeShops", out var tradeShops) && tradeShops.ValueKind == JsonValueKind.Array)
        {
            foreach (var shop in tradeShops.EnumerateArray())
            {
                if (!shop.TryGetProperty("listings", out var listings) || listings.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var listing in listings.EnumerateArray())
                {
                    // Only listings that actually give this item (a shop entry can be for a bundle containing it)
                    var cost = ReadItemAmounts(listing, "currency", "id", "amount");
                    if (cost.Count > 0)
                        shops.Add(new GarlandShop(Str(shop, "shop"), cost));
                }
            }
        }

        // ---- Crafting recipes
        var crafts = new List<(uint, int)>();
        if (item.TryGetProperty("craft", out var craft) && craft.ValueKind == JsonValueKind.Array)
            foreach (var recipe in craft.EnumerateArray())
                crafts.Add((UInt(recipe, "job"), Int(recipe, "lvl")));

        // ---- Quests: fetch each quest's own page for level, required items and prerequisite quests
        var questIds = ReadIds(item, "quests").Distinct().ToList();
        var questTasks = questIds.Take(MaxQuestsToLoad).Select(LoadQuestAsync);
        var quests = (await Task.WhenAll(questTasks)).Where(q => q != null).Select(q => q!).ToList();
        // Any quests past the limit still get listed by name from the partials
        foreach (var id in questIds.Skip(MaxQuestsToLoad))
        {
            if (partials.TryGetValue(("quest", id), out var p))
                quests.Add(new GarlandQuest(id, Str(p, "n"), UInt(p, "g"), Str(p, "l"), 0, 0, 0, [], []));
        }

        return new GarlandItemSources(
            Patch: Double(item, "patch"),
            Quests: quests,
            Duties: duties,
            Shops: shops,
            Crafts: crafts,
            GilVendorCount: Count(item, "vendors"),
            MonsterDropCount: Count(item, "drops"),
            GatheringNodeCount: Count(item, "nodes") + Count(item, "fishingSpots"),
            VentureCount: Count(item, "ventures"),
            TreasureCount: Count(item, "treasure"),
            DesynthCount: Count(item, "desynthedFrom"));
    }

    private async Task<GarlandQuest?> LoadQuestAsync(uint questId)
    {
        try
        {
            using var doc = await GetJsonAsync(string.Format(QuestUrl, questId));
            if (doc == null)
                return null;

            var root = doc.RootElement;
            var quest = root.GetProperty("quest");
            var partials = ReadPartials(root);

            int level = 0;
            uint jobCategory = 0;
            var previous = new List<string>();
            if (quest.TryGetProperty("reqs", out var reqs) && reqs.ValueKind == JsonValueKind.Object)
            {
                if (reqs.TryGetProperty("jobs", out var jobs) && jobs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var job in jobs.EnumerateArray())
                    {
                        level = Int(job, "lvl");
                        jobCategory = UInt(job, "id");
                        break; // first entry is the one shown in-game
                    }
                }

                foreach (var id in ReadIds(reqs, "quests"))
                    previous.Add(partials.TryGetValue(("quest", id), out var p) ? Str(p, "n") : $"Quest #{id}");
            }

            var required = ReadIds(quest, "usedItems").Distinct().Select(id => new GarlandItemAmount(id, 1)).ToList();

            return new GarlandQuest(questId, Str(quest, "name"), UInt(quest, "genre"), Str(quest, "location"),
                                    Double(quest, "patch"), level, jobCategory, required, previous);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Plugin.Log.Warning(e, $"Garland Tools lookup failed for quest {questId}");
            return null;
        }
    }

    // ---------------------------------------------------------------- JSON helpers
    // Garland Tools mixes numbers and numeric strings for ids, so every reader accepts both.

    /// <summary>"partials" holds short summaries of everything the page links to, keyed by (type, id).</summary>
    private static Dictionary<(string, uint), JsonElement> ReadPartials(JsonElement root)
    {
        var result = new Dictionary<(string, uint), JsonElement>();
        if (!root.TryGetProperty("partials", out var partials) || partials.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var p in partials.EnumerateArray())
        {
            if (p.TryGetProperty("obj", out var obj) && AsUInt(p.TryGetProperty("id", out var id) ? id : default) is { } idValue)
                result[(Str(p, "type"), idValue)] = obj.Clone();
        }
        return result;
    }

    private static List<uint> ReadIds(JsonElement obj, string name)
    {
        var result = new List<uint>();
        if (obj.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var e in array.EnumerateArray())
                if (AsUInt(e) is { } id)
                    result.Add(id);
        return result;
    }

    private static List<GarlandItemAmount> ReadItemAmounts(JsonElement obj, string name, string idKey, string amountKey)
    {
        var result = new List<GarlandItemAmount>();
        if (obj.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var e in array.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object && UInt(e, idKey) is var id and > 0)
                    result.Add(new GarlandItemAmount(id, Math.Max(1, Int(e, amountKey))));
        return result;
    }

    private static int Count(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? array.GetArrayLength() : 0;

    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static uint UInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) ? AsUInt(v) ?? 0 : 0;

    private static int Int(JsonElement obj, string name) => (int)UInt(obj, name);

    private static double Double(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v))
            return 0;
        if (v.ValueKind == JsonValueKind.Number)
            return v.GetDouble();
        return v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                                                                      System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
    }

    private static uint? AsUInt(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetUInt32(out var n) => n,
        JsonValueKind.String when uint.TryParse(v.GetString(), out var n) => n,
        _ => null,
    };

    /// <summary>Expansion name for a Garland patch number (2.x = A Realm Reborn, 3.x = Heavensward...).</summary>
    public static string ExpansionName(double patch) => (int)Math.Floor(patch) switch
    {
        <= 0 => "",
        1 or 2 => "A Realm Reborn",
        3 => "Heavensward",
        4 => "Stormblood",
        5 => "Shadowbringers",
        6 => "Endwalker",
        7 => "Dawntrail",
        var major => $"Patch {major}.x",
    };

    public void Dispose()
    {
        cancel.Cancel();
        http.Dispose();
        cancel.Dispose();
    }
}
