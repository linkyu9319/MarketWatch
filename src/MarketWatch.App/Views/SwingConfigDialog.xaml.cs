using System.Globalization;
using System.Windows;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.Views;

public partial class SwingConfigDialog : Window
{
    private readonly bool _isActiveFundMode;
    private readonly Quote? _latestQuote;
    private readonly ActiveFundConfig? _activeFund;
    private readonly ActiveFundEstimateResult? _latestFundEstimate;
    private readonly decimal? _originalLastConfirmedNav;
    private readonly Func<DateOnly> _todayChinaDateProvider;

    public decimal? ResultAnchorPrice { get; private set; }
    public decimal? ResultBuyThresholdPercent { get; private set; }
    public decimal? ResultSellThresholdPercent { get; private set; }
    public DateOnly? ResultLastAddPositionDate { get; private set; }
    public decimal? ResultLastConfirmedNav { get; private set; }
    public decimal? ResultPositionFactor { get; private set; }
    public bool DidLastConfirmedNavChange { get; private set; }

    public SwingConfigDialog(Instrument instrument, Quote? latestQuote, Func<DateOnly>? todayChinaDateProvider = null)
    {
        InitializeComponent();
        _isActiveFundMode = false;
        _latestQuote = latestQuote;
        _todayChinaDateProvider = todayChinaDateProvider ?? (() => ChinaTimeHelper.GetChinaDate(DateTimeOffset.UtcNow));

        TargetText.Text = $"{instrument.Name} ({instrument.DisplayCode})";
        if (latestQuote?.HasPrice == true)
        {
            var p = latestQuote.LastPrice!.Value;
            var priceText = p < 10m ? p.ToString("0.0000").TrimEnd('0').TrimEnd('.') : p.ToString("N2");
            CurrentPriceHintText.Text = $"当前最新价：{priceText}";
            UseCurrentPriceBtn.IsEnabled = true;
        }
        else
        {
            CurrentPriceHintText.Text = "当前暂无最新价";
            UseCurrentPriceBtn.IsEnabled = false;
        }

        AnchorPriceBox.Text = instrument.AnchorPrice?.ToString("0.####", CultureInfo.InvariantCulture) ?? "";
        BuyThresholdBox.Text = instrument.BuyThresholdPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
        SellThresholdBox.Text = instrument.SellThresholdPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
        LastAddDateBox.Text = instrument.LastAddPositionDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

        UpdatePreview();
    }

    public SwingConfigDialog(ActiveFundConfig fund, ActiveFundEstimateResult? latestEstimate, Func<DateOnly>? todayChinaDateProvider = null)
    {
        InitializeComponent();
        _isActiveFundMode = true;
        _activeFund = fund;
        _latestFundEstimate = latestEstimate;
        _originalLastConfirmedNav = fund.LastConfirmedNav;
        _todayChinaDateProvider = todayChinaDateProvider ?? (() => ChinaTimeHelper.GetChinaDate(DateTimeOffset.UtcNow));

        Title = "主动基金波段锚点与 7 天持有期";
        AnchorLabelText.Text = "上次买卖基准净值（留空则按当日预估/官方涨跌幅比对阈值）";
        UseCurrentPriceBtn.Content = "填入当前净值";
        ActiveFundExtrasGrid.Visibility = Visibility.Visible;

        var codeTag = string.IsNullOrWhiteSpace(fund.FundCode) ? "主动估值" : fund.FundCode;
        TargetText.Text = $"{fund.Name} ({codeTag})";

        var hintParts = new List<string>();
        var currentNav = latestEstimate?.EffectiveNav ?? fund.LastConfirmedNav;
        if (latestEstimate?.IsOfficialNavConfirmedForLatestQuoteDay == true && latestEstimate.OfficialConfirmedNav.HasValue)
        {
            var dt = latestEstimate.OfficialConfirmedNavDate.HasValue ? $" ({latestEstimate.OfficialConfirmedNavDate.Value:MM-dd})" : "";
            hintParts.Add($"官方净值：{latestEstimate.OfficialConfirmedNav.Value:0.0000}{dt}");
        }
        else if (latestEstimate?.EstimatedNav.HasValue == true)
        {
            hintParts.Add($"当前估净：{latestEstimate.EstimatedNav.Value:0.0000}");
        }
        else if (fund.LastConfirmedNav.HasValue)
        {
            var dt = fund.LastConfirmedNavDate.HasValue ? $" ({fund.LastConfirmedNavDate.Value:MM-dd})" : "";
            hintParts.Add($"最新确认净值：{fund.LastConfirmedNav.Value:0.0000}{dt}");
        }

        if (latestEstimate?.EffectiveDisplayChangePercent.HasValue == true)
        {
            var pct = latestEstimate.EffectiveDisplayChangePercent.Value;
            var label = latestEstimate.IsOfficialNavConfirmedForLatestQuoteDay ? "官方日涨跌" : "盘中推算";
            hintParts.Add($"{label}：{(pct > 0m ? "+" : "")}{pct:0.00}%");
        }

        CurrentPriceHintText.Text = hintParts.Count > 0 ? string.Join(" · ", hintParts) : "暂未获取到最新净值或估值";
        UseCurrentPriceBtn.IsEnabled = currentNav is > 0m;

        AnchorPriceBox.Text = fund.AnchorNav?.ToString("0.####", CultureInfo.InvariantCulture) ?? "";
        LastConfirmedNavBox.Text = fund.LastConfirmedNav?.ToString("0.####", CultureInfo.InvariantCulture) ?? "";
        PositionFactorBox.Text = fund.PositionFactor.ToString("0.####", CultureInfo.InvariantCulture);
        BuyThresholdBox.Text = fund.BuyThresholdPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
        SellThresholdBox.Text = fund.SellThresholdPercent?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
        LastAddDateBox.Text = fund.LastAddPositionDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

        UpdatePreview();
    }

    private void OnInputChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdatePreview();

    private void OnUseCurrentPriceClick(object sender, RoutedEventArgs e)
    {
        if (_isActiveFundMode)
        {
            var nav = _latestFundEstimate?.EffectiveNav ?? _activeFund?.LastConfirmedNav;
            if (nav is > 0m)
            {
                AnchorPriceBox.Text = nav.Value.ToString("0.####", CultureInfo.InvariantCulture);
            }
            return;
        }

        if (_latestQuote?.HasPrice == true)
        {
            AnchorPriceBox.Text = _latestQuote.LastPrice!.Value.ToString("0.####", CultureInfo.InvariantCulture);
        }
    }

    private void OnSetTodayClick(object sender, RoutedEventArgs e)
    {
        LastAddDateBox.Text = _todayChinaDateProvider().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private void OnClearDateClick(object sender, RoutedEventArgs e)
    {
        LastAddDateBox.Text = "";
    }

    private void OnResetAllClick(object sender, RoutedEventArgs e)
    {
        AnchorPriceBox.Text = "";
        BuyThresholdBox.Text = "";
        SellThresholdBox.Text = "";
        LastAddDateBox.Text = "";
    }

    private void UpdatePreview()
    {
        var lines = new List<string>();
        var today = _todayChinaDateProvider();

        TryParseOptionalDecimal(AnchorPriceBox.Text, out var anchor);
        TryParseOptionalDecimal(BuyThresholdBox.Text, out var buyTh);
        TryParseOptionalDecimal(SellThresholdBox.Text, out var sellTh);

        if (_isActiveFundMode)
        {
            TryParseOptionalDecimal(LastConfirmedNavBox.Text, out var navInput);
            decimal? effectiveNav = null;
            if (_latestFundEstimate?.IsOfficialNavConfirmedForLatestQuoteDay == true && navInput == _originalLastConfirmedNav && navInput is > 0m)
            {
                effectiveNav = navInput;
            }
            else if (navInput is > 0m && _latestFundEstimate?.EstimatedChangePercent.HasValue == true)
            {
                effectiveNav = Math.Round(navInput.Value * (1m + _latestFundEstimate.EstimatedChangePercent.Value / 100m), 4, MidpointRounding.AwayFromZero);
            }
            else
            {
                effectiveNav = _latestFundEstimate?.EffectiveNav ?? navInput;
            }

            if (anchor is > 0m)
            {
                var eval = FundSwingCalculator.EvaluatePriceSwing(effectiveNav, anchor, buyTh, sellTh);
                if (!string.IsNullOrWhiteSpace(eval.TooltipDetail))
                    lines.Add(eval.TooltipDetail);
            }
            else if ((buyTh.HasValue || sellTh.HasValue) && _latestFundEstimate?.EffectiveDisplayChangePercent.HasValue == true)
            {
                var pct = _latestFundEstimate.EffectiveDisplayChangePercent.Value;
                var sign = pct > 0m ? "+" : "";
                lines.Add($"未填锚点净值：将按当日涨跌幅 {sign}{pct:0.00}% 比对买入/卖出阈值。");
            }
        }
        else if (anchor is > 0m)
        {
            var eval = FundSwingCalculator.EvaluatePriceSwing(_latestQuote?.LastPrice, anchor, buyTh, sellTh);
            if (!string.IsNullOrWhiteSpace(eval.TooltipDetail))
                lines.Add(eval.TooltipDetail);
        }

        if (TryParseOptionalDate(LastAddDateBox.Text, out var addDate) && addDate.HasValue)
        {
            var fee = FundSwingCalculator.EvaluateSevenDayFeeFree(addDate, today);
            if (fee is not null)
                lines.Add(fee.DetailText);
        }

        PreviewText.Text = lines.Count > 0
            ? string.Join("\n", lines)
            : "设置基准点位/净值与买卖阈值后，主界面与悬浮小窗将实时展示「距锚点累计涨跌幅」并在触线时高亮提醒。";
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;

        if (!TryParseOptionalDecimal(AnchorPriceBox.Text, out var anchor) || (anchor.HasValue && anchor.Value <= 0m))
        {
            ShowError("基准点位/净值必须为大于 0 的数字（或留空）。");
            return;
        }

        decimal? confirmedNav = null;
        decimal? positionFactor = null;
        if (_isActiveFundMode)
        {
            if (!TryParseOptionalDecimal(LastConfirmedNavBox.Text, out confirmedNav) || (confirmedNav.HasValue && confirmedNav.Value <= 0m))
            {
                ShowError("最新确认净值必须为大于 0 的数字（或留空）。");
                return;
            }
            if (!TryParseOptionalDecimal(PositionFactorBox.Text, out positionFactor) || !positionFactor.HasValue || positionFactor.Value < 0.10m || positionFactor.Value > 1.50m)
            {
                ShowError("股票仓位系数需在 0.10 ~ 1.50 之间（如 0.9491 或默认 0.92）。");
                return;
            }
        }

        if (!TryParseOptionalDecimal(BuyThresholdBox.Text, out var buyTh))
        {
            ShowError("目标买入阈值格式不正确，例如输入 -3.5。");
            return;
        }
        if (!TryParseOptionalDecimal(SellThresholdBox.Text, out var sellTh))
        {
            ShowError("目标卖出阈值格式不正确，例如输入 6.0。");
            return;
        }
        if (buyTh.HasValue && sellTh.HasValue && buyTh.Value >= sellTh.Value)
        {
            ShowError("目标买入阈值必须小于目标卖出阈值（例如买入 -3.5，卖出 6.0）。");
            return;
        }
        if (!TryParseOptionalDate(LastAddDateBox.Text, out var addDate))
        {
            ShowError("最近加仓日期格式需为 yyyy-MM-dd（例如 2026-12-01），或留空。");
            return;
        }

        ResultAnchorPrice = anchor;
        ResultBuyThresholdPercent = buyTh;
        ResultSellThresholdPercent = sellTh;
        ResultLastAddPositionDate = addDate;
        if (_isActiveFundMode)
        {
            ResultLastConfirmedNav = confirmedNav;
            ResultPositionFactor = positionFactor;
            DidLastConfirmedNavChange = confirmedNav != _originalLastConfirmedNav;
        }

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static bool TryParseOptionalDecimal(string? text, out decimal? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (decimal.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    private static bool TryParseOptionalDate(string? text, out DateOnly? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        if (DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }
}
