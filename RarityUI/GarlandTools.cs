// =====================================================================================================
// GarlandTools.cs
//
// Looks up "where does this item come from?" on Garland Tools (https://www.garlandtools.org), a community
// FFXIV database, for the Source section of the "Where Do I Get That?" window (Windows/MainWindow.cs).
//
// How it fits together:
//   1. MainWindow calls GarlandTools.Get(itemId) every frame while it's drawing.
//   2. The first call for an item starts a background download and returns "Loading" straight away,
//      so the game never freezes waiting for the internet.
//   3. The download fetches the item's page as JSON, picks out the parts we care about (quests, duties,
//      exchange shops, crafting...) and turns them into the small C# records defined just below.
//   4. For quests, it also fetches each quest's own page, because the item page only has the quest name;
//      the quest page has its level, the items it needs, and which quests come before it.
//   5. The finished result goes into a cache, and the next Get() call returns it as "Loaded".
//
// The two Garland Tools URLs used (the "en" is the language, the number is the data format version):
//   item:  https://www.garlandtools.org/db/doc/item/en/3/<itemId>.json
//   quest: https://www.garlandtools.org/db/doc/quest/en/2/<questId>.json
// Open one in a browser to see exactly what the JSON looks like while reading this file.
// =====================================================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RarityUI;

// -----------------------------------------------------------------------------------------------------
// Data records
// These are the plain "results" that MainWindow draws. A record is a small class whose values are set
// once when it's created and never change, which makes it safe to hand from the download thread to the
// drawing thread.
// -----------------------------------------------------------------------------------------------------

/// <summary>A quest that rewards the item, with the extra details from its own Garland Tools quest page.</summary>
public sealed record GarlandQuest(
    string Name,
    // Garland's "genre" number. It's a row of the game's JournalGenre sheet, whose Icon is the little
    // journal icon (main scenario, job quest, side quest...). MainWindow looks that icon up.
    uint GenreId,                               // JournalGenre row: its Icon is the quest's journal icon
    string Location,                            // zone where the quest starts, e.g. "Ul'dah"
    double Patch,                               // 0 if unknown
    int Level,                                  // class/job level needed, 0 if unknown
    uint JobCategoryId,                         // ClassJobCategory row (e.g. "ALC", "All Classes"), 0 if unknown
    IReadOnlyList<GarlandItemAmount> RequiredItems,   // items handed in / used during the quest
    IReadOnlyList<string> PreviousQuests);      // quests that must be done first

/// <summary>A duty (dungeon, trial, raid...) the item drops in.</summary>
// Icon is a game icon id (the duty category icon), drawn with TextureProvider like any other game icon.
public sealed record GarlandDuty(string Name, string Category, uint Icon, int MinLevel, int MaxLevel);

/// <summary>A shop that trades the item for other items (tomestones, seals, tokens...).</summary>
// One GarlandShop per shop listing, so a shop that sells the item two different ways appears twice.
public sealed record GarlandShop(string Name, IReadOnlyList<GarlandItemAmount> Cost);

// "N of item X": used for a shop's cost and a quest's required items. MainWindow turns these into the
// clickable item chips.
public sealed record GarlandItemAmount(uint ItemId, int Amount);

/// <summary>Where Garland Tools says an item comes from.</summary>
// The lists are shown in full. The Count values are only shown as numbers on the "other sources" line
// (e.g. "Dropped by 3 monsters"), so we don't bother reading their details.
public sealed record GarlandItemSources(
    double Patch,                              // patch the item was added in, e.g. 4.0 (0 if unknown)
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
    // True when Garland knows of no source at all, so MainWindow can say "No known source".
    public bool IsEmpty => Quests.Count == 0 && Duties.Count == 0 && Shops.Count == 0 && Crafts.Count == 0
                           && GilVendorCount == 0 && MonsterDropCount == 0 && GatheringNodeCount == 0
                           && VentureCount == 0 && TreasureCount == 0 && DesynthCount == 0;
}

// Where a lookup is up to:
//   Loading  = download still running (or about to start)
//   Loaded   = finished, Sources is filled in
//   NotFound = Garland Tools has no page for this item (HTTP 404)
//   Failed   = network error, timeout, or unexpected JSON; Error says why and MainWindow offers Retry
public enum GarlandStatus { Loading, Loaded, NotFound, Failed }

/// <summary>Result of a lookup: Sources is set once Status is Loaded.</summary>
public sealed record GarlandResult(GarlandStatus Status, GarlandItemSources? Sources = null, string? Error = null);

// -----------------------------------------------------------------------------------------------------
// The downloader
// -----------------------------------------------------------------------------------------------------

/// <summary>
/// Fetches item sources from the Garland Tools database (https://www.garlandtools.org) in the background.
/// Results are cached per item for the session, so each item is only downloaded once.
/// Get() never blocks: it returns Loading until the download finishes, so it's safe to call from Draw().
/// </summary>
public sealed class GarlandTools : IDisposable
{
    // {0} is replaced with the item / quest id by string.Format.
    private const string ItemUrl = "https://www.garlandtools.org/db/doc/item/en/3/{0}.json";
    private const string QuestUrl = "https://www.garlandtools.org/db/doc/quest/en/2/{0}.json";
    private const int MaxQuestsToLoad = 5; // a few items are rewards from dozens of quests; only detail the first few

    // One HttpClient for the whole plugin (creating one per request wastes connections).
    // If Garland Tools doesn't answer within 15 seconds, the lookup fails and the window shows Retry.
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };

    // Cancelled in Dispose() so any downloads still running stop when the plugin unloads.
    private readonly CancellationTokenSource cancel = new();

    // item id -> latest result. Read by the drawing thread and written by download threads,
    // so every access goes through lock (cacheLock) to stop the two from clashing.
    private readonly Dictionary<uint, GarlandResult> cache = new();
    private readonly object cacheLock = new();

    public GarlandTools()
    {
        // Identify the plugin to Garland Tools' server. It's polite, and some servers reject requests without one.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("WhereDoIGetThat-DalamudPlugin");
    }

    /// <summary>Cached result for this item, starting a download the first time it's asked for.</summary>
    public GarlandResult Get(uint itemId)
    {
        lock (cacheLock)
        {
            // Already loading, loaded or failed: just hand back what we have.
            if (cache.TryGetValue(itemId, out var result))
                return result;

            // First time we've seen this item: mark it as Loading straight away, so the next frame's
            // Get() call (a few milliseconds later) doesn't start a second download.
            result = new GarlandResult(GarlandStatus.Loading);
            cache[itemId] = result;
        }

        // Start the download on a background thread and return immediately, without waiting for it.
        Task.Run(() => LoadAsync(itemId));
        return new GarlandResult(GarlandStatus.Loading);
    }

    /// <summary>Forget a cached result (e.g. after a failure) so the next Get() downloads it again.</summary>
    public void Retry(uint itemId)
    {
        lock (cacheLock)
            cache.Remove(itemId);
    }

    // Runs on a background thread: download the item page, turn it into a GarlandResult, store it in the cache.
    private async Task LoadAsync(uint itemId)
    {
        GarlandResult result;
        try
        {
            // "using" frees the JSON document's memory when we're done with it.
            using var doc = await GetJsonAsync(string.Format(ItemUrl, itemId));
            // null = 404 = Garland has no page for this item. Otherwise read the sources out of it.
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
            // Anything else (no internet, timeout, server error, JSON not shaped as expected):
            // log it to /xllog and let the window show the error with a Retry button.
            Plugin.Log.Warning(e, $"Garland Tools lookup failed for item {itemId}");
            result = new GarlandResult(GarlandStatus.Failed, Error: e.Message);
        }

        // Replace the "Loading" entry with the finished result; the window picks it up on its next frame.
        lock (cacheLock)
            cache[itemId] = result;
    }

    /// <summary>Download and parse a JSON document; null on 404.</summary>
    private async Task<JsonDocument?> GetJsonAsync(string url)
    {
        using var response = await http.GetAsync(url, cancel.Token);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return null;
        // Any other error code (500, 503...) throws here, which LoadAsync reports as Failed.
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancel.Token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancel.Token);
    }

    // Turns an item page into a GarlandItemSources. The page looks like (trimmed):
    //   {
    //     "item": {
    //       "name": "Doman Iron Alembic", "patch": 4.0,
    //       "quests": [67974],                       <- quests that reward it
    //       "instances": [4, 2, 3],                  <- duties it drops in
    //       "tradeShops": [ { "shop": "...", "listings": [ { "currency": [ {"id": "28", "amount": 375} ] } ] } ],
    //       "craft": [ { "job": 14, "lvl": 65, ... } ],
    //       "vendors": [...], "drops": [...], "nodes": [...], ...
    //     },
    //     "partials": [ { "type": "instance", "id": "4", "obj": { "n": "Sastasha", ... } }, ... ]
    //   }
    // "item" mostly holds bare ids; the names and details for those ids are in "partials".
    private async Task<GarlandItemSources> ParseItemAsync(JsonElement root)
    {
        var item = root.GetProperty("item");
        var partials = ReadPartials(root);

        // ---- Duties: "instances" lists instance ids (sometimes repeated), details are in the partials
        // An instance partial's obj uses short keys: n = name, t = type ("Dungeons"), c = icon,
        // min_lvl / max_lvl = level range.
        var duties = new List<GarlandDuty>();
        foreach (var id in ReadIds(item, "instances").Distinct())
        {
            if (!partials.TryGetValue(("instance", id), out var p))
                continue; // no details for this duty, so skip it rather than show a bare number
            duties.Add(new GarlandDuty(Str(p, "n"), Str(p, "t"), UInt(p, "c"), Int(p, "min_lvl"), Int(p, "max_lvl")));
        }

        // ---- Exchange shops: what you hand over to get this item
        // Each shop has one or more "listings"; each listing's "currency" is what it costs
        // (tomestones, seals, other items...). Gil shops are under "vendors" instead, counted further down.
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
                    var cost = ReadCurrency(listing);
                    if (cost.Count > 0)
                        shops.Add(new GarlandShop(Str(shop, "shop"), cost));
                }
            }
        }

        // ---- Crafting recipes
        // We only keep which crafter makes it and at what level; the window shows e.g. "Crafted (ALC Lv. 65)".
        var crafts = new List<(uint, int)>();
        if (item.TryGetProperty("craft", out var craft) && craft.ValueKind == JsonValueKind.Array)
            foreach (var recipe in craft.EnumerateArray())
                crafts.Add((UInt(recipe, "job"), Int(recipe, "lvl")));

        // ---- Quests: fetch each quest's own page for level, required items and prerequisite quests
        // The first few quest pages are downloaded at the same time (Task.WhenAll waits for all of them).
        // A quest page that fails to load comes back as null and is left out.
        var questIds = ReadIds(item, "quests").Distinct().ToList();
        var questTasks = questIds.Take(MaxQuestsToLoad).Select(LoadQuestAsync);
        var quests = (await Task.WhenAll(questTasks)).Where(q => q != null).Select(q => q!).ToList();
        // Any quests past the limit still get listed by name from the partials
        // (quest partial keys: n = name, g = genre, l = location; no level or required items).
        foreach (var id in questIds.Skip(MaxQuestsToLoad))
        {
            if (partials.TryGetValue(("quest", id), out var p))
                quests.Add(new GarlandQuest(Str(p, "n"), UInt(p, "g"), Str(p, "l"), 0, 0, 0, [], []));
        }

        // ---- Everything else is just counted (see GarlandItemSources)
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

    // Downloads one quest page and turns it into a GarlandQuest. The page looks like (trimmed):
    //   {
    //     "quest": {
    //       "name": "Do Goldsmiths Dream of Gilded Sheep", "location": "Ul'dah", "patch": 4.0, "genre": 171,
    //       "usedItems": [17927, 17928],                       <- items needed during the quest
    //       "reqs": {
    //         "jobs": [ { "lvl": 65, "id": 15 } ],             <- level 65, ClassJobCategory 15 (ALC)
    //         "quests": [67973]                                <- must finish this quest first
    //       }
    //     },
    //     "partials": [ { "type": "quest", "id": "67973", "obj": { "n": "The Forbidden Blade", ... } }, ... ]
    //   }
    // Returns null if the page is missing or can't be read, so one bad quest doesn't spoil the whole item.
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

            // Requirements: level / class, and earlier quests. Either may be missing.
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

                // Earlier quests are listed by id; their names come from the partials.
                foreach (var id in ReadIds(reqs, "quests"))
                    previous.Add(partials.TryGetValue(("quest", id), out var p) ? Str(p, "n") : $"Quest #{id}");
            }

            // Garland doesn't say how many of each item the quest needs, so the amount is always 1.
            var required = ReadIds(quest, "usedItems").Distinct().Select(id => new GarlandItemAmount(id, 1)).ToList();

            return new GarlandQuest(Str(quest, "name"), UInt(quest, "genre"), Str(quest, "location"),
                                    Double(quest, "patch"), level, jobCategory, required, previous);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Plugin unloading: pass the cancellation up so LoadAsync stops quietly.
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
    // They also never throw on a missing key: they return 0 / "" / an empty list instead, because
    // Garland leaves out any field an item doesn't have.

    /// <summary>"partials" holds short summaries of everything the page links to, keyed by (type, id).</summary>
    // e.g. result[("quest", 67973)] = { "i": 67973, "n": "The Forbidden Blade", "g": 171, "l": "Ul'dah", ... }
    private static Dictionary<(string, uint), JsonElement> ReadPartials(JsonElement root)
    {
        var result = new Dictionary<(string, uint), JsonElement>();
        if (!root.TryGetProperty("partials", out var partials) || partials.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var p in partials.EnumerateArray())
        {
            // Clone() copies the element so it stays usable after the JsonDocument is disposed.
            if (p.TryGetProperty("obj", out var obj) && AsUInt(p.TryGetProperty("id", out var id) ? id : default) is { } idValue)
                result[(Str(p, "type"), idValue)] = obj.Clone();
        }
        return result;
    }

    // A JSON array of ids, e.g. "quests": [67974] or "instances": ["4", "2"]. Non-numbers are skipped.
    private static List<uint> ReadIds(JsonElement obj, string name)
    {
        var result = new List<uint>();
        if (obj.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var e in array.EnumerateArray())
                if (AsUInt(e) is { } id)
                    result.Add(id);
        return result;
    }

    /// <summary>A shop listing's "currency" array: [{ id, amount }, ...] = the items it costs.</summary>
    // Entries without a usable id are skipped; a missing amount counts as 1.
    private static List<GarlandItemAmount> ReadCurrency(JsonElement listing)
    {
        var result = new List<GarlandItemAmount>();
        if (listing.TryGetProperty("currency", out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var e in array.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object && UInt(e, "id") is var id and > 0)
                    result.Add(new GarlandItemAmount(id, Math.Max(1, Int(e, "amount"))));
        return result;
    }

    // Length of an array field, or 0 if it isn't there.
    private static int Count(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? array.GetArrayLength() : 0;

    // A text field, or "" if it isn't there.
    private static string Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // A whole-number field (written either as 123 or "123"), or 0 if it isn't there.
    private static uint UInt(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) ? AsUInt(v) ?? 0 : 0;

    private static int Int(JsonElement obj, string name) => (int)UInt(obj, name);

    // A decimal field such as "patch": 4.0 (or "4.0"), or 0 if it isn't there.
    // InvariantCulture makes "4.0" parse correctly on PCs whose language uses a comma for decimals.
    private static double Double(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v))
            return 0;
        if (v.ValueKind == JsonValueKind.Number)
            return v.GetDouble();
        return v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float,
                                                                      System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
    }

    // Reads a JSON value as a whole number whether it's 123 or "123". null if it's anything else.
    private static uint? AsUInt(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number when v.TryGetUInt32(out var n) => n,
        JsonValueKind.String when uint.TryParse(v.GetString(), out var n) => n,
        _ => null,
    };

    /// <summary>Expansion name for a Garland patch number (2.x = A Realm Reborn, 3.x = Heavensward...).</summary>
    // 1.x items (from the original release) are counted as A Realm Reborn. Add a line here for each new expansion.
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

    // Called when the plugin unloads (via MainWindow.Dispose): stop downloads and free the HttpClient.
    public void Dispose()
    {
        cancel.Cancel();
        http.Dispose();
        cancel.Dispose();
    }
}
