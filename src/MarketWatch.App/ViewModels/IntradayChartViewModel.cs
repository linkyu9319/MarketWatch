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
    private int _loadGeneration;

    [ObservableProperty] private Instrument? _currentInstrument;
    [ObservableProperty] private ActiveFundConfig? _currentActiveFund;
    [ObservableProperty] private bool _isWatchlistMode = true;
    [ObservableProperty] private ChartPeriod _selectedPeriod = ChartPeriod.Intraday;
    [ObservableProperty] private bool _isIntradaySelected = true;
    [ObservableProperty] private bool _isDailyKlineSelected;
    [ObservableProperty] private bool _isWeeklyKlineSelected;
    [ObservableProperty] private bool _isMonthlyKlineSelected;
    [ObservableProperty] private bool _isYearlyKlineSelected;
    [ObservableProperty] private string _title = "点击自选标的查看走势图";
    [ObservableProperty] private string _subtitle = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _hasChartData;
    [ObservableProperty] private string _emptyOrNoticeText = "在自选列表中单击任意标的以加载当日分时或日K/周K/月K/年K走势。";

    public IntradaySeries? CurrentSeries { get; private set; }
    public KlineSeries? CurrentKlineSeries { get; private set; }
    public decimal? AnchorReferencePrice =>
        CurrentActiveFund is not null ? CurrentActiveFund.AnchorNav : CurrentInstrument?.AnchorPrice;
    public bool IsFourDecimalPriceMode => CurrentActiveFund is not null;

    public bool HasLoadedCurrentPeriod =>
        CurrentActiveFund is not null
            ? CurrentKlineSeries is not null
            : (SelectedPeriod == ChartPeriod.Intraday ? CurrentSeries is not null : CurrentKlineSeries is not null);

    public event Action<IntradaySeries?>? SeriesChanged;
    public event Action? ChartDataChanged;

    public IntradayChartViewModel(AppStateCoordinator coordinator)
    {
        _coordinator = coordinator;
    }

    public void Clear()
    {
        Interlocked.Increment(ref _loadGeneration);
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        CurrentInstrument = null;
        CurrentActiveFund = null;
        IsWatchlistMode = true;
        CurrentSeries = null;
        CurrentKlineSeries = null;
        IsLoading = false;
        HasChartData = false;
        Title = "点击自选标的查看走势图";
        Subtitle = "";
        EmptyOrNoticeText = "在自选列表中单击任意标的以加载当日分时或日K/周K/月K/年K走势。";
        SeriesChanged?.Invoke(null);
        ChartDataChanged?.Invoke();
    }

    public async Task LoadForInstrumentAsync(Instrument? instrument)
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        CurrentActiveFund = null;
        IsWatchlistMode = true;
        CurrentInstrument = instrument;

        if (instrument is null)
        {
            Title = $"{GetPeriodLabel(SelectedPeriod, isFund: false)}走势";
            Subtitle = "";
            IsLoading = false;
            HasChartData = false;
            EmptyOrNoticeText = "请选择一只自选标的。";
            CurrentSeries = null;
            CurrentKlineSeries = null;
            SeriesChanged?.Invoke(null);
            ChartDataChanged?.Invoke();
            return;
        }

        var period = SelectedPeriod;
        var periodLabel = GetPeriodLabel(period, isFund: false);
        Title = $"{instrument.Name} ({instrument.DisplayCode}) {periodLabel}";
        Subtitle = period == ChartPeriod.Intraday ? "正在获取真实分钟数据..." : $"正在获取{periodLabel}数据...";
        IsLoading = true;

        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        try
        {
            if (period == ChartPeriod.Intraday)
            {
                await LoadIntradayCoreAsync(instrument, generation, ct);
            }
            else
            {
                await LoadKlineCoreAsync(instrument, period, generation, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Ignored when switching instruments or chart periods rapidly
        }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _loadGeneration))
                return;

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
            if (generation == Volatile.Read(ref _loadGeneration))
            {
                IsLoading = false;
            }
        }
    }

    public async Task LoadForActiveFundAsync(ActiveFundConfig? fund, bool forceRefresh = false)
    {
        var generation = Interlocked.Increment(ref _loadGeneration);
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        CurrentInstrument = null;
        CurrentActiveFund = fund?.Clone();
        IsWatchlistMode = false;

        if (CurrentActiveFund is null)
        {
            Title = "基金净值 K 线";
            Subtitle = "";
            IsLoading = false;
            HasChartData = false;
            EmptyOrNoticeText = "请选择一只基金。";
            CurrentSeries = null;
            CurrentKlineSeries = null;
            ChartDataChanged?.Invoke();
            return;
        }

        if (SelectedPeriod == ChartPeriod.Intraday)
        {
            SetPeriodFlags(ChartPeriod.Daily);
        }

        var period = SelectedPeriod;
        var periodLabel = GetPeriodLabel(period, isFund: true);
        var codeTag = string.IsNullOrWhiteSpace(CurrentActiveFund.FundCode) ? "主动估值" : CurrentActiveFund.FundCode;
        Title = $"{CurrentActiveFund.Name} ({codeTag}) {periodLabel}";
        Subtitle = "正在获取官方历史净值并合成 K 线...";
        IsLoading = true;

        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        try
        {
            var series = await _coordinator.GetActiveFundNavKlineAsync(CurrentActiveFund, period, count: 80, forceRefresh: forceRefresh, ct);
            if (ct.IsCancellationRequested || generation != Volatile.Read(ref _loadGeneration))
                return;

            CurrentSeries = null;
            CurrentKlineSeries = series;
            ApplyKlineSeriesDisplay(series, isFund: true);
        }
        catch (OperationCanceledException)
        {
            // Ignored when switching funds or periods rapidly
        }
        catch (Exception ex)
        {
            if (generation != Volatile.Read(ref _loadGeneration))
                return;

            HasChartData = false;
            Subtitle = "加载失败";
            EmptyOrNoticeText = $"历史净值拉取失败：{ex.Message}";
            CurrentSeries = null;
            CurrentKlineSeries = null;
            ChartDataChanged?.Invoke();
        }
        finally
        {
            if (generation == Volatile.Read(ref _loadGeneration))
            {
                IsLoading = false;
            }
        }
    }

    private async Task LoadIntradayCoreAsync(Instrument instrument, int generation, CancellationToken ct)
    {
        var series = await _coordinator.GetIntradayAsync(instrument, ct);
        if (ct.IsCancellationRequested || generation != Volatile.Read(ref _loadGeneration))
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
            var singleDate = series.Points.Count == 1
                ? ChinaTimeHelper.GetChinaDate(series.Points[0].Timestamp)
                : series.TradingDate;
            var dateText = singleDate.HasValue ? $"{singleDate.Value:yyyy-MM-dd}" : "当日";
            Subtitle = $"{dateText} · 来源：{sourceLabel} · 昨收：{FormatPrice(series.PreviousClose, fourDecimals: false)}";
            EmptyOrNoticeText = series.StatusMessage ?? "当前尚未开盘或暂无足够分时点位。";
        }
        else
        {
            HasChartData = true;
            var firstPt = ChinaTimeHelper.ToChinaTime(series.Points[0].Timestamp);
            var lastPt = ChinaTimeHelper.ToChinaTime(series.Points[^1].Timestamp);
            var firstDate = DateOnly.FromDateTime(firstPt.DateTime);
            var lastDate = DateOnly.FromDateTime(lastPt.DateTime);
            var timeSpanText = firstDate == lastDate
                ? $"{firstDate:yyyy-MM-dd} · {firstPt:HH:mm}~{lastPt:HH:mm}"
                : $"{firstPt:MM-dd HH:mm} ~ {lastPt:MM-dd HH:mm}";
            var minP = series.Points.Min(p => p.Price);
            var maxP = series.Points.Max(p => p.Price);
            Subtitle = $"{timeSpanText} ({series.Points.Count}点) · 昨收 {FormatPrice(series.PreviousClose, false)} · 高 {FormatPrice(maxP, false)} / 低 {FormatPrice(minP, false)} · 来源：{sourceLabel}";
            EmptyOrNoticeText = "";
        }

        SeriesChanged?.Invoke(series);
        ChartDataChanged?.Invoke();
    }

    private async Task LoadKlineCoreAsync(Instrument instrument, ChartPeriod period, int generation, CancellationToken ct)
    {
        var series = await _coordinator.GetKlineAsync(instrument, period, count: 80, ct);
        if (ct.IsCancellationRequested || generation != Volatile.Read(ref _loadGeneration))
            return;

        CurrentSeries = null;
        CurrentKlineSeries = series;
        ApplyKlineSeriesDisplay(series, isFund: false);
    }

    private void ApplyKlineSeriesDisplay(KlineSeries series, bool isFund)
    {
        var sourceLabel = FormatSourceLabel(series.Source);

        if (!series.IsSupported || series.Bars.Count == 0)
        {
            HasChartData = false;
            Subtitle = $"数据源：{sourceLabel}";
            EmptyOrNoticeText = series.StatusMessage ?? $"当前数据源暂未返回该标的的{GetPeriodLabel(series.Period, isFund)}数据。";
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
                maParts.Add($"MA5 {FormatPrice(bars.TakeLast(5).Average(b => b.Close), isFund)}");
            if (bars.Count >= 10)
                maParts.Add($"MA10 {FormatPrice(bars.TakeLast(10).Average(b => b.Close), isFund)}");
            if (bars.Count >= 20)
                maParts.Add($"MA20 {FormatPrice(bars.TakeLast(20).Average(b => b.Close), isFund)}");
            var maText = maParts.Count > 0 ? $" · {string.Join(" ", maParts)}" : "";
            var basisNote = isFund ? " · 官方净值合成" : "";

            Subtitle = $"{last.Date:yyyy-MM-dd} · 开 {FormatPrice(last.Open, isFund)} 高 {FormatPrice(last.High, isFund)} 低 {FormatPrice(last.Low, isFund)} 收 {FormatPrice(last.Close, isFund)} ({sign}{chgPct:0.00}%){maText}{basisNote} · 来源：{sourceLabel}";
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
            "YEARLY" or "YEAR" or "Y" => ChartPeriod.Yearly,
            _ => CurrentActiveFund is not null ? ChartPeriod.Daily : ChartPeriod.Intraday
        };

        if (SelectedPeriod == next && HasLoadedCurrentPeriod)
            return;

        SetPeriodFlags(next);

        if (CurrentActiveFund is not null)
        {
            await LoadForActiveFundAsync(CurrentActiveFund, forceRefresh: false);
        }
        else if (CurrentInstrument is not null)
        {
            await LoadForInstrumentAsync(CurrentInstrument);
        }
    }

    [RelayCommand]
    private async Task RefreshIntradayAsync()
    {
        if (CurrentActiveFund is not null)
        {
            await LoadForActiveFundAsync(CurrentActiveFund, forceRefresh: true);
        }
        else if (CurrentInstrument is not null)
        {
            await LoadForInstrumentAsync(CurrentInstrument);
        }
    }

    private void SetPeriodFlags(ChartPeriod next)
    {
        SelectedPeriod = next;
        IsIntradaySelected = next == ChartPeriod.Intraday;
        IsDailyKlineSelected = next == ChartPeriod.Daily;
        IsWeeklyKlineSelected = next == ChartPeriod.Weekly;
        IsMonthlyKlineSelected = next == ChartPeriod.Monthly;
        IsYearlyKlineSelected = next == ChartPeriod.Yearly;
    }

    private static string GetPeriodLabel(ChartPeriod period, bool isFund) => (period, isFund) switch
    {
        (ChartPeriod.Daily, true) => "净值日K",
        (ChartPeriod.Weekly, true) => "净值周K",
        (ChartPeriod.Monthly, true) => "净值月K",
        (ChartPeriod.Yearly, true) => "净值年K",
        (ChartPeriod.Daily, false) => "日K线",
        (ChartPeriod.Weekly, false) => "周K线",
        (ChartPeriod.Monthly, false) => "月K线",
        (ChartPeriod.Yearly, false) => "年K线",
        _ => "分时图"
    };

    private static string FormatSourceLabel(string source) =>
        source.Replace("Tencent", "腾讯财经").Replace("Eastmoney", "东方财富");

    private static string FormatPrice(decimal? value, bool fourDecimals)
    {
        if (!value.HasValue)
            return "--";
        if (fourDecimals)
            return value.Value.ToString("0.0000");
        return value.Value < 10m ? value.Value.ToString("0.000") : value.Value.ToString("N2");
    }
}
