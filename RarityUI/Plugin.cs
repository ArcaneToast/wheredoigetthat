using Dalamud.Game.Command;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.IoC;
using Dalamud.Plugin;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using UIColor = Lumina.Excel.Sheets.UIColor;
using KamiToolKit;
using RarityUI.Windows;

namespace RarityUI;

/// <summary>
/// Plugin entry point. Dalamud creates this, awaits LoadAsync, and awaits DisposeAsync on unload.
/// Async because KamiToolKit (used for the rarity shapes) must be initialised/disposed asynchronously.
/// Owns the Dalamud services, the item data (EdbLookup) and the tooltip drawer (ItemTooltip).
/// </summary>
public sealed class Plugin : IAsyncDalamudPlugin
{
    // Dalamud services, injected automatically on load. Static so any class can use Plugin.Log, Plugin.GameGui etc.
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    // GameGui gives us HoveredItem; AddonLifecycle lets us run code when the ItemDetail tooltip updates.
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    // Framework lets us run cleanup on the game's main thread.
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    // ContextMenu lets us add "Where Do I Get This?" to item right-click menus.
    [PluginService] internal static IContextMenu ContextMenu { get; private set; } = null!;

    private const string CommandName = "/pmycommand";
    private const string DebugCommandName = "/wdigt"; // DEBUG: remove once tooltip layout is sorted

    public Configuration Configuration { get; init; }
    public EdbLookup EdbLookup { get; init; }     // item id -> source / rarity data
    public ItemTooltip? ItemTooltip { get; private set; } // draws Source line + rarity shapes; created in LoadAsync

    public readonly WindowSystem WindowSystem = new("RarityUI");
    private ConfigWindow ConfigWindow { get; init; }
    private MainWindow MainWindow { get; init; }

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        // Item data (copied next to the plugin dll into a Data folder at build time)
        var dataDirectory = Path.Combine(PluginInterface.AssemblyLocation.Directory?.FullName!, "Data");
        EdbLookup = new EdbLookup(dataDirectory);

        ConfigWindow = new ConfigWindow(this);
        MainWindow = new MainWindow(this);

        WindowSystem.AddWindow(ConfigWindow);
        WindowSystem.AddWindow(MainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "A useful message to display in /xlhelp"
        });

        CommandManager.AddHandler(DebugCommandName, new CommandInfo(OnDebugCommand)
        {
            HelpMessage = "Debug: '/wdigt dump' logs the next item tooltip's nodes to /xllog"
        });

        // Add "Where Do I Get This?" to item right-click menus
        menuPrefixColour = FindClosestUiColour(MenuPrefixTargetRgb);
        ContextMenu.OnMenuOpened += OnContextMenuOpened;

        // Tell the UI system that we want our windows to be drawn through the window system
        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;

        // This adds a button to the plugin installer entry of this plugin which allows
        // toggling the display status of the configuration ui
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;

        // Adds another button doing the same but for the main ui of the plugin
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        // Add a simple message to the log with level set to information
        // Use /xllog to open the log window in-game
        // Example Output: 00:57:54.959 | INF | [RarityUI] ===A cool log message from RarityUI===
        Log.Information($"===A cool log message from {PluginInterface.Manifest.Name}===");
    }

    /// <summary>Runs after the constructor. KamiToolKit must be ready before ItemTooltip creates any nodes.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await KamiToolKitLibrary.InitializeAsync(PluginInterface, "Where Do I Get That?");
        cancellationToken.ThrowIfCancellationRequested();

        ItemTooltip = new ItemTooltip(this);
    }

    public async ValueTask DisposeAsync()
    {
        // Unregister all actions to not leak anything during disposal of plugin
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        ContextMenu.OnMenuOpened -= OnContextMenuOpened;
        
        WindowSystem.RemoveAllWindows();

        ConfigWindow.Dispose();
        MainWindow.Dispose();

        CommandManager.RemoveHandler(CommandName);
        CommandManager.RemoveHandler(DebugCommandName);

        // Removing our nodes touches the game's UI, so do it on the main thread, then shut KamiToolKit down.
        if (ItemTooltip != null)
            await Framework.RunOnFrameworkThread(ItemTooltip.Dispose);
        await KamiToolKitLibrary.DisposeAsync();
    }

    private void OnCommand(string command, string args)
    {
        // In response to the slash command, toggle the display status of our main ui
        MainWindow.Toggle();
    }
    
    // Glamour windows whose item icons have no dedicated menu target. Right-clicking an icon there also shows
    // its tooltip, so the hovered item is the one that was right-clicked.
    //   MiragePrismPrismBox = glamour dresser, MiragePrismMiragePlate = glamour plates,
    //   CabinetWithdraw = armoire, Tryon = "Try On" fitting room
    // Right-click menu marker: a boxed "W" in purple. The game only allows colours from its UIColor sheet,
    // so on load we pick the row closest to this target colour (change it here to retint the marker).
    private const char MenuPrefixLetter = 'W';
    private const uint MenuPrefixTargetRgb = 0x9B59FF; // purple
    private ushort menuPrefixColour;

    private static readonly HashSet<string> HoveredItemMenuAddons =
        ["MiragePrismPrismBox", "MiragePrismMiragePlate", "CabinetWithdraw", "Tryon"];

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
            OnClicked = _ => MainWindow.ShowItem(baseItemId, isHq),
        });
    }

    /// <summary>Find the UIColor row whose colour is closest to the given 0xRRGGBB value.</summary>
    private static ushort FindClosestUiColour(uint targetRgb)
    {
        int tr = (int)(targetRgb >> 16) & 0xFF, tg = (int)(targetRgb >> 8) & 0xFF, tb = (int)targetRgb & 0xFF;
        ushort best = 0;
        var bestDistance = int.MaxValue;
        foreach (var row in DataManager.GetExcelSheet<UIColor>())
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
                return (uint)GameGui.HoveredItem;

            default:
                return 0;
        }
    }

    /// <summary>DEBUG: /wdigt dump arms a one-shot node dump for the next tooltip you hover.</summary>
    private void OnDebugCommand(string command, string args)
    {
        if (args.Trim() == "dump" && ItemTooltip != null)
        {
            ItemTooltip.DumpNextTooltip = true;
            Log.Information("Hover an item: its tooltip nodes will be written to /xllog.");
        }
    }

    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
}
