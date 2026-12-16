using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace AIBlogGarden.Infrastructure;

/// <summary>Keeps the preferred width of a pixel column beside a splitter and a star column.</summary>
public sealed class SplitPanelGrid : Grid
{
    public static readonly DependencyProperty PanelWidthProperty = DependencyProperty.Register(
        nameof(PanelWidth), typeof(double?), typeof(SplitPanelGrid),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (owner, _) => ((SplitPanelGrid)owner).ApplyPreferredWidth()));

    private ColumnDefinition? _panel;
    private GridLength _defaultWidth;

    public double? PanelWidth
    {
        get => (double?)GetValue(PanelWidthProperty);
        set => SetValue(PanelWidthProperty, value);
    }

    public bool PanelOnRight { get; set; }

    public SplitPanelGrid()
    {
        AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnSplitterDragCompleted));
        AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler(OnSplitterKeyDown), handledEventsToo: true);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (ColumnDefinitions.Count == 3)
        {
            var panel = ColumnDefinitions[PanelOnRight ? 2 : 0];
            if (_panel != panel)
            {
                _panel = panel;
                _defaultWidth = panel.Width;
                ApplyPreferredWidth();
            }

            var main = ColumnDefinitions[PanelOnRight ? 0 : 2];
            // Limit the layout without overwriting the user’s preferred width when the window shrinks.
            panel.MaxWidth = Math.Max(panel.MinWidth, constraint.Width - main.MinWidth - ColumnDefinitions[1].Width.Value);
        }

        return base.MeasureOverride(constraint);
    }

    private void ApplyPreferredWidth()
    {
        if (_panel is { } panel)
        {
            panel.Width = PanelWidth is double width && double.IsFinite(width) && width > 0
                ? new GridLength(Math.Max(panel.MinWidth, width))
                : _defaultWidth;
        }
    }

    private void OnSplitterDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled && e.HorizontalChange != 0 && OwnsSplitter(e.OriginalSource))
        {
            RememberPanelWidth();
        }
    }

    private void OnSplitterKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled && e.Key is Key.Left or Key.Right && OwnsSplitter(e.OriginalSource))
        {
            RememberPanelWidth();
        }
    }

    private bool OwnsSplitter(object source) => source is GridSplitter splitter && splitter.Parent == this;

    private void RememberPanelWidth()
    {
        if (_panel is { } panel && panel.Width.IsAbsolute)
        {
            SetCurrentValue(PanelWidthProperty, panel.Width.Value);
        }
    }
}
