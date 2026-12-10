using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.Graphics;
using FFXIVClientStructs.FFXIV.Client.System.Memory;
using FFXIVClientStructs.FFXIV.Component.GUI;
using SeStringBuilder = Lumina.Text.SeStringBuilder;

namespace RarityUI;

/// <summary>
/// Draws an extra line of text ("Source: ...") directly under the item name on the ItemDetail tooltip.
/// Every node that sits below the name gets pushed down by the height of our text, and the tooltip background
/// grows by the same amount. Before each tooltip refresh we put everything back exactly as we found it.
///
/// Settings: the "Show item source" and "Show rarity bar and frame" checkboxes (Configuration.ShowSourceLine /
/// ShowRarityDecorations) are checked at the top of UpdateItemTooltip on every tooltip refresh.
/// </summary>
public sealed unsafe class ItemTooltip : IDisposable
{
    // The game's internal name for the item tooltip window ("addon"), not this plugin's name.
    private const string TooltipAddonName = "ItemDetail";

    private const uint SourceNodeId = 32613;

    private const uint ItemNameNodeId = 33;
    private const uint ItemIconNodeId = 32; // icon component, left of the name

    // Space between the Source line / icon and the rarity bar.
    private const float BarGap = 3;

    // Gap between the name and our line, and between our line and whatever was under the name.
    private const int Padding = 2;

    // Colour of the Source line (R, G, B, A from 0 to 1). Cyan = #00FFFF.
    private static readonly Vector4 SourceLineColour = new(0f, 1f, 1f, 1f);

    private readonly Plugin plugin;

    // Rarity bar + bracket frame (KamiToolKit nodes).
    private readonly RarityDecorations decorations = new();

    // DEBUG: set by /wdigt dump. The next tooltip refresh writes all its nodes to /xllog, then this resets.
    public bool DumpNextTooltip { get; set; }

    // What we moved/resized, so RestoreToNormal can undo it exactly.
    private readonly List<(nint Node, float Y)> movedNodes = new();
    private readonly List<(nint Node, ushort Height)> resizedNodes = new();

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

    /// <summary>Runs just after the game has filled in the tooltip: add our Source line.</summary>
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
        movedNodes.Clear();
        resizedNodes.Clear();
        decorations.DisposeNodes();
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>Put every node we moved or resized back where the game had it.</summary>
    public void RestoreToNormal(AtkUnitBase* itemTooltip)
    {
        foreach (var (node, y) in movedNodes)
        {
            var n = (AtkResNode*)node;
            n->SetPositionFloat(n->X, y);
        }

        foreach (var (node, height) in resizedNodes)
            ((AtkResNode*)node)->SetHeight(height);

        movedNodes.Clear();
        resizedNodes.Clear();

        if (itemTooltip == null)
            return;

        var sourceNode = FindSourceNode(itemTooltip);
        if (sourceNode != null)
            sourceNode->AtkResNode.ToggleVisibility(false);
        decorations.Hide();
    }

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

    /// <summary>Builds the text shown on the tooltip. Change the wording or colours here.</summary>
    private static byte[] BuildSourceText(ItemSourceInfo info)
    {
        // The whole "Source: <name>" line in cyan.
        var bytes = new SeStringBuilder()
            .PushColorRgba(SourceLineColour)
            .Append($"Source: {info.SourceName}")
            .PopColor()
            .ToArray();

        return [.. bytes, 0]; // the game reads text up to a null terminator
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

        var sourceNode = FindSourceNode(itemTooltip);
        if (!showSource && sourceNode != null)
            sourceNode->AtkResNode.ToggleVisibility(false);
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
            if (sourceNode == null)
                sourceNode = CreateSourceNode(itemTooltip, nameNode);
            if (sourceNode != null)
            {
                sourceNode->AtkResNode.ToggleVisibility(true);
                // Always fully opaque. (Copying the name's colour picked up the tooltip's fade-in alpha if the
                // node was created mid-fade, which made the whole line permanently dim.)
                sourceNode->AtkResNode.Color = new ByteColor { R = 0xFF, G = 0xFF, B = 0xFF, A = 0xFF };
                sourceNode->SetText(new ReadOnlySpan<byte>(BuildSourceText(info!)));
                sourceNode->ResizeNodeForCurrentText();

                var sourceY = nameTextBottom + Padding;
                sourceNode->AtkResNode.SetPositionFloat(nameNode->X, sourceY);
                contentBottom = sourceY + sourceNode->AtkResNode.Height;
            }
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
            var skip = new HashSet<nint>(decorations.NodeAddresses);
            if (sourceNode != null)
                skip.Add((nint)sourceNode);
            PushNodesBelow(itemTooltip, nameNode, boxBottom, shift, skip);
            GrowBackground(itemTooltip, shift);
        }

        if (!showRarity)
            return;

        // ---- Rarity bar (spans from the icon's left edge to the same margin on the right) and bracket frame.
        var tooltipWidth = itemTooltip->WindowNode != null ? itemTooltip->WindowNode->AtkResNode.Width : header->Width;
        var barX = icon != null ? icon->X : nameNode->X;
        decorations.UpdateBar(barX, barY, tooltipWidth - barX * 2, info!.RarityTier, info.RarityColour);
        decorations.UpdateFrame(tooltipWidth, header->Y + 2, header->Y + barY + RarityDecorations.BarHeight + 4, info.RarityColour);
    }

    /// <summary>Grow the tooltip background (window frame) to fit what we pushed down.</summary>
    private void GrowBackground(AtkUnitBase* itemTooltip, ushort shift)
    {
        var window = itemTooltip->WindowNode;
        if (window == null)
            return;

        Resize(&window->AtkResNode, (ushort)(window->AtkResNode.Height + shift));
        if (window->Component != null)
        {
            var bg = window->Component->UldManager.SearchNodeById(2);
            if (bg != null)
                Resize(bg, window->AtkResNode.Height);
        }
    }

    /// <summary>
    /// Walk up from the name node. At each level, any sibling that starts at or below the point where we
    /// inserted space is moved down, and the container grows so nothing gets clipped.
    /// </summary>
    private void PushNodesBelow(AtkUnitBase* itemTooltip, AtkResNode* nameNode, float nameBottom, ushort shift, HashSet<nint> skip)
    {
        AtkResNode* current = nameNode;
        var threshold = nameBottom; // in current->ParentNode's coordinates

        while (current->ParentNode != null)
        {
            var parent = current->ParentNode;

            for (var i = 0; i < itemTooltip->UldManager.NodeListCount; i++)
            {
                var n = itemTooltip->UldManager.NodeList[i];
                if (n == null || n == current || skip.Contains((nint)n) || n->ParentNode != parent)
                    continue;
                if (n->Y + 0.5f < threshold)
                    continue;

                movedNodes.Add(((nint)n, n->Y));
                n->SetPositionFloat(n->X, n->Y + shift);
            }

            // Grow this container if it has a real height (root/res nodes with 0 height don't clip).
            if (parent->Height > 0 && parent->ParentNode != null)
                Resize(parent, (ushort)(parent->Height + shift));

            // One level up: the insertion point expressed in the grandparent's coordinates.
            threshold = parent->Y + threshold;
            current = parent;
        }
    }

    /// <summary>Change a node's height and remember the old one for RestoreToNormal.</summary>
    private void Resize(AtkResNode* node, ushort newHeight)
    {
        resizedNodes.Add(((nint)node, node->Height));
        node->SetHeight(newHeight);
    }

    /// <summary>Find our text node in the tooltip, if we've already created it.</summary>
    private static AtkTextNode* FindSourceNode(AtkUnitBase* itemTooltip)
    {
        for (var i = 0; i < itemTooltip->UldManager.NodeListCount; i++)
        {
            var node = itemTooltip->UldManager.NodeList[i];
            if (node != null && node->NodeId == SourceNodeId)
                return (AtkTextNode*)node;
        }
        return null;
    }

    /// <summary>Create our text node once and attach it to the tooltip next to the item name. Font/colour settings live here.</summary>
    private static AtkTextNode* CreateSourceNode(AtkUnitBase* itemTooltip, AtkResNode* nameNode)
    {
        var nameText = nameNode->Type == NodeType.Text ? (AtkTextNode*)nameNode : null;

        var node = IMemorySpace.GetUISpace()->Create<AtkTextNode>();
        if (node == null)
            return null;

        node->AtkResNode.Type = NodeType.Text;
        node->AtkResNode.NodeId = SourceNodeId;
        node->AtkResNode.NodeFlags = NodeFlags.AnchorLeft | NodeFlags.AnchorTop;
        node->AtkResNode.DrawFlags = 0;
        node->AtkResNode.SetWidth(50);
        node->AtkResNode.SetHeight(14);
        node->AtkResNode.Color = new ByteColor { R = 0xFF, G = 0xFF, B = 0xFF, A = 0xFF };
        node->TextColor = new ByteColor { R = 0xCC, G = 0xCC, B = 0xCC, A = 0xFF };
        node->EdgeColor = nameText != null ? nameText->EdgeColor : new ByteColor { R = 0, G = 0, B = 0, A = 0xFF };
        node->LineSpacing = 14;
        node->AlignmentFontType = 0x00; // left aligned, default font
        node->FontSize = 12;
        node->TextFlags = TextFlags.Edge | TextFlags.AutoAdjustNodeSize;

        // Link it in as a sibling right before the name node, in the same container.
        var prev = nameNode->PrevSiblingNode;
        node->AtkResNode.ParentNode = nameNode->ParentNode;
        node->AtkResNode.PrevSiblingNode = prev;
        node->AtkResNode.NextSiblingNode = nameNode;
        if (prev != null)
            prev->NextSiblingNode = (AtkResNode*)node;
        nameNode->PrevSiblingNode = (AtkResNode*)node;

        itemTooltip->UldManager.UpdateDrawNodeList();
        return node;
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

    /// <summary>On plugin unload: restore the tooltip and remove our node so the game isn't left with a dangling node.</summary>
    private void Cleanup()
    {
        var atkUnitBase = (AtkUnitBase*)Plugin.GameGui.GetAddonByName(TooltipAddonName, 1).Address;
        if (atkUnitBase == null)
            return;

        RestoreToNormal(atkUnitBase);
        decorations.Dispose();

        for (var i = 0; i < atkUnitBase->UldManager.NodeListCount; i++)
        {
            var node = atkUnitBase->UldManager.NodeList[i];
            if (node == null || node->NodeId != SourceNodeId)
                continue;
            if (node->ParentNode != null && node->ParentNode->ChildNode == node)
                node->ParentNode->ChildNode = node->PrevSiblingNode;
            if (node->PrevSiblingNode != null)
                node->PrevSiblingNode->NextSiblingNode = node->NextSiblingNode;
            if (node->NextSiblingNode != null)
                node->NextSiblingNode->PrevSiblingNode = node->PrevSiblingNode;
            atkUnitBase->UldManager.UpdateDrawNodeList();
            node->Destroy(true);
            break;
        }
    }

    public void Dispose()
    {
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreRequestedUpdate, TooltipAddonName, OnPreRequestedUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostRequestedUpdate, TooltipAddonName, OnPostRequestedUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, TooltipAddonName, OnPreFinalize);
        Cleanup();
    }
}
