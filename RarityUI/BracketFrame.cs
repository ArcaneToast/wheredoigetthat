using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.UI.Nodes;

namespace RarityUI;

/// <summary>
/// A pair of [ ] brackets made of 6 solid-colour KamiToolKit nodes: on each side a vertical line with a short
/// cap at the top and bottom. Used around the tooltip header (RarityDecorations) and around loot window icons (LootWindow).
/// The nodes are added as the parent's last children, so they draw on top of everything else in it.
/// </summary>
public sealed unsafe class BracketFrame : IDisposable
{
    private readonly float thickness; // line width
    private readonly float capLength; // length of the short horizontal ends

    private readonly List<ColorImageNode> parts = new(); // [left, leftTop, leftBottom, right, rightTop, rightBottom]

    /// <summary>Brackets inside a plain container node (e.g. the tooltip's root node).</summary>
    public BracketFrame(AtkResNode* parent, float thickness, float capLength) : this(thickness, capLength)
    {
        foreach (var part in parts)
            part.AttachNode(parent, NodePosition.AsLastChild);
    }

    /// <summary>Brackets inside a component (e.g. one row of the loot window list).</summary>
    public BracketFrame(AtkComponentNode* parent, float thickness, float capLength) : this(thickness, capLength)
    {
        foreach (var part in parts)
            part.AttachNode(parent, NodePosition.AsLastChild);
    }

    private BracketFrame(float thickness, float capLength)
    {
        this.thickness = thickness;
        this.capLength = capLength;
        for (var i = 0; i < 6; i++)
            parts.Add(new ColorImageNode { IsVisible = false });
    }

    /// <summary>Native pointers of the nodes (so layout code can leave them alone).</summary>
    public IEnumerable<nint> NodeAddresses
    {
        get
        {
            var addresses = new List<nint>(parts.Count);
            foreach (var part in parts) addresses.Add((nint)part.Node);
            return addresses;
        }
    }

    /// <summary>Show the brackets with their OUTER edges at left / top / right / bottom (parent's coordinates).</summary>
    public void Update(float left, float top, float right, float bottom, Vector4 colour)
    {
        var height = bottom - top;
        var rightLineX = right - thickness;

        Place(parts[0], left, top, thickness, height, colour);                                // left |
        Place(parts[1], left, top, capLength, thickness, colour);                             // left top -
        Place(parts[2], left, bottom - thickness, capLength, thickness, colour);              // left bottom -
        Place(parts[3], rightLineX, top, thickness, height, colour);                          // right |
        Place(parts[4], right - capLength, top, capLength, thickness, colour);                // right top -
        Place(parts[5], right - capLength, bottom - thickness, capLength, thickness, colour); // right bottom -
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
        foreach (var part in parts) part.IsVisible = false;
    }

    public void Dispose()
    {
        foreach (var part in parts) part.Dispose();
        parts.Clear();
    }
}
