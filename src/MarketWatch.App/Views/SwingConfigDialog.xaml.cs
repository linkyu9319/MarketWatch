using System.Globalization;
using System.Windows;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.Views;

public partial class SwingConfigDialog : Window
{
    private readonly Instrument _instrument;
    private readonly Quote? _latestQuote;

    public decimal? ResultAnchorPrice { get; private set; }
    public decimal? ResultBuyThresholdPercent { get; private set; }
    public decimal? ResultSellThresholdPercent { get; private set; }
    public DateOnly? ResultLastAddPositionDate { get; private set; }

    public SwingConfigDialog(Instrument instrument, Quote? latestQuote)
    {
        InitializeComponent();
        _instrument = instrument;
        _latestQuote = latestQuote;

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

    private void OnInputChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => UpdatePreview();

    private void OnUseCurrentPriceClick(object sender, RoutedEventArgs e)
    {
        if (_latestQuote?.HasPrice == true)
        {
            AnchorPriceBox.Text = _latestQuote.LastPrice!.Value.ToString("0.####", CultureInfo.InvariantCulture);
        }
    }

    private void OnSetTodayClick(object sender, RoutedEventArgs e)
    {
        LastAddDateBox.Text = ChinaTimeHelper.GetChinaDate(DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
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
        var today = ChinaTimeHelper.GetChinaDate(DateTimeOffset.UtcNow);

        if (TryParseOptionalDecimal(AnchorPriceBox.Text, out var anchor) && anchor.HasValue && anchor.Value > 0m)
        {
            TryParseOptionalDecimal(BuyThresholdBox.Text, out var buyTh);
            TryParseOptionalDecimal(SellThresholdBox.Text, out var sellTh);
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
            : "设置基准点位与买卖阈值后，主界面与悬浮小窗将实时展示「距锚点累计涨跌幅」并在触线时高亮提醒。";
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;

        if (!TryParseOptionalDecimal(AnchorPriceBox.Text, out var anchor) || (anchor.HasValue && anchor.Value <= 0m))
        {
            ShowError("基准点位/净值必须为大于 0 的数字（或留空）。");
            return;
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
