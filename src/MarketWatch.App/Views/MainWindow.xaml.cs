using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using MarketWatch.App.Services;
using MarketWatch.App.ViewModels;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using ScottPlot;

namespace MarketWatch.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly AppStateCoordinator _coordinator;
    private readonly ThemeManager _themeManager;

    public bool AllowTrueClose { get; set; }
    internal Task LastClosingSaveTask { get; private set; } = Task.CompletedTask;

    public MainWindow(MainViewModel viewModel, AppStateCoordinator coordinator, ThemeManager themeManager)
    {
        InitializeComponent();
        _vm = viewModel;
        _coordinator = coordinator;
        _themeManager = themeManager;
        DataContext = _vm;

        Width = _coordinator.Settings.WindowWidth;
        Height = _coordinator.Settings.WindowHeight;

        _vm.IntradayChart.ChartDataChanged += OnChartDataChanged;
        _vm.ColumnSortClearRequested += OnColumnSortClearRequested;
        _themeManager.ThemeOrColorsChanged += OnThemeChanged;
        _themeManager.ApplyToWindow(this);

        ConfigurePlotInteraction();
    }

    private void ConfigurePlotInteraction()
    {
        IntradayPlot.UserInputProcessor.IsEnabled = false;
    }

    private void OnColumnSortClearRequested()
    {
        Dispatcher.BeginInvoke(() =>
        {
            WatchlistGrid.Items.SortDescriptions.Clear();
            foreach (var col in WatchlistGrid.Columns)
            {
                col.SortDirection = null;
            }
            WatchlistGrid.Items.Refresh();
        });
    }

    private void OnWatchlistPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        TryPrepareContextMenuTarget(e.OriginalSource as DependencyObject, isKeyboardInvoked: false);
    }

    private void OnWatchlistContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Mouse right-click: only allow row context menu when clicking an actual row, and always target that row
        var isKeyboardInvoked = e.CursorLeft < 0 && e.CursorTop < 0;
        if (!TryPrepareContextMenuTarget(e.OriginalSource as DependencyObject, isKeyboardInvoked))
        {
            e.Handled = true;
        }
    }

    internal bool TryPrepareContextMenuTarget(DependencyObject? originalSource, bool isKeyboardInvoked)
    {
        if (!isKeyboardInvoked)
        {
            var row = FindAncestor<DataGridRow>(originalSource);
            if (row?.Item is WatchlistItemViewModel vm)
            {
                row.IsSelected = true;
                WatchlistGrid.SelectedItem = vm;
                return true;
            }
            return false;
        }

        return WatchlistGrid.SelectedItem is WatchlistItemViewModel;
    }

    private void OnWatchlistRowClicked(object sender, MouseButtonEventArgs e)
    {
        // Ignore clicks on embedded controls (e.g. mini-window CheckBox), column headers, or scrollbars
        if (IsInsideInteractiveChild(e.OriginalSource as DependencyObject))
            return;

        var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row?.Item is WatchlistItemViewModel item)
        {
            _vm.InspectIntradayCommand.Execute(item);
        }
    }

    private void OnActiveFundCardClicked(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideInteractiveChild(e.OriginalSource as DependencyObject))
            return;

        if (sender is FrameworkElement fe && fe.DataContext is ActiveFundEstimateViewModel fundVm)
        {
            _vm.InspectActiveFundChartCommand.Execute(fundVm);
        }
    }

    private static bool IsInsideInteractiveChild(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is System.Windows.Controls.CheckBox
                or System.Windows.Controls.Primitives.ButtonBase
                or System.Windows.Controls.Primitives.DataGridColumnHeader
                or System.Windows.Controls.Primitives.ScrollBar)
                return true;
            current = GetParentObject(current);
        }
        return false;
    }

    private static T? FindAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        var current = source;
        while (current is not null)
        {
            if (current is T match)
                return match;
            current = GetParentObject(current);
        }
        return null;
    }

    private static DependencyObject? GetParentObject(DependencyObject current)
    {
        if (current is Visual or Visual3D)
        {
            return VisualTreeHelper.GetParent(current);
        }
        return LogicalTreeHelper.GetParent(current);
    }

    private void OnThemeChanged()
    {
        Dispatcher.BeginInvoke(RenderCurrentChart);
    }

    private void OnChartDataChanged()
    {
        Dispatcher.BeginInvoke(RenderCurrentChart);
    }

    private void RenderCurrentChart()
    {
        if (_vm.IntradayChart.SelectedPeriod == ChartPeriod.Intraday && _vm.IntradayChart.IsWatchlistMode)
        {
            RenderIntradayChart(_vm.IntradayChart.CurrentSeries);
        }
        else
        {
            RenderKlineChart(_vm.IntradayChart.CurrentKlineSeries, _vm.IntradayChart.AnchorReferencePrice);
        }
    }

    private void RenderIntradayChart(IntradaySeries? series)
    {
        var plt = IntradayPlot.Plot;
        plt.Clear();
        plt.Axes.DateTimeTicksBottom();

        var isDark = _themeManager.CurrentTheme == MarketWatch.Core.Models.ThemeMode.Dark;
        var bgColor = isDark ? ScottPlot.Color.FromHex("#161B22") : ScottPlot.Color.FromHex("#FFFFFF");
        var gridColor = isDark ? ScottPlot.Color.FromHex("#263142") : ScottPlot.Color.FromHex("#E2E8F0");
        var textColor = isDark ? ScottPlot.Color.FromHex("#94A3B8") : ScottPlot.Color.FromHex("#475569");

        plt.FigureBackground.Color = bgColor;
        plt.DataBackground.Color = bgColor;
        plt.Axes.Color(textColor);
        plt.Grid.MajorLineColor = gridColor;

        if (series is null || !series.IsSupported || series.Points.Count <= 1)
        {
            IntradayPlot.Refresh();
            return;
        }

        // Preserve real timestamps AND insert NaN gaps across lunch breaks (> 20 minutes gap)
        var xs = new List<double>(series.Points.Count + 4);
        var ys = new List<double>(series.Points.Count + 4);

        for (var i = 0; i < series.Points.Count; i++)
        {
            var pt = series.Points[i];
            var chinaDt = ChinaTimeHelper.ToChinaTime(pt.Timestamp).DateTime;

            if (i > 0)
            {
                var prevDt = ChinaTimeHelper.ToChinaTime(series.Points[i - 1].Timestamp).DateTime;
                if (chinaDt - prevDt > TimeSpan.FromMinutes(20))
                {
                    xs.Add(prevDt.AddMinutes(1).ToOADate());
                    ys.Add(double.NaN);
                }
            }

            xs.Add(chinaDt.ToOADate());
            ys.Add((double)pt.Price);
        }

        var lastPrice = series.Points[^1].Price;
        var refPrice = series.PreviousClose ?? series.Points[0].Price;
        var isUp = lastPrice >= refPrice;

        var lineHex = _themeManager.CurrentColorScheme == ColorScheme.ChinaRedUpGreenDown
            ? (isUp ? (isDark ? "#FB7185" : "#DC2626") : (isDark ? "#34D399" : "#059669"))
            : (isUp ? (isDark ? "#34D399" : "#059669") : (isDark ? "#FB7185" : "#DC2626"));

        var scatter = plt.Add.ScatterLine(xs.ToArray(), ys.ToArray());
        scatter.Color = ScottPlot.Color.FromHex(lineHex);
        scatter.LineWidth = 1.8f;

        if (series.PreviousClose.HasValue)
        {
            var hline = plt.Add.HorizontalLine((double)series.PreviousClose.Value);
            hline.Color = isDark ? ScottPlot.Color.FromHex("#64748B") : ScottPlot.Color.FromHex("#94A3B8");
            hline.LinePattern = LinePattern.Dashed;
            hline.LineWidth = 1.1f;
        }

        plt.Axes.AutoScale();
        plt.Layout.Frameless(false);

        IntradayPlot.Refresh();
    }

    private void RenderKlineChart(KlineSeries? series, decimal? anchorReferencePrice)
    {
        var plt = IntradayPlot.Plot;
        plt.Clear();
        // CRITICAL: Replace DateTimeXAxis (installed by DateTimeTicksBottom in Intraday mode) back to numeric BottomAxis
        // BEFORE assigning NumericManual tick generator, otherwise ScottPlot throws ArgumentException.
        plt.Axes.NumericTicksBottom();

        var isDark = _themeManager.CurrentTheme == MarketWatch.Core.Models.ThemeMode.Dark;
        var bgColor = isDark ? ScottPlot.Color.FromHex("#161B22") : ScottPlot.Color.FromHex("#FFFFFF");
        var gridColor = isDark ? ScottPlot.Color.FromHex("#263142") : ScottPlot.Color.FromHex("#E2E8F0");
        var textColor = isDark ? ScottPlot.Color.FromHex("#94A3B8") : ScottPlot.Color.FromHex("#475569");

        plt.FigureBackground.Color = bgColor;
        plt.DataBackground.Color = bgColor;
        plt.Axes.Color(textColor);
        plt.Grid.MajorLineColor = gridColor;

        if (series is null || !series.IsSupported || series.Bars.Count == 0)
        {
            plt.Axes.Bottom.TickGenerator = new ScottPlot.TickGenerators.NumericManual();
            IntradayPlot.Refresh();
            return;
        }

        var allBars = series.Bars;
        var displayCount = Math.Min(60, allBars.Count);
        var startIdx = allBars.Count - displayCount;

        var ohlcs = new List<OHLC>(displayCount);
        for (var i = 0; i < displayCount; i++)
        {
            var b = allBars[startIdx + i];
            ohlcs.Add(new OHLC(
                (double)b.Open,
                (double)b.High,
                (double)b.Low,
                (double)b.Close,
                b.Date.ToDateTime(TimeOnly.MinValue),
                TimeSpan.FromDays(1)));
        }

        var candles = plt.Add.Candlestick(ohlcs);
        candles.Sequential = true;

        var redHex = isDark ? "#FB7185" : "#DC2626";
        var greenHex = isDark ? "#34D399" : "#059669";
        if (_themeManager.CurrentColorScheme == ColorScheme.ChinaRedUpGreenDown)
        {
            candles.RisingColor = ScottPlot.Color.FromHex(redHex);
            candles.FallingColor = ScottPlot.Color.FromHex(greenHex);
        }
        else
        {
            candles.RisingColor = ScottPlot.Color.FromHex(greenHex);
            candles.FallingColor = ScottPlot.Color.FromHex(redHex);
        }

        // Optional dashed swing anchor line if user configured AnchorPrice / AnchorNav within reasonable visual range
        if (anchorReferencePrice is > 0m)
        {
            var anchorLine = plt.Add.HorizontalLine((double)anchorReferencePrice.Value);
            anchorLine.Color = isDark ? ScottPlot.Color.FromHex("#F59E0B") : ScottPlot.Color.FromHex("#D97706");
            anchorLine.LinePattern = LinePattern.Dashed;
            anchorLine.LineWidth = 1.1f;
        }

        // Overlay smooth MA5 / MA10 / MA20 moving averages pre-warmed using full fetched history
        AddMovingAverageLine(plt, allBars, startIdx, displayCount, 5, isDark ? "#F59E0B" : "#D97706");
        AddMovingAverageLine(plt, allBars, startIdx, displayCount, 10, isDark ? "#38BDF8" : "#0284C7");
        AddMovingAverageLine(plt, allBars, startIdx, displayCount, 20, isDark ? "#A78BFA" : "#7C3AED");

        // Manual sequential date labels (no weekend/holiday gaps)
        var manualTicks = new ScottPlot.TickGenerators.NumericManual();
        var dateFormat = series.Period switch
        {
            ChartPeriod.Daily => "MM-dd",
            ChartPeriod.Yearly => "yyyy",
            _ => "yy-MM"
        };
        var tickCount = Math.Min(series.Period == ChartPeriod.Yearly ? 8 : 6, displayCount);
        if (tickCount == 1)
        {
            manualTicks.AddMajor(0, allBars[startIdx].Date.ToString(dateFormat));
        }
        else
        {
            var step = Math.Max(1, (displayCount - 1) / (tickCount - 1));
            var lastTickIdx = -1;
            for (var idx = 0; idx < displayCount; idx += step)
            {
                manualTicks.AddMajor(idx, allBars[startIdx + idx].Date.ToString(dateFormat));
                lastTickIdx = idx;
            }
            if (displayCount - 1 - lastTickIdx >= Math.Max(2, step / 2))
            {
                manualTicks.AddMajor(displayCount - 1, allBars[^1].Date.ToString(dateFormat));
            }
        }
        plt.Axes.Bottom.TickGenerator = manualTicks;

        plt.Axes.AutoScale();
        plt.Axes.SetLimitsX(-0.8, displayCount - 0.2);
        plt.Layout.Frameless(false);

        IntradayPlot.Refresh();
    }

    private static void AddMovingAverageLine(
        Plot plt,
        IReadOnlyList<KlineBar> allBars,
        int startIdx,
        int displayCount,
        int period,
        string hexColor)
    {
        var xs = new List<double>(displayCount);
        var ys = new List<double>(displayCount);
        for (var i = 0; i < displayCount; i++)
        {
            var absIdx = startIdx + i;
            if (absIdx + 1 < period)
                continue;
            decimal sum = 0m;
            for (var k = absIdx - period + 1; k <= absIdx; k++)
            {
                sum += allBars[k].Close;
            }
            xs.Add(i);
            ys.Add((double)(sum / period));
        }

        if (xs.Count < 2)
            return;

        var ma = plt.Add.ScatterLine(xs.ToArray(), ys.ToArray());
        ma.Color = ScottPlot.Color.FromHex(hexColor);
        ma.LineWidth = 1.15f;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _coordinator.Settings.MinimizeToTray)
        {
            Hide();
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!AllowTrueClose && _coordinator.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        if (WindowState == WindowState.Normal)
        {
            var w = ActualWidth;
            var h = ActualHeight;
            LastClosingSaveTask = _coordinator.UpdateSettingsAsync(s =>
            {
                s.WindowWidth = w;
                s.WindowHeight = h;
            });
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.IntradayChart.ChartDataChanged -= OnChartDataChanged;
        _vm.ColumnSortClearRequested -= OnColumnSortClearRequested;
        _themeManager.ThemeOrColorsChanged -= OnThemeChanged;
        base.OnClosed(e);
    }

    public void RestoreAndFocus()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
    }
}
