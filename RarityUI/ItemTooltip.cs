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
/// </summary>
public sealed unsafe class ItemTooltip : IDisposable
{
    private const string AddonName = "ItemDetail";

    private const uint SourceNodeId = 32613;

    // ItemDetail's item name text node. Check with /xldata -> Addon Inspector -> ItemDetail if this ever moves.
    private const uint ItemNameNodeId = 32;

    // Gap between the name and our line, and between our line and whatever was under the name.
    private const int Padding = 2;

    // Colour of the Source line (R, G, B, A from 0 to 1). Cyan = #00FFFF.
    private static readonly Vector4 SourceLabelColour = new(0f, 1f, 1f, 1f);

    private readonly Plugin plugin;

    // What we moved/resized, so RestoreToNormal can undo it exactly.
    private readonly List<(nint Node, float Y)> movedNodes = new();
    private readonly List<(nint Node, ushort Height)> resizedNodes = new();

    public ItemTooltip(Plugin plugin)
    {
        this.plugin = plugin;
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PreRequestedUpdate, AddonName, OnPreRequestedUpdate);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, AddonName, OnPostRequestedUpdate);
        Plugin.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, OnPreFinalize);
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
        // The addon (and our node with it) is about to be destroyed; forget the pointers.
        movedNodes.Clear();
        resizedNodes.Clear();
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
    }

    /// <summary>Called after the game has filled in the tooltip for the hovered item.</summary>
    public void OnItemTooltip(AtkUnitBase* itemTooltip)
    {
        if (itemTooltip == null)
            return;

        var info = plugin.EdbLookup.Get(Plugin.GameGui.HoveredItem);
        var text = info == null ? null : BuildSourceText(info);

        UpdateItemTooltip(itemTooltip, text);
    }

    /// <summary>Builds the text shown on the tooltip. Change the wording or colours here.</summary>
    private static byte[] BuildSourceText(ItemSourceInfo info)
    {
        // Rarity will slot in here later, e.g. PushColorRgba with the colour from rarity.json.
        return new SeStringBuilder()
            .PushColorRgba(SourceLabelColour)
            .Append($"Source: {info.SourceName}")
            .PopColor()
            .ToArray();
    }

    /// <summary>Shows/hides our text node, positions it under the name and makes room for it.</summary>
    private void UpdateItemTooltip(AtkUnitBase* itemTooltip, byte[]? text)
    {
        var sourceNode = FindSourceNode(itemTooltip);

        if (text == null)
        {
            if (sourceNode != null)
                sourceNode->AtkResNode.ToggleVisibility(false);
            return;
        }

        var nameNode = itemTooltip->GetNodeById(ItemNameNodeId);
        if (nameNode == null || nameNode->ParentNode == null)
            return;

        if (sourceNode == null)
        {
            sourceNode = CreateSourceNode(itemTooltip, nameNode);
            if (sourceNode == null)
                return;
        }

        // Set the text and let the node size itself to it.
        sourceNode->AtkResNode.ToggleVisibility(true);
        sourceNode->SetText(text);
        sourceNode->ResizeNodeForCurrentText();

        var nameBottom = nameNode->Y + nameNode->Height;
        var shift = (ushort)(sourceNode->AtkResNode.Height + Padding);

        // Place our line directly under the name, left-aligned with it.
        sourceNode->AtkResNode.SetPositionFloat(nameNode->X, nameBottom + Padding);

        // Push everything below the name down, at every level from the name's container up to the root.
        PushNodesBelow(itemTooltip, nameNode, nameBottom, shift, (AtkResNode*)sourceNode);

        // Grow the tooltip background to fit.
        var window = itemTooltip->WindowNode;
        if (window != null)
        {
            Resize(&window->AtkResNode, (ushort)(window->AtkResNode.Height + shift));
            if (window->Component != null)
            {
                var bg = window->Component->UldManager.SearchNodeById(2);
                if (bg != null)
                    Resize(bg, window->AtkResNode.Height);
            }
        }
    }

    /// <summary>
    /// Walk up from the name node. At each level, any sibling that starts at or below the point where we
    /// inserted space is moved down, and the container grows so nothing gets clipped.
    /// </summary>
    private void PushNodesBelow(AtkUnitBase* itemTooltip, AtkResNode* nameNode, float nameBottom, ushort shift, AtkResNode* ourNode)
    {
        AtkResNode* current = nameNode;
        var threshold = nameBottom; // in current->ParentNode's coordinates

        while (current->ParentNode != null)
        {
            var parent = current->ParentNode;

            for (var i = 0; i < itemTooltip->UldManager.NodeListCount; i++)
            {
                var n = itemTooltip->UldManager.NodeList[i];
                if (n == null || n == current || n == ourNode || n->ParentNode != parent)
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
        node->AtkResNode.Color = nameNode->Color;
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

    // ---------------------------------------------------------------- cleanup

    /// <summary>On plugin unload: restore the tooltip and remove our node so the game isn't left with a dangling node.</summary>
    private void Cleanup()
    {
        var atkUnitBase = (AtkUnitBase*)Plugin.GameGui.GetAddonByName(AddonName, 1).Address;
        if (atkUnitBase == null)
            return;

        RestoreToNormal(atkUnitBase);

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
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreRequestedUpdate, AddonName, OnPreRequestedUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PostRequestedUpdate, AddonName, OnPostRequestedUpdate);
        Plugin.AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, AddonName, OnPreFinalize);
        Cleanup();
    }
}
