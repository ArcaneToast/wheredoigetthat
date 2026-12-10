using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Enums;
using KamiToolKit.UI.Nodes;

namespace RarityUI;

/// <summary>
/// The rarity-coloured shapes on the tooltip, built from KamiToolKit solid-colour nodes:
///  - Bar: a row of segments under the name/Source line; tier N lights N+1 segments (Inferior = 1 ... Artifact = 7).
///  - Frame: bracket shapes on the left and right edges of the header, drawn on top of everything and
///    hanging slightly outside the tooltip so the durability/spiritbond bars aren't covered more than needed.
/// ItemTooltip decides WHERE things go; this class only creates, positions, colours and cleans up the nodes.
/// </summary>
public sealed unsafe class RarityDecorations : IDisposable
{
    public const int SegmentCount = 7;   // one per rarity tier in rarity.json
    public const float BarHeight = 4;
    private const float SegmentGap = 2;

    private const float FrameThickness = 3;
    private const float FrameCapLength = 10; // length of the short horizontal ends of each bracket
    private const float FrameOverhang = 3;   // how far the brackets stick out past the tooltip edge

    // Colour of segments above the item's tier.
    private static readonly Vector4 UnlitColour = new(0.25f, 0.25f, 0.25f, 0.9f);

    private readonly List<ColorImageNode> barSegments = new();
    private readonly List<ColorImageNode> frameParts = new(); // [left, leftTop, leftBottom, right, rightTop, rightBottom]

    private nint attachedTooltip; // which ItemDetail addon our nodes live in

    /// <summary>Native pointers of all our nodes, so the layout code can skip them when pushing nodes down.</summary>
    public List<nint> NodeAddresses
    {
        get
        {
            // Plain list, not "yield return": C# doesn't allow pointers inside iterators.
            var addresses = new List<nint>(barSegments.Count + frameParts.Count);
            foreach (var n in barSegments) addresses.Add((nint)n.Node);
            foreach (var n in frameParts) addresses.Add((nint)n.Node);
            return addresses;
        }
    }

    /// <summary>Create the nodes the first time (or if the tooltip addon was recreated).</summary>
    public void EnsureCreated(AtkUnitBase* tooltip, AtkResNode* header)
    {
        if (attachedTooltip == (nint)tooltip && barSegments.Count > 0)
            return;

        DisposeNodes();
        attachedTooltip = (nint)tooltip;

        // Bar lives inside the header container, so it moves with the header.
        for (var i = 0; i < SegmentCount; i++)
        {
            var segment = new ColorImageNode { IsVisible = false };
            segment.AttachNode(header, NodePosition.AsLastChild);
            barSegments.Add(segment);
        }

        // Frame lives on the tooltip's root, added last so it draws on top of everything.
        for (var i = 0; i < 6; i++)
        {
            var part = new ColorImageNode { IsVisible = false };
            part.AttachNode(tooltip->RootNode, NodePosition.AsLastChild);
            frameParts.Add(part);
        }
    }

    /// <summary>Position and colour the bar. Coordinates are in the header container's space.</summary>
    public void UpdateBar(float x, float y, float width, int tier, Vector4 colour)
    {
        var segmentWidth = (width - SegmentGap * (SegmentCount - 1)) / SegmentCount;
        for (var i = 0; i < barSegments.Count; i++)
        {
            var segment = barSegments[i];
            segment.Position = new Vector2(x + i * (segmentWidth + SegmentGap), y);
            segment.Size = new Vector2(segmentWidth, BarHeight);
            segment.Color = i <= tier ? colour : UnlitColour;
            segment.IsVisible = true;
        }
    }

    /// <summary>Position and colour the brackets. Coordinates are in the tooltip root's space.</summary>
    public void UpdateFrame(float tooltipWidth, float top, float bottom, Vector4 colour)
    {
        if (frameParts.Count < 6)
            return;

        var height = bottom - top;
        var leftX = -FrameOverhang;
        var rightX = tooltipWidth + FrameOverhang - FrameThickness;

        Place(frameParts[0], leftX, top, FrameThickness, height, colour);                                  // left |
        Place(frameParts[1], leftX, top, FrameCapLength, FrameThickness, colour);                          // left top -
        Place(frameParts[2], leftX, bottom - FrameThickness, FrameCapLength, FrameThickness, colour);      // left bottom -
        Place(frameParts[3], rightX, top, FrameThickness, height, colour);                                 // right |
        Place(frameParts[4], rightX + FrameThickness - FrameCapLength, top, FrameCapLength, FrameThickness, colour);
        Place(frameParts[5], rightX + FrameThickness - FrameCapLength, bottom - FrameThickness, FrameCapLength, FrameThickness, colour);
    }

    private static void Place(ColorImageNode node, float x, float y, float width, float height, Vector4 colour)
    {
        node.Position = new Vector2(x, y);
        node.Size = new Vector2(width, height);
        node.Color = colour;
        node.IsVisible = true;
    }

    /// <summary>Hide everything (item has no data, or tooltip is refreshing).</summary>
    public void Hide()
    {
        foreach (var n in barSegments) n.IsVisible = false;
        foreach (var n in frameParts) n.IsVisible = false;
    }

    /// <summary>Called when the tooltip addon is destroyed or the plugin unloads.</summary>
    public void DisposeNodes()
    {
        foreach (var n in barSegments) n.Dispose();
        foreach (var n in frameParts) n.Dispose();
        barSegments.Clear();
        frameParts.Clear();
        attachedTooltip = 0;
    }

    public void Dispose() => DisposeNodes();
}
