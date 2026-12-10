using System;
using System.Collections.Generic;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using RarityUI.Windows;
using UIColor = Lumina.Excel.Sheets.UIColor;

namespace RarityUI;

/// <summary>
/// Adds a "Where Do I Get This?" entry (with a purple boxed W) to item right-click menus.
/// Clicking it opens MainWindow on that item.
/// </summary>
public sealed class ItemContextMenu : IDisposable
{
    // Right-click menu marker: a boxed "W" in purple. The game only allows colours from its UIColor sheet,
    // so on load we pick the row closest to this target colour (change it here to retint the marker).
    private const char MenuPrefixLetter = 'W';
    private const uint MenuPrefixTargetRgb = 0x9B59FF; // purple
    private ushort menuPrefixColour;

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
        menuPrefixColour = FindClosestUiColour(MenuPrefixTargetRgb);
        Plugin.ContextMenu.OnMenuOpened += OnContextMenuOpened;
    }

    /// <summary>
    /// Runs whenever any right-click menu opens, but only adds our entry when the menu is for an item:
    ///  - inventory items (bags, armoury, saddlebag, retainer): Dalamud gives us the item directly
    ///  - item links in chat: the chat log remembers which linked item was right-clicked
    ///  - glamour dresser / plates / armoire / Try On: the item whose tooltip is showing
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
            Name = "Where Do I Get This?",
            PrefixChar = MenuPrefixLetter,   // boxed letter in front of the entry
            PrefixColor = menuPrefixColour,
            OnClicked = _ => mainWindow.ShowItem(baseItemId, isHq),
        });
    }

    /// <summary>Find the UIColor row whose colour is closest to the given 0xRRGGBB value.</summary>
    private static ushort FindClosestUiColour(uint targetRgb)
    {
        int tr = (int)(targetRgb >> 16) & 0xFF, tg = (int)(targetRgb >> 8) & 0xFF, tb = (int)targetRgb & 0xFF;
        ushort best = 0;
        var bestDistance = int.MaxValue;
        foreach (var row in Plugin.DataManager.GetExcelSheet<UIColor>())
        {
            var c = row.Dark; // 0xRRGGBBAA, the colour used with the default (dark) UI theme
            int r = (int)(c >> 24) & 0xFF, g = (int)(c >> 16) & 0xFF, b = (int)(c >> 8) & 0xFF;
            var distance = (r - tr) * (r - tr) + (g - tg) * (g - tg) + (b - tb) * (b - tb);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = (ushort)row.RowId;
            }
        }
        return best;
    }

    /// <summary>The raw item id this right-click menu is for, or 0 if it isn't an item menu.</summary>
    private static unsafe uint GetContextMenuItemId(IMenuOpenedArgs args)
    {
        switch (args.Target)
        {
            case MenuTargetInventory { TargetItem: { } item }:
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

    public void Dispose() => Plugin.ContextMenu.OnMenuOpened -= OnContextMenuOpened;
}
