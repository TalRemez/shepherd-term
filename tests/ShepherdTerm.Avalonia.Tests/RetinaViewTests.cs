using Avalonia.Headless.XUnit;
using FluentAssertions;
using ShepherdTerm.Rendering;
using Xunit;

namespace ShepherdTerm.Avalonia.Tests;

/// <summary>A pane moving between a 1x and a 2x (Retina) display (TopLevel.ScalingChanged).</summary>
public class RetinaViewTests
{
    [AvaloniaFact]
    public void ScalingChange_RebuildsTheMetrics_AndResizesTheGridAndPty()
    {
        using var h = new ViewHarness(BlockOptions.Off, width: 703, height: 241);
        h.Frame().Font.Scale.Should().Be(1.0);

        h.View.RenderScaleOverride = 2.0;
        h.View.OnScalingChanged();

        var frame = h.Frame();
        frame.Font.Scale.Should().Be(2.0, "glyphs are rasterised for the new device scale");
        var metrics = CellMetrics.For(frame.Font);
        h.View.CellWidth.Should().Be(metrics.CellWidthPx / 2.0, "cells are whole device pixels");
        h.View.CellHeight.Should().Be(metrics.CellHeightPx / 2.0);
        h.View.Columns.Should().Be((int)(h.View.Bounds.Width / h.View.CellWidth));
        h.View.VisibleRows.Should().Be((int)(h.View.Bounds.Height / h.View.CellHeight));
        h.Session.Buffer.Cols.Should().Be(h.View.Columns, "the pty follows the grid");
        h.Session.Buffer.Rows.Should().Be(h.View.VisibleRows);

        h.View.RenderScaleOverride = 1.0;
        h.View.OnScalingChanged();
        h.Frame().Font.Scale.Should().Be(1.0);
        h.Session.Buffer.Cols.Should().Be(h.View.Columns);
    }
}
