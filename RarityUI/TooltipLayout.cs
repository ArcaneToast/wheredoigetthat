using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace RarityUI;

/// <summary>
/// Makes room in the game's tooltip for content we insert, and undoes it again.
///  - MakeRoom: push every game node below a point down by N pixels (at every container level up to the root)
///    and grow the tooltip background to match.
///  - Restore: put every node we moved or resized back exactly where the game had it.
/// ItemTooltip calls Restore before each game refresh and MakeRoom after it, so the game always starts clean.
/// </summary>
public sealed unsafe class TooltipLayout
{
    // What we moved/resized, so Restore can undo it exactly.
    private readonly List<(nint Node, float Y)> movedNodes = new();
    private readonly List<(nint Node, ushort Height)> resizedNodes = new();

    /// <summary>
    /// Push everything at or below <paramref name="insertY"/> (in <paramref name="anchor"/>'s parent's coordinates)
    /// down by <paramref name="shift"/>, then grow the tooltip background. Nodes in <paramref name="skip"/> are ours
    /// and are left alone.
    /// </summary>
    public void MakeRoom(AtkUnitBase* tooltip, AtkResNode* anchor, float insertY, ushort shift, HashSet<nint> skip)
    {
        if (shift == 0)
            return;

        PushNodesBelow(tooltip, anchor, insertY, shift, skip);
        GrowBackground(tooltip, shift);
    }

    /// <summary>Put every node we moved or resized back where the game had it.</summary>
    public void Restore()
    {
        foreach (var (node, y) in movedNodes)
        {
            var n = (AtkResNode*)node;
            n->SetPositionFloat(n->X, y);
        }

        foreach (var (node, height) in resizedNodes)
            ((AtkResNode*)node)->SetHeight(height);

        Forget();
    }

    /// <summary>Drop the saved pointers without touching them (the tooltip addon is being destroyed).</summary>
    public void Forget()
    {
        movedNodes.Clear();
        resizedNodes.Clear();
    }

    /// <summary>
    /// Walk up from the anchor node. At each level, any sibling that starts at or below the insertion point is
    /// moved down, and the container grows so nothing gets clipped.
    /// </summary>
    private void PushNodesBelow(AtkUnitBase* tooltip, AtkResNode* anchor, float insertY, ushort shift, HashSet<nint> skip)
    {
        var current = anchor;
        var threshold = insertY; // in current->ParentNode's coordinates

        while (current->ParentNode != null)
        {
            var parent = current->ParentNode;

            for (var i = 0; i < tooltip->UldManager.NodeListCount; i++)
            {
                var n = tooltip->UldManager.NodeList[i];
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

    /// <summary>Grow the tooltip background (window frame) by the same amount we pushed things down.</summary>
    private void GrowBackground(AtkUnitBase* tooltip, ushort shift)
    {
        var window = tooltip->WindowNode;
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

    /// <summary>Change a node's height and remember the old one for Restore.</summary>
    private void Resize(AtkResNode* node, ushort newHeight)
    {
        resizedNodes.Add(((nint)node, node->Height));
        node->SetHeight(newHeight);
    }
}
