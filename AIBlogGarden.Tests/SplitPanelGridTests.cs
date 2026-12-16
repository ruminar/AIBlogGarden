using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using AIBlogGarden.Infrastructure;
using AIBlogGarden.Models;
using AIBlogGarden.Services;
using Xunit;

namespace AIBlogGarden.Tests;

public class SplitPanelGridTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DragSavesPanelWidthAndPreservesItWhenTheWindowShrinks(bool panelOnRight)
    {
        RunOnSta(() =>
        {
            var widths = new PanelWidths();
            var (grid, panel, main, splitter) = CreateGrid(widths, panelOnRight);

            Layout(grid, 850);
            Assert.Equal(320, panel.ActualWidth);
            Assert.Null(widths.NoteQuickAssist);

            Drag(splitter, panelOnRight ? -95 : 95);
            Layout(grid, 850);
            Assert.Equal(415, panel.ActualWidth);
            Assert.Equal(415d, widths.NoteQuickAssist);
            Assert.Null(widths.ArticleList);

            var (restoredGrid, restoredPanel, restoredMain, _) = CreateGrid(widths, panelOnRight);
            Layout(restoredGrid, 700);
            Assert.Equal(298, restoredPanel.ActualWidth);
            Assert.Equal(390, restoredMain.ActualWidth);
            Layout(restoredGrid, 850);
            Assert.Equal(415, restoredPanel.ActualWidth);

            Layout(grid, 700);
            Assert.Equal(298, panel.ActualWidth);
            Assert.Equal(390, main.ActualWidth);
            Assert.Equal(415d, widths.NoteQuickAssist);

            Layout(grid, 850);
            Assert.Equal(415, panel.ActualWidth);

            Drag(splitter, panelOnRight ? 500 : -500);
            Layout(grid, 850);
            Assert.Equal(260, panel.ActualWidth);
            Assert.Equal(260d, widths.NoteQuickAssist);
        });
    }

    [Fact]
    public void SavedPanelWidthsRoundTripIndependentlyAndOlderSettingsKeepDefaults()
    {
        var root = Directory.CreateTempSubdirectory("AIBlogGardenWidths_");
        var paths = new PortablePathService(root.FullName);
        try
        {
            File.WriteAllText(paths.SettingsFilePath, """{"SchemaVersion":2,"CheckUpdatesOnStartup":false}""");
            var repository = new WorkspaceRepository(paths, new ArticleMarkdownService(paths));
            var settings = repository.LoadSettings();
            Assert.Null(settings.PanelWidths.ArticleList);
            Assert.Null(settings.PanelWidths.NoteQuickAssist);

            settings.PanelWidths.ArticleList = 275;
            settings.PanelWidths.NoteQuickAssist = 360;
            settings.PanelWidths.IllustrationPreview = 230;
            repository.SaveSettings(settings);
            var loaded = repository.LoadSettings();
            Assert.False(loaded.CheckUpdatesOnStartup);
            Assert.Equal(275d, loaded.PanelWidths.ArticleList);
            Assert.Equal(360d, loaded.PanelWidths.NoteQuickAssist);
            Assert.Equal(230d, loaded.PanelWidths.IllustrationPreview);
            Assert.Null(loaded.PanelWidths.SeriesList);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static (SplitPanelGrid Grid, ColumnDefinition Panel, ColumnDefinition Main, GridSplitter Splitter)
        CreateGrid(PanelWidths widths, bool panelOnRight)
    {
        var grid = new SplitPanelGrid { PanelOnRight = panelOnRight, DataContext = widths };
        var panel = new ColumnDefinition { Width = new GridLength(320), MinWidth = 260 };
        var main = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 390 };
        grid.ColumnDefinitions.Add(panelOnRight ? main : panel);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        grid.ColumnDefinitions.Add(panelOnRight ? panel : main);
        grid.SetBinding(SplitPanelGrid.PanelWidthProperty, new Binding(nameof(PanelWidths.NoteQuickAssist)));

        var splitter = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Columns,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext
        };
        Grid.SetColumn(splitter, 1);
        grid.Children.Add(splitter);

        return (grid, panel, main, splitter);
    }

    private static void Layout(Grid grid, double width)
    {
        grid.Measure(new Size(width, 300));
        grid.Arrange(new Rect(0, 0, width, 300));
    }

    private static void Drag(GridSplitter splitter, double horizontalChange)
    {
        splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
        splitter.RaiseEvent(new DragDeltaEventArgs(horizontalChange, 0) { RoutedEvent = Thumb.DragDeltaEvent });
        splitter.RaiseEvent(new DragCompletedEventArgs(horizontalChange, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
    }

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}

