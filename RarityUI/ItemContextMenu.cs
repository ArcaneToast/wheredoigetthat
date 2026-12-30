using System;
using System.Collections.Generic;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using RarityUI.Windows;

namespace RarityUI;

/// <summary>
/// Adds a "Where Do I Get That?" entry (with a purple boxed W) to item right-click menus.
/// Clicking it opens MainWindow on that item.
/// </summary>
public sealed class ItemContextMenu : IDisposable
{
    // Right-click menu marker: a boxed "W" in purple. The game only allows colours from its UIColor sheet,
    // so this is a UIColor row id: 541 = #C05BFE purple (dark theme). To retint, pick another row from the sheet.
    private const char MenuPrefixLetter = 'W';
    private const ushort MenuPrefixColour = 541;

    // Glamour windows whose item icons have no dedicated menu target. Right-clicking an icon there also shows
    // its tooltip, so the hovered item is the one that was right-clicked.
    //   MiragePrismPrismBox = glamour dresser, MiragePrismMiragePlate = glamour plates,
    //   CabinetWithdraw = armoire, Tryon = "Try On" fitting room
    private static readonly HashSet<string> HoveredItemMenuAddons =
        ["MiragePrismPrismBox", "MiragePrismMiragePlate", "CabinetWithdraw", "Tryon"];

    private readonly MainWindow mainWindow;

    public ItemContextMenu(MainWindow mainWindow)
    {
        this.mainWindow = mainWindow;
        Plugin.ContextMenu.OnMenuOpened += OnContextMenuOpened;
    }

    /// <summary>
    /// Runs whenever any right-click menu opens, but only adds our entry when the menu is for an item:
    ///  - inventory items (bags, armoury, saddlebag, retainer): Dalamud gives us the item directly
    ///  - item links in chat: the chat log remembers which linked item was right-clicked
    ///  - glamour dresser / plates / armoire / Try On: the item whose tooltip is showing
    ///  - examining another player: the gear slot that was right-clicked
    ///  - market board item search and listings: the row / item that was right-clicked
    /// Anything else (players, chat text, empty slots...) gets no entry.
    /// </summary>
    private void OnContextMenuOpened(IMenuOpenedArgs args)
    {
        var rawItemId = GetContextMenuItemId(args);
        if (rawItemId == 0)
            return;

        // Raw ids carry HQ (+1,000,000) / collectable (+500,000) offsets; event items (2,000,000+) aren't real items.
        var (baseItemId, kind) = ItemUtil.GetBaseId(rawItemId);
        if (baseItemId == 0 || kind == ItemKind.EventItem)
            return;

        var isHq = kind == ItemKind.Hq;
        args.AddMenuItem(new MenuItem
        {
            Name = "Where Do I Get That?",
            PrefixChar = MenuPrefixLetter,   // boxed letter in front of the entry
            PrefixColor = MenuPrefixColour,
            OnClicked = _ => mainWindow.ShowItem(baseItemId, isHq),
        });
    }

    /// <summary>The raw item id this right-click menu is for, or 0 if it isn't an item menu.</summary>
    private static unsafe uint GetContextMenuItemId(IMenuOpenedArgs args)
    {
        // Windows that keep the right-clicked item in their own agent. Checked first, whatever kind of
        // menu Dalamud reports, because these windows don't hand Dalamud a usable inventory slot.
        switch (args.AddonName)
        {
            case "CharacterInspect":
                return GetInspectItemId();
            case "ItemSearch":
            case "ItemSearchResult":
                return GetMarketBoardItemId(args.AddonName);
        }

        switch (args.Target)
        {
            case MenuTargetInventory { TargetItem: { } item } when item.BaseItemId != 0:
                return item.IsHq ? ItemUtil.GetRawId(item.BaseItemId, ItemKind.Hq) : item.BaseItemId;

            // Item link in chat. A player's name in chat uses the same menu, so skip it when a player is targeted.
            case MenuTargetDefault target when args.AddonName == "ChatLog" && target.TargetContentId == 0:
                var agent = AgentChatLog.Instance();
                return agent != null ? agent->ContextItemId : 0;

            case MenuTargetDefault when args.AddonName != null && HoveredItemMenuAddons.Contains(args.AddonName):
                return (uint)Plugin.GameGui.HoveredItem;

            default:
                return 0;
        }
    }

    /// <summary>
    /// Examine window (inspecting another player): the agent remembers which gear slot was right-clicked.
    /// With glamour shown, the slot's tooltip is for the glamour item rather than the gear underneath, so
    /// when the hovered item is that slot's glamour we use it. Otherwise we use the gear in the slot, and
    /// fall back to the hovered item if the slot is empty.
    /// </summary>
    private static unsafe uint GetInspectItemId()
    {
        var hovered = (uint)Plugin.GameGui.HoveredItem;
        var agent = AgentInspect.Instance();
        if (agent == null)
            return hovered;

        var items = agent->Items;
        var slot = agent->SelectedItemSlot;
        if (slot < 0 || slot >= items.Length || items[slot].ItemId == 0)
            return hovered;

        var gearId = items[slot].ItemId;
        if (hovered != 0)
        {
            // Compare base ids: the hovered id and the agent's ids may differ only by the HQ offset.
            var hoveredBase = ItemUtil.GetBaseId(hovered).ItemId;
            var glamourId = items[slot].GlamourItemId;
            var glamourItems = agent->GlamourItems;
            var glamourSlotId = slot < glamourItems.Length ? glamourItems[slot].ItemId : 0;

            if ((glamourId != 0 && ItemUtil.GetBaseId(glamourId).ItemId == hoveredBase) ||
                (glamourSlotId != 0 && ItemUtil.GetBaseId(glamourSlotId).ItemId == hoveredBase))
                return hovered;
        }

        return gearId;
    }

    /// <summary>
    /// Market board. In the item search list the agent stores the index of the right-clicked row; on the
    /// listings page for one item it stores that item. Falls back to the item whose tooltip is showing.
    /// </summary>
    private static unsafe uint GetMarketBoardItemId(string addonName)
    {
        var agent = AgentItemSearch.Instance();
        if (agent != null)
        {
            if (addonName == "ItemSearchResult" && agent->ResultItemId != 0)
                return agent->ResultItemId;

            var index = agent->ContextItemIndex;
            if (index < agent->ListingPageItemCount && index < agent->ListingPageItemIds.Length)
            {
                var id = agent->ListingPageItemIds[index];
                if (id != 0)
                    return id;
            }
        }

        return (uint)Plugin.GameGui.HoveredItem;
    }

    public void Dispose() => Plugin.ContextMenu.OnMenuOpened -= OnContextMenuOpened;
}
