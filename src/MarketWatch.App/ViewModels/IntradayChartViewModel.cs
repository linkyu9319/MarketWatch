using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarketWatch.App.Services;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.ViewModels;

public sealed partial class IntradayChartViewModel : ObservableObject
{
    private readonly AppStateCoordinator _coordinator;
    private CancellationTokenSource? _loadCts;

    [ObservableProperty] private Instrument? _currentInstrument;
    [ObservableProperty] private ChartPeriod _selectedPeriod = ChartPeriod.Intraday;
    [ObservableProperty] private bool _isIntradaySelected = true;
    [ObservableProperty] private bool _isDailyKlineSelected;
    [ObservableProperty] private bool _isWeeklyKlineSelected;
    [ObservableProperty] private bool _isMonthlyKlineSelected;
    [ObservableProperty] private string _title = "点击自选标的查看走势图";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasChartData;
    [ObservableProperty] private string _emptyOrNoticeText = "在自选列表中单击任意标的以加载当日分时或日K/周K/月K走势。";

    public IntradaySeries? CurrentSeries { get; private set; }
    public KlineSeries? CurrentKlineSeries { get; private set; }
    public bool HasLoadedCurrentPeriod =>
        SelectedPeriod == ChartPeriod.Intraday ? CurrentSeries is not null : CurrentKlineSeries is not null;

    public event Action<IntradaySeries?>? SeriesChanged;
    public event Action? ChartDataChanged;

    public IntradayChartViewModel(AppStateCoordinator coordinator)
    {
        _coordinator = coordinator;
    }

    public void Clear()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        CurrentInstrument = null;
        CurrentSeries = null;
        CurrentKlineSeries = null;
        IsLoading = false;
        HasChartData = false;
        Title = "点击自选标的查看走势图";
        Subtitle = "";
        EmptyOrNoticeText = "在自选列表中单击任意标的以加载当日分时或日K/周K/月K走势。";
        SeriesChanged?.Invoke(null);
        ChartDataChanged?.Invoke();
    }

    public async Task LoadForInstrumentAsync(Instrument? instrument)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        CurrentInstrument = instrument;
        if (instrument is null)
        {
            Title = $"{GetPeriodLabel(SelectedPeriod)}走势";
            Subtitle = "";
            HasChartData = false;
            EmptyOrNoticeText = "请选择一只自选标的。";
            CurrentSeries = null;
            CurrentKlineSeries = null;
            SeriesChanged?.Invoke(null);
            ChartDataChanged?.Invoke();
            return;
        }

        var period = SelectedPeriod;
        var periodLabel = GetPeriodLabel(period);
        Title = $"{instrument.Name} ({instrument.DisplayCode}) {periodLabel}";
        Subtitle = period == ChartPeriod.Intraday ? "正在获取真实分钟数据..." : $"正在获取{periodLabel}数据...";
        IsLoading = true;

        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        try
        {
            if (period == ChartPeriod.Intraday)
            {
                await LoadIntradayCoreAsync(instrument, ct);
            }
            else
            {
                await LoadKlineCoreAsync(instrument, period, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignored when switching instruments or chart periods rapidly
        }
        catch (Exception ex)
        {
            HasChartData = false;
            Subtitle = "加载失败";
            EmptyOrNoticeText = $"{periodLabel}数据请求失败：{ex.Message}";
            CurrentSeries = null;
            CurrentKlineSeries = null;
            SeriesChanged?.Invoke(null);
            ChartDataChanged?.Invoke();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task LoadIntradayCoreAsync(Instrument instrument, CancellationToken ct)
    {
        var series = await _coordinator.GetIntradayAsync(instrument, ct);
        if (ct.IsCancellationRequested)
            return;

        CurrentSeries = series;
        CurrentKlineSeries = null;
        var sourceLabel = FormatSourceLabel(series.Source);

        if (!series.IsSupported)
        {
            HasChartData = false;
            Subtitle = $"数据源：{sourceLabel}";
            EmptyOrNoticeText = series.StatusMessage ?? "当前数据源不支持该标的的分时走势（不会虚构模拟曲线）。";
        }
        else if (series.Points.Count <= 1)
        {
            HasChartData = false;
            var dateText = series.TradingDate.HasValue ? $"{series.TradingDate.Value:yyyy-MM-dd}" : "当日";
            Subtitle = $"{dateText} · 来源：{sourceLabel} · 昨收：{FormatPrice(series.PreviousClose)}";
            EmptyOrNoticeText = series.StatusMessage ?? "当前尚未开盘或暂无足够分时点位。";
        }
        else
        {
            HasChartData = true;
            var firstPt = ChinaTimeHelper.ToChinaTime(series.Points[0].Timestamp);
            var lastPt = ChinaTimeHelper.ToChinaTime(series.Points[^1].Timestamp);
            var minP = series.Points.Min(p => p.Price);
            var maxP = series.Points.Max(p => p.Price);
            Subtitle = $"{series.TradingDate:yyyy-MM-dd} · {firstPt:HH:mm}~{lastPt:HH:mm} ({series.Points.Count}点) · 昨收 {FormatPrice(series.PreviousClose)} · 高 {FormatPrice(maxP)} / 低 {FormatPrice(minP)} · 来源：{sourceLabel}";
            EmptyOrNoticeText = "";
        }

        SeriesChanged?.Invoke(series);
        ChartDataChanged?.Invoke();
    }

    private async Task LoadKlineCoreAsync(Instrument instrument, ChartPeriod period, CancellationToken ct)
    {
        var series = await _coordinator.GetKlineAsync(instrument, period, count: 80, ct);
        if (ct.IsCancellationRequested)
            return;

        CurrentSeries = null;
        CurrentKlineSeries = series;
        var sourceLabel = FormatSourceLabel(series.Source);

        if (!series.IsSupported || series.Bars.Count == 0)
        {
            HasChartData = false;
            Subtitle = $"数据源：{sourceLabel}";
            EmptyOrNoticeText = series.StatusMessage ?? $"当前数据源暂未返回该标的的{GetPeriodLabel(period)}数据。";
        }
        else
        {
            HasChartData = true;
            var bars = series.Bars;
            var last = bars[^1];
            var prevClose = bars.Count >= 2 ? bars[^2].Close : last.Open;
            var chgPct = prevClose > 0m ? Math.Round((last.Close - prevClose) / prevClose * 100m, 2, MidpointRounding.AwayFromZero) : 0m;
            var sign = chgPct > 0m ? "+" : "";

            var maParts = new List<string>();
            if (bars.Count >= 5)
                maParts.Add($"MA5 {FormatPrice(bars.TakeLast(5).Average(b => b.Close))}");
            if (bars.Count >= 10)
                maParts.Add($"MA10 {FormatPrice(bars.TakeLast(10).Average(b => b.Close))}");
            if (bars.Count >= 20)
                maParts.Add($"MA20 {FormatPrice(bars.TakeLast(20).Average(b => b.Close))}");
            var maText = maParts.Count > 0 ? $" · {string.Join(" ", maParts)}" : "";

            Subtitle = $"{last.Date:yyyy-MM-dd} · 开 {FormatPrice(last.Open)} 高 {FormatPrice(last.High)} 低 {FormatPrice(last.Low)} 收 {FormatPrice(last.Close)} ({sign}{chgPct:0.00}%){maText} · 来源：{sourceLabel}";
            EmptyOrNoticeText = "";
        }

        ChartDataChanged?.Invoke();
    }

    [RelayCommand]
    private async Task SelectPeriodAsync(string? periodKey)
    {
        var next = periodKey?.Trim().ToUpperInvariant() switch
        {
            "DAILY" or "DAY" or "D" => ChartPeriod.Daily,
            "WEEKLY" or "WEEK" or "W" => ChartPeriod.Weekly,
            "MONTHLY" or "MONTH" or "M" => ChartPeriod.Monthly,
            _ => ChartPeriod.Intraday
        };

        if (SelectedPeriod == next && HasLoadedCurrentPeriod)
            return;

        SelectedPeriod = next;
        IsIntradaySelected = next == ChartPeriod.Intraday;
        IsDailyKlineSelected = next == ChartPeriod.Daily;
        IsWeeklyKlineSelected = next == ChartPeriod.Weekly;
        IsMonthlyKlineSelected = next == ChartPeriod.Monthly;

        if (CurrentInstrument is not null)
        {
            await LoadForInstrumentAsync(CurrentInstrument);
        }
    }

    [RelayCommand]
    private async Task RefreshIntradayAsync()
    {
        if (CurrentInstrument is not null)
        {
            await LoadForInstrumentAsync(CurrentInstrument);
        }
    }

    private static string GetPeriodLabel(ChartPeriod period) => period switch
    {
        ChartPeriod.Daily => "日K线",
        ChartPeriod.Weekly => "周K线",
        ChartPeriod.Monthly => "月K线",
        _ => "分时图"
    };

    private static string FormatSourceLabel(string source) =>
        source.Replace("Tencent", "腾讯财经").Replace("Eastmoney", "东方财富");

    private static string FormatPrice(decimal? value)
    {
        if (!value.HasValue)
            return "--";
        return value.Value < 10m ? value.Value.ToString("0.000") : value.Value.ToString("N2");
    }
}
