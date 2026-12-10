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

        // You might normally want to embed resources and load them from the manifest stream
        var goatImagePath = Path.Combine(PluginInterface.AssemblyLocation.Directory?.FullName!, "goat.png");

        // Item data (copied next to the plugin dll into a Data folder at build time)
        var dataDirectory = Path.Combine(PluginInterface.AssemblyLocation.Directory?.FullName!, "Data");
        EdbLookup = new EdbLookup(dataDirectory);

        ConfigWindow = new ConfigWindow(this);
        MainWindow = new MainWindow(this, goatImagePath);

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
