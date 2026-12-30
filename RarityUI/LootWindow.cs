using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace RarityUI;

/// <summary>
/// Marks every item in the loot window (the "NeedGreed" addon: the list you get when opening a treasure coffer
/// and rolling Need / Greed / Pass) with its rarity, without needing to hover it.
/// Currently one shape (Configuration.LootIconShape): thin [ ] brackets around the item's icon, in the rarity colour,
/// the same style as the bracket frame RarityDecorations draws on the tooltip.
///
/// How the loot window is built:
///  - AddonNeedGreed.Items[i] holds the data for loot slot i (ItemId, +1,000,000 when HQ). NumItems = how many.
///  - Node 6 is a list component. Each visible row is a "list item renderer" (a component of its own) that
///    is a 48x48 slot holding the item picture (image node 13) and its roll status.
///  - Renderers are REUSED when the list scrolls, so our nodes belong to a renderer, not to a loot slot,
///    and every update re-colours each renderer for whatever item it is showing right now.
///
/// File order follows the update flow: hooks -> main flow -> finding the icon -> debug -> cleanup.
///
/// It also plays a sound (Configuration.LootSoundEffect: Data/sound2.ogg or a game sound effect, through LootSound) when a Superb or better
/// item appears in the window.
///
/// Settings: "Show rarity in the loot window" (Configuration.ShowLootWindowRarity), the icon shape
/// (Configuration.LootIconShape), "Play a sound for Superb or better items" (Configuration.PlayLootSound) and
/// the sound to play (Configuration.LootSoundEffect),
/// all checked on every update, so changes apply straight away.
/// </summary>
public sealed unsafe class LootWindow : IDisposable
{
    // The game's internal name for the loot window addon.
    private const string LootAddonName = "NeedGreed";

    // The list component holding the item rows.
    private const uint ItemListNodeId = 6;

    // The item picture inside each row (an image node), found with "/wdigt dumploot".
    private const uint IconImageNodeId = 13;

    // Where the picture is (row coordinates) if node 13 is missing: from the same dump.
    private static readonly Vector4 FallbackIconRect = new(4, 5, 40, 40); // x, y, width, height

    // The [ ] brackets around each icon (drawn by BracketFrame, same style as the tooltip's frame).
    private const float BracketThickness = 2; // line width
    private const float BracketCapLength = 6; // length of the short horizontal ends
    private const float BracketPadding = 1;   // gap between the icon's edge and the bracket

    // The rarity (by name in rarity.json) at or above which a new item plays the sound.
    private const string RareDropMinRarityName = "Superb";

    private readonly Plugin plugin;
    private readonly LootSound sound;

    // Rarity tier id of "Superb" (from rarity.json); items at this tier or higher play the sound. Null = not found.
    private readonly int? rareDropMinTier;

    // Item id last seen in each loot slot, so the sound only plays when a NEW item shows up (not every frame).
    // Kept when the window closes, so reopening the window on the same loot doesn't replay the sound.
    private readonly uint[] lastSlotItemIds = new uint[16];

    // One set of bracket nodes per list item renderer (keyed by the renderer's address).
    private readonly Dictionary<nint, BracketFrame> rows = new();

    private nint attachedAddon; // which NeedGreed addon our nodes live in

    // DEBUG: set by "/wdigt dumploot". The next loot window update writes its row nodes to /xllog, then resets.
    public bool DumpNextUpdate { get; set; }

    public LootWindow(Plugin plugin, LootSound sound)
    {
        this.plugin = plugin;
        this.sound = sound;

        rareDropMinTier = plugin.EdbLookup.GetRarityTier(RareDropMinRarityName);
        if (rareDropMinTier == null)
            Plugin.Log.Warning($"rarity.json has no '{RareDropMinRarityName}' rarity: the loot sound will never play.");

        // PostUpdate runs every frame while the window is open: catches new loot, roll results, and scrolling
        // (where renderers swap which item they show).
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostUpdate, LootAddonName, OnPostUpdate);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, LootAddonName, OnPreFinalize);
    }

    // ---------------------------------------------------------------- lifecycle hooks

    private void OnPostUpdate(AddonEvent type, AddonArgs args)
    {
        try
        {
            UpdateLootWindow((AddonNeedGreed*)args.Addon.Address);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to draw on loot window");
        }
    }

    /// <summary>The loot window is being destroyed (closed, zoning, UI reload): drop our nodes with it.</summary>
    private void OnPreFinalize(AddonEvent type, AddonArgs args) => DisposeRows();

    // ---------------------------------------------------------------- main flow

    private void UpdateLootWindow(AddonNeedGreed* addon)
    {
        if (addon == null)
            return;

        // A new NeedGreed addon (shouldn't normally happen without PreFinalize, but be safe).
        if (attachedAddon != (nint)addon)
        {
            DisposeRows();
            attachedAddon = (nint)addon;
        }

        CheckForRareDrops(addon);

        // ---- CONFIG CHECK: "Show rarity in the loot window" + icon shape (see Configuration.cs)
        var config = plugin.Configuration;
        if (!config.ShowLootWindowRarity || config.LootIconFilter == LootIconFilter.Off
            || config.LootIconShape != LootIconShape.Brackets)
        {
            HideAll();
            return;
        }

        if (DumpNextUpdate)
        {
            DumpNextUpdate = false;
            Dump(addon);
        }

        var list = GetItemList(addon);
        if (list == null)
            return;

        // Renderers we decorate this pass; any others (scrolled away / empty rows) get hidden afterwards.
        var touched = new HashSet<nint>();

        var count = Math.Min(addon->NumItems, addon->Items.Length);
        for (var i = 0; i < count; i++)
        {
            var renderer = list->GetItemRenderer(i);
            if (renderer == null || renderer->OwnerNode == null)
                continue; // not on screen right now

            var row = GetOrCreateRow(renderer);
            touched.Add((nint)renderer);

            // Loot window item ids are +1,000,000 for HQ; EdbLookup.Get strips that (% 500,000).
            var info = plugin.EdbLookup.Get(addon->Items[i].ItemId);
            if (info == null)
            {
                row.Hide(); // not in eorzeadatabase.json
                continue;
            }

            // ---- CONFIG CHECK: "Show brackets on" = Superb or higher only (see Configuration.LootIconFilter)
            if (config.LootIconFilter == LootIconFilter.SuperbOrHigher
                && (rareDropMinTier == null || info.RarityTier < rareDropMinTier))
            {
                row.Hide();
                continue;
            }

            var icon = FindIconRect(renderer);
            // icon = (x, y, width, height); brackets sit just outside it.
            var outset = BracketPadding + BracketThickness;
            row.Update(icon.X - outset, icon.Y - outset, icon.X + icon.Z + outset, icon.Y + icon.W + outset, info.RarityColour);
        }

        foreach (var (address, row) in rows)
        {
            if (!touched.Contains(address))
                row.Hide();
        }
    }

    /// <summary>
    /// Compares each loot slot with what it held last time. If any slot now holds a new item that is Superb or
    /// better, play the sound (once, however many rare items arrived together).
    /// </summary>
    private void CheckForRareDrops(AddonNeedGreed* addon)
    {
        var playSound = false;
        var count = Math.Min(addon->NumItems, addon->Items.Length);

        for (var i = 0; i < lastSlotItemIds.Length; i++)
        {
            var itemId = i < count ? addon->Items[i].ItemId : 0;
            if (itemId == lastSlotItemIds[i])
                continue;

            lastSlotItemIds[i] = itemId;
            if (itemId == 0 || rareDropMinTier == null)
                continue;

            var info = plugin.EdbLookup.Get(itemId);
            if (info != null && info.RarityTier >= rareDropMinTier)
                playSound = true;
        }

        // ---- CONFIG CHECK: loot window feature on + "Play a sound for Superb or better items" + which sound.
        // Checked after the loop so slots are still tracked while it's off (turning it on won't replay old loot).
        var config = plugin.Configuration;
        if (playSound && config.ShowLootWindowRarity && config.PlayLootSound)
            sound.PlayEffect(config.LootSoundEffect);
    }

    private static AtkComponentList* GetItemList(AddonNeedGreed* addon)
    {
        var listNode = (AtkComponentNode*)addon->AtkUnitBase.GetNodeById(ItemListNodeId);
        if (listNode == null || listNode->Component == null)
            return null;
        return (AtkComponentList*)listNode->Component;
    }

    private BracketFrame GetOrCreateRow(AtkComponentListItemRenderer* renderer)
    {
        if (!rows.TryGetValue((nint)renderer, out var row))
        {
            row = new BracketFrame(renderer->OwnerNode, BracketThickness, BracketCapLength);
            rows[(nint)renderer] = row;
        }
        return row;
    }

    private void HideAll()
    {
        foreach (var row in rows.Values)
            row.Hide();
    }

    // ---------------------------------------------------------------- finding the icon

    /// <summary>
    /// The item picture's rectangle (x, y, width, height) in the row's own coordinates, or FallbackIconRect if
    /// the picture node isn't there. Each row is a 48x48 slot; the picture is image node 13, inside a container
    /// (node 10) that sits at -8,-8, so its row position is its own offset plus the container's.
    /// </summary>
    private static Vector4 FindIconRect(AtkComponentListItemRenderer* renderer)
    {
        var icon = renderer->UldManager.SearchNodeById(IconImageNodeId);
        if (icon == null || icon->Type != NodeType.Image)
            return FallbackIconRect;

        // Node 13's position is relative to its container (node 10); add the container's offset to get row
        // coordinates. Only one level: going further up climbs out of the row into the list and the window.
        var container = icon->ParentNode;
        var x = icon->X + (container != null ? container->X : 0);
        var y = icon->Y + (container != null ? container->Y : 0);
        return new Vector4(x, y, icon->Width * icon->ScaleX, icon->Height * icon->ScaleY);
    }

    // ---------------------------------------------------------------- debug

    /// <summary>
    /// DEBUG ("/wdigt dumploot"): dump now if the loot window is open, otherwise on its next update.
    /// Tells the player in chat either way.
    /// </summary>
    public void RequestDump()
    {
        var addon = (AddonNeedGreed*)Plugin.GameGui.GetAddonByName(LootAddonName, 1).Address;
        if (addon != null && addon->AtkUnitBase.IsVisible)
        {
            Dump(addon);
            return;
        }

        DumpNextUpdate = true;
        Plugin.ChatGui.Print("[WDIGT] Open a treasure coffer: the loot window will be written to /xllog.");
    }

    /// <summary>DEBUG: log the loot window's own nodes, then the loot data and every node in each visible row.</summary>
    private static void Dump(AddonNeedGreed* addon)
    {
        var unitBase = &addon->AtkUnitBase;
        Plugin.Log.Information($"---- {LootAddonName} window nodes ({unitBase->UldManager.NodeListCount}) scale={unitBase->Scale} ----");
        for (var i = 0; i < unitBase->UldManager.NodeListCount; i++)
        {
            var n = unitBase->UldManager.NodeList[i];
            if (n != null)
                Plugin.Log.Information($"  id={n->NodeId} type={n->Type} x={n->X} y={n->Y} w={n->Width} h={n->Height}");
        }

        var list = GetItemList(addon);
        if (list == null)
            Plugin.Log.Information($"  node {ItemListNodeId} is not a list component: no rows to dump.");
        else
            DumpRows(addon, list);

        Plugin.Log.Information("---- end of dump ----");
        Plugin.ChatGui.Print("[WDIGT] Loot window written to /xllog.");
    }

    private static void DumpRows(AddonNeedGreed* addon, AtkComponentList* list)
    {
        Plugin.Log.Information($"---- {LootAddonName} rows: {addon->NumItems} items ----");
        var count = Math.Min(addon->NumItems, addon->Items.Length);
        for (var i = 0; i < count; i++)
        {
            var item = addon->Items[i];
            var renderer = list->GetItemRenderer(i);
            if (renderer == null || renderer->OwnerNode == null)
            {
                Plugin.Log.Information($"item {i}: id={item.ItemId} (no renderer, off screen)");
                continue;
            }

            var owner = &renderer->OwnerNode->AtkResNode;
            var icon = FindIconRect(renderer);
            Plugin.Log.Information(
                $"item {i}: id={item.ItemId} row x={owner->X} y={owner->Y} w={owner->Width} h={owner->Height} " +
                $"icon={(renderer->UldManager.SearchNodeById(IconImageNodeId) != null ? "found" : "FALLBACK")} at {icon}");
            for (var j = 0; j < renderer->UldManager.NodeListCount; j++)
            {
                var n = renderer->UldManager.NodeList[j];
                if (n == null)
                    continue;
                var parentId = n->ParentNode == null ? 0 : n->ParentNode->NodeId;
                var visible = n->NodeFlags.HasFlag(NodeFlags.Visible) ? "" : " [hidden]";
                var text = n->Type == NodeType.Text
                               ? $" text=\"{((AtkTextNode*)n)->NodeText.ToString().Replace("\n", "\\n")}\""
                               : "";
                Plugin.Log.Information(
                    $"    id={n->NodeId} type={n->Type} parent={parentId} x={n->X} y={n->Y} w={n->Width} h={n->Height}{visible}{text}");
            }
        }
    }

    // ---------------------------------------------------------------- cleanup

    private void DisposeRows()
    {
        foreach (var row in rows.Values)
            row.Dispose();
        rows.Clear();
        attachedAddon = 0;
    }

    /// <summary>On plugin unload (run on the framework thread): remove our nodes from the loot window.</summary>
    public void Dispose()
    {
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostUpdate, LootAddonName, OnPostUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, LootAddonName, OnPreFinalize);
        DisposeRows();
    }
}
