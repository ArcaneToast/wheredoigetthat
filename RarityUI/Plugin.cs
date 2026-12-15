using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using KamiToolKit;
using RarityUI.Windows;

namespace RarityUI;

/// <summary>
/// Plugin entry point. Dalamud creates this, awaits LoadAsync, and awaits DisposeAsync on unload.
/// Async because KamiToolKit (used for the rarity shapes) must be initialised/disposed asynchronously.
/// Owns the Dalamud services, the item data (EdbLookup), the tooltip drawer (ItemTooltip),
/// the right-click menu entry (ItemContextMenu) and the windows.
/// </summary>
public sealed class Plugin : IAsyncDalamudPlugin
{
    // Dalamud services, injected automatically on load. Static so any class can use Plugin.Log, Plugin.GameGui etc.
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    // GameGui gives us HoveredItem; AddonLifecycle lets us run code when the ItemDetail tooltip updates.
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    // Framework lets us run cleanup on the game's main thread.
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    // ContextMenu lets us add "Where Do I Get That?" to item right-click menus.
    [PluginService] internal static IContextMenu ContextMenu { get; private set; } = null!;
    // GameConfig lets us read the game's sound settings (Master / System Sounds volume) for the loot sound.
    [PluginService] internal static IGameConfig GameConfig { get; private set; } = null!;
    // ChatGui lets debug commands confirm in chat that they ran.
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;

    private const string CommandName = "/wdigt";

    public Configuration Configuration { get; init; }
    public EdbLookup EdbLookup { get; init; }             // item id -> source / rarity data
    public ItemTooltip? ItemTooltip { get; private set; } // draws Source line + rarity shapes; created in LoadAsync
    public LootSound LootSound { get; init; }             // plays Data/*.ogg at the game's System Sounds volume
    public LootWindow? LootWindow { get; private set; }   // rarity brackets around loot window item icons; created in LoadAsync

    public readonly WindowSystem WindowSystem = new("RarityUI");
    private ConfigWindow ConfigWindow { get; init; }
    private MainWindow MainWindow { get; init; }
    private ItemContextMenu ItemContextMenu { get; init; }

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        // Item data (copied next to the plugin dll into a Data folder at build time)
        var dataDirectory = Path.Combine(PluginInterface.AssemblyLocation.Directory?.FullName!, "Data");
        EdbLookup = new EdbLookup(dataDirectory);
        LootSound = new LootSound(dataDirectory);

        ConfigWindow = new ConfigWindow(this);
        MainWindow = new MainWindow(this);
        WindowSystem.AddWindow(ConfigWindow);
        WindowSystem.AddWindow(MainWindow);

        // "Where Do I Get That?" on item right-click menus, opening MainWindow
        ItemContextMenu = new ItemContextMenu(MainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the item window. '/wdigt config' opens settings, '/wdigt dump' logs the next tooltip's nodes to /xllog, '/wdigt dumploot' does the same for the loot window."
        });

        // Draw our windows, and hook up the buttons on this plugin's entry in the plugin installer
        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;
    }

    /// <summary>Runs after the constructor. KamiToolKit must be ready before ItemTooltip creates any nodes.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await KamiToolKitLibrary.InitializeAsync(PluginInterface, "Where Do I Get That?");
        cancellationToken.ThrowIfCancellationRequested();

        ItemTooltip = new ItemTooltip(this);
        LootWindow = new LootWindow(this, LootSound);
    }

    public async ValueTask DisposeAsync()
    {
        // Unregister everything so nothing leaks after the plugin unloads
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;
        CommandManager.RemoveHandler(CommandName);
        ItemContextMenu.Dispose();

        WindowSystem.RemoveAllWindows();
        ConfigWindow.Dispose();
        MainWindow.Dispose();

        // Removing our nodes touches the game's UI, so do it on the main thread, then shut KamiToolKit down.
        if (ItemTooltip != null)
            await Framework.RunOnFrameworkThread(ItemTooltip.Dispose);
        if (LootWindow != null)
            await Framework.RunOnFrameworkThread(LootWindow.Dispose);
        LootSound.Dispose();
        await KamiToolKitLibrary.DisposeAsync();
    }

    /// <summary>/wdigt toggles the item window; "config" toggles settings; "dump" / "dumploot" arm a one-shot node dump of the tooltip / loot window.</summary>
    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "config":
                ToggleConfigUi();
                break;

            case "dump":
                if (ItemTooltip == null)
                    return;
                ItemTooltip.DumpNextTooltip = true;
                Log.Information("Hover an item: its tooltip nodes will be written to /xllog.");
                break;

            case "dumploot":
                if (LootWindow == null)
                    return;
                LootWindow.RequestDump();
                break;

            default:
                ToggleMainUi();
                break;
        }
    }

    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
}
