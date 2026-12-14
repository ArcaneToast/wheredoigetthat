using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.UI.Nodes;
using Lumina.Text.ReadOnly;
using SeStringBuilder = Lumina.Text.SeStringBuilder;

namespace RarityUI;

/// <summary>
/// Adds custom tooltip information to the "ItemDetail" window. Including source and drawing rarity decorations.
/// Both are drawn from local json files.
/// Based on Price Insight's implementation.
/// </summary>
public sealed unsafe class ItemTooltip : IDisposable
{
    private const string TooltipAddonName = "ItemDetail"; // The game's internal name for the item tooltip window ("addon"), not this plugin's name.
    private const uint ItemNameNodeId = 33; // node id for the item name in the tooltip
    private const uint ItemIconNodeId = 32; // node id icon component, left of the name

    // Space between the Source line / icon and the rarity bar.
    private const float BarGap = 3;

    // Gap between the name and our line, and between our line and whatever was under the name.
    private const int Padding = 2;

    // Source line look: colour (R, G, B, A from 0 to 1; cyan = #00FFFF), font size and line height.
    private static readonly Vector4 SourceLineColour = new(0f, 1f, 1f, 1f);
    private const uint SourceFontSize = 12;
    private const float SourceLineHeight = 14;

    private readonly Plugin plugin;

    // Rarity bar + bracket frame (KamiToolKit nodes).
    private readonly RarityDecorations decorations = new();

    // The "Source: ..." line (a KamiToolKit text node), and which tooltip addon it lives in.
    private TextNode? sourceNode;
    private nint sourceNodeTooltip;

    // Pushes game nodes down to make room for ours, and puts them back before each refresh.
    private readonly TooltipLayout layout = new();

    // DEBUG: set by "/wdigt dump". The next tooltip refresh writes all its nodes to /xllog, then this resets.
    public bool DumpNextTooltip { get; set; }

    public ItemTooltip(Plugin plugin)
    {
        this.plugin = plugin;
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PreRequestedUpdate, TooltipAddonName, OnPreRequestedUpdate);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, TooltipAddonName, OnPostRequestedUpdate);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, TooltipAddonName, OnPreFinalize);
    }

    // ---------------------------------------------------------------- lifecycle hooks

    /// <summary>Runs just before the game refreshes the tooltip: undo our changes so the game starts clean.</summary>
    private void OnPreRequestedUpdate(AddonEvent type, AddonArgs args)
    {
        try
        {
            RestoreToNormal((AtkUnitBase*)args.Addon.Address);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to restore item tooltip");
        }
    }

    /// <summary>Runs just after the game has filled in the tooltip: add our content.</summary>
    private void OnPostRequestedUpdate(AddonEvent type, AddonArgs args)
    {
        try
        {
            OnItemTooltip((AtkUnitBase*)args.Addon.Address);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Failed to draw on item tooltip");
        }
    }

    /// <summary>Runs when the tooltip addon is being destroyed (e.g. zoning, UI reload).</summary>
    private void OnPreFinalize(AddonEvent type, AddonArgs args)
    {
        // The addon (and our nodes with it) is about to be destroyed; forget the pointers.
        layout.Forget();
        decorations.DisposeNodes();
        DisposeSourceNode();
    }

    // ---------------------------------------------------------------- main flow

    /// <summary>Called after the game has filled in the tooltip for the hovered item.</summary>
    public void OnItemTooltip(AtkUnitBase* itemTooltip)
    {
        if (itemTooltip == null)
            return;

        if (DumpNextTooltip)
        {
            DumpNextTooltip = false;
            DumpNodes(itemTooltip);
        }

        var info = plugin.EdbLookup.Get(Plugin.GameGui.HoveredItem);
        UpdateItemTooltip(itemTooltip, info);
    }

    /// <summary>
    /// Lays out everything we add to the header: the Source line under the name, the rarity bar under that,
    /// the bracket frame around the header, then pushes the rest of the tooltip down to make room.
    /// </summary>
    private void UpdateItemTooltip(AtkUnitBase* itemTooltip, ItemSourceInfo? info)
    {
        // ---- CONFIG CHECK: which parts to draw, from the settings window checkboxes (see Configuration.cs).
        // Read on every refresh, so toggling a setting takes effect the next time an item is hovered.
        // Nothing is drawn for items that aren't in eorzeadatabase.json (info == null).
        var config = plugin.Configuration;
        var showSource = info != null && config.ShowSourceLine;          // Check for setting "Show item source"
        var showRarity = info != null && config.ShowRarityDecorations;   // Chedk for setting "Show rarity bar and frame"

        if (!showSource && sourceNode != null)
            sourceNode.IsVisible = false;
        if (!showRarity)
            decorations.Hide();
        if (!showSource && !showRarity)
            return;

        var nameNode = itemTooltip->GetNodeById(ItemNameNodeId);
        if (nameNode == null || nameNode->ParentNode == null)
            return;
        var header = nameNode->ParentNode;

        // The name node is a tall box (room for 2-line names) with the text centred vertically in it,
        // so measure the real text height. The name itself always stays where the game put it.
        ushort nameTextWidth = 0, nameTextHeight = 0;
        if (nameNode->Type == NodeType.Text)
            ((AtkTextNode*)nameNode)->GetTextDrawSize(&nameTextWidth, &nameTextHeight);

        var boxTop = nameNode->Y;
        var boxBottom = boxTop + nameNode->Height;
        var nameTextBottom = nameTextHeight > 0
                                 ? boxTop + (nameNode->Height - nameTextHeight) / 2f + nameTextHeight
                                 : boxBottom;

        // Bottom of everything we've added so far (header coordinates).
        var contentBottom = nameTextBottom;

        // ---- Source line: directly under the name's text
        if (showSource)
        {
            var source = GetSourceNode(itemTooltip, header);
            var sourceY = nameTextBottom + Padding;
            source.String = BuildSourceText(info!);
            source.Position = new Vector2(nameNode->X, sourceY);
            source.Size = new Vector2(nameNode->Width, SourceLineHeight);
            source.IsVisible = true;
            contentBottom = sourceY + SourceLineHeight;
        }

        // ---- Rarity bar position: under whichever is lower, our content or the item icon
        var icon = itemTooltip->GetNodeById(ItemIconNodeId);
        var barY = 0f;
        if (showRarity)
        {
            decorations.EnsureCreated(itemTooltip, header);
            var iconBottom = icon != null ? icon->Y + icon->Height : 0;
            barY = MathF.Max(contentBottom, iconBottom) + BarGap;
            contentBottom = barY + RarityDecorations.BarHeight + Padding;
        }

        // ---- Make room: everything below the name box moves down by however much our content sticks out.
        var overflow = contentBottom - boxBottom;
        var shift = overflow > 0 ? (ushort)MathF.Ceiling(overflow) : (ushort)0;
        if (shift > 0)
        {
            var skip = new HashSet<nint>(decorations.NodeAddresses); // our nodes: never pushed
            if (sourceNode != null)
                skip.Add((nint)sourceNode.Node);
            layout.MakeRoom(itemTooltip, nameNode, boxBottom, shift, skip);
        }

        if (!showRarity)
            return;

        // ---- Rarity bar (spans from the icon's left edge to the same margin on the right) and bracket frame.
        var tooltipWidth = itemTooltip->WindowNode != null ? itemTooltip->WindowNode->AtkResNode.Width : header->Width;
        var barX = icon != null ? icon->X : nameNode->X;
        decorations.UpdateBar(barX, barY, tooltipWidth - barX * 2, info!.RarityTier, info.RarityColour);
        decorations.UpdateFrame(tooltipWidth, header->Y + 2, header->Y + barY + RarityDecorations.BarHeight + 4, info.RarityColour);
    }

    /// <summary>Undo everything we did to the tooltip (called before each game refresh and on unload).</summary>
    public void RestoreToNormal(AtkUnitBase* itemTooltip)
    {
        layout.Restore();

        if (itemTooltip == null)
            return;

        if (sourceNode != null)
            sourceNode.IsVisible = false;
        decorations.Hide();
    }

    // ---------------------------------------------------------------- Source line

    /// <summary>Builds the text shown on the tooltip. Change the wording here (colour/size are set on the node).</summary>
    private static ReadOnlySeString BuildSourceText(ItemSourceInfo info)
        => new SeStringBuilder().Append($"Source: {info.SourceName}").ToReadOnlySeString();

    /// <summary>Our Source text node, created the first time (or again if the tooltip addon was recreated).</summary>
    private TextNode GetSourceNode(AtkUnitBase* itemTooltip, AtkResNode* header)
    {
        if (sourceNode != null && sourceNodeTooltip == (nint)itemTooltip)
            return sourceNode;

        DisposeSourceNode();
        sourceNode = new TextNode
        {
            FontSize = SourceFontSize,
            TextColor = SourceLineColour,
            TextOutlineColor = new Vector4(0f, 0f, 0f, 1f), // black outline, like the item name
            TextFlags = TextFlags.Edge,
            IsVisible = false,
        };
        sourceNode.AttachNode(header, NodePosition.AsLastChild); // inside the header, so it moves with it
        sourceNodeTooltip = (nint)itemTooltip;
        return sourceNode;
    }

    private void DisposeSourceNode()
    {
        sourceNode?.Dispose();
        sourceNode = null;
        sourceNodeTooltip = 0;
    }

    // ---------------------------------------------------------------- debug

    /// <summary>DEBUG: log every node in the tooltip (id, type, parent, position, size, text) to /xllog.</summary>
    private static void DumpNodes(AtkUnitBase* itemTooltip)
    {
        Plugin.Log.Information($"---- {TooltipAddonName} node dump ({itemTooltip->UldManager.NodeListCount} nodes) ----");
        for (var i = 0; i < itemTooltip->UldManager.NodeListCount; i++)
        {
            var n = itemTooltip->UldManager.NodeList[i];
            if (n == null)
                continue;

            var parentId = n->ParentNode == null ? 0 : n->ParentNode->NodeId;
            var visible = n->NodeFlags.HasFlag(NodeFlags.Visible) ? "" : " [hidden]";
            var text = "";
            if (n->Type == NodeType.Text)
            {
                var t = (AtkTextNode*)n;
                text = $" font={t->FontSize} text=\"{t->NodeText.ToString().Replace("\n", "\\n")}\"";
            }

            Plugin.Log.Information(
                $"id={n->NodeId} type={n->Type} parent={parentId} x={n->X} y={n->Y} w={n->Width} h={n->Height}{visible}{text}");
        }
        Plugin.Log.Information("---- end of dump ----");
    }

    // ---------------------------------------------------------------- cleanup

    /// <summary>On plugin unload: put the tooltip back to normal and remove our nodes.</summary>
    private void Cleanup()
    {
        var atkUnitBase = (AtkUnitBase*)Plugin.GameGui.GetAddonByName(TooltipAddonName, 1).Address;
        if (atkUnitBase != null)
            RestoreToNormal(atkUnitBase);

        decorations.Dispose();
        DisposeSourceNode();
    }

    public void Dispose()
    {
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreRequestedUpdate, TooltipAddonName, OnPreRequestedUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostRequestedUpdate, TooltipAddonName, OnPostRequestedUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, TooltipAddonName, OnPreFinalize);
        Cleanup();
    }
}
