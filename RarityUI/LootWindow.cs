using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.UI.Nodes;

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
///    contains an icon component (the item thumbnail), the item name, and the roll status.
///  - Renderers are REUSED when the list scrolls, so our nodes belong to a renderer, not to a loot slot,
///    and every update re-colours each renderer for whatever item it is showing right now.
///
/// File order follows the update flow: hooks -> main flow -> finding the icon -> per-row nodes -> debug -> cleanup.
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

    // Where we assume the icon is (row coordinates) if no icon component is found in the row.
    // Tune with "/wdigt dumploot" if needed.
    private static readonly Vector4 FallbackIconRect = new(12, 8, 40, 40); // x, y, width, height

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
    private readonly Dictionary<nint, IconBrackets> rows = new();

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

        // PostRequestedUpdate: the game has filled in new loot data (window opened, new coffer, roll results).
        // PostUpdate: runs every frame while open; catches scrolling, where renderers swap which item they show.
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, LootAddonName, OnPostUpdate);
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
        if (!config.ShowLootWindowRarity || config.LootIconShape != LootIconShape.Brackets)
        {
            HideAll();
            return;
        }

        var list = GetItemList(addon);
        if (list == null)
            return;

        if (DumpNextUpdate)
        {
            DumpNextUpdate = false;
            DumpRows(addon, list);
        }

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

            var icon = FindIconRect(renderer);
            row.Update(icon.X, icon.Y, icon.Z, icon.W, info.RarityColour);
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

    private IconBrackets GetOrCreateRow(AtkComponentListItemRenderer* renderer)
    {
        if (!rows.TryGetValue((nint)renderer, out var row))
        {
            row = new IconBrackets(renderer->OwnerNode);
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
    /// The item thumbnail's rectangle (x, y, width, height) in the row's own coordinates:
    /// the first visible icon component in the row, or FallbackIconRect if there isn't one.
    /// </summary>
    private static Vector4 FindIconRect(AtkComponentListItemRenderer* renderer)
    {
        var icon = FindIconNode(renderer);
        if (icon == null)
            return FallbackIconRect;

        // The icon may sit inside a container, so add up positions until we reach the row's root.
        var root = renderer->UldManager.RootNode;
        float x = 0, y = 0;
        for (var n = icon; n != null && n != root; n = n->ParentNode)
        {
            x += n->X;
            y += n->Y;
        }
        return new Vector4(x, y, icon->Width * icon->ScaleX, icon->Height * icon->ScaleY);
    }

    private static AtkResNode* FindIconNode(AtkComponentListItemRenderer* renderer)
    {
        var manager = &renderer->UldManager;
        for (var i = 0; i < manager->NodeListCount; i++)
        {
            var n = manager->NodeList[i];
            if (n == null || (ushort)n->Type < 1000 || !n->NodeFlags.HasFlag(NodeFlags.Visible))
                continue; // component nodes have type ids >= 1000

            var component = ((AtkComponentNode*)n)->Component;
            if (component != null && component->GetComponentType() == ComponentType.Icon)
                return n;
        }
        return null;
    }

    // ---------------------------------------------------------------- per-row nodes

    /// <summary>
    /// Thin [ ] brackets around one row's icon: a vertical line with short caps top and bottom on each side.
    /// Attached as the row's last children so they draw on top of the icon and row background.
    /// </summary>
    private sealed class IconBrackets : IDisposable
    {
        private const float Thickness = 2;  // line width of the brackets
        private const float CapLength = 6;  // length of the short horizontal ends
        private const float Padding = 1;    // gap between the icon's edge and the bracket

        private readonly List<ColorImageNode> parts = new(); // [left, leftTop, leftBottom, right, rightTop, rightBottom]

        public IconBrackets(AtkComponentNode* rowNode)
        {
            for (var i = 0; i < 6; i++)
            {
                var part = new ColorImageNode { IsVisible = false };
                part.AttachNode(rowNode, NodePosition.AsLastChild);
                parts.Add(part);
            }
        }

        /// <summary>Wrap the brackets around the icon at (x, y) with the given size, in the rarity colour.</summary>
        public void Update(float x, float y, float width, float height, Vector4 colour)
        {
            var left = x - Padding - Thickness;
            var right = x + width + Padding;           // left edge of the right bracket's vertical line
            var top = y - Padding - Thickness;
            var bottom = y + height + Padding + Thickness;
            var fullHeight = bottom - top;

            Place(parts[0], left, top, Thickness, fullHeight, colour);                                          // left |
            Place(parts[1], left, top, CapLength, Thickness, colour);                                           // left top -
            Place(parts[2], left, bottom - Thickness, CapLength, Thickness, colour);                            // left bottom -
            Place(parts[3], right, top, Thickness, fullHeight, colour);                                         // right |
            Place(parts[4], right + Thickness - CapLength, top, CapLength, Thickness, colour);                  // right top -
            Place(parts[5], right + Thickness - CapLength, bottom - Thickness, CapLength, Thickness, colour);    // right bottom -
        }

        private static void Place(ColorImageNode node, float x, float y, float width, float height, Vector4 colour)
        {
            node.Position = new Vector2(x, y);
            node.Size = new Vector2(width, height);
            node.Color = colour;
            node.IsVisible = true;
        }

        public void Hide()
        {
            foreach (var n in parts) n.IsVisible = false;
        }

        public void Dispose()
        {
            foreach (var n in parts) n.Dispose();
            parts.Clear();
        }
    }

    // ---------------------------------------------------------------- debug

    /// <summary>DEBUG: log the loot data and every node in each visible row to /xllog.</summary>
    private static void DumpRows(AddonNeedGreed* addon, AtkComponentList* list)
    {
        Plugin.Log.Information($"---- {LootAddonName} dump: {addon->NumItems} items ----");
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
                $"icon={(FindIconNode(renderer) != null ? "found" : "FALLBACK")} at {icon}");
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
        Plugin.Log.Information("---- end of dump ----");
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
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostRequestedUpdate, LootAddonName, OnPostUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostUpdate, LootAddonName, OnPostUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, LootAddonName, OnPreFinalize);
        DisposeRows();
    }
}
