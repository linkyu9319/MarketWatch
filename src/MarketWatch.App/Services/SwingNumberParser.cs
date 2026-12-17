using System.Globalization;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.App.Services;

/// <summary>Use invariant decimals in the swing and alert editors to prevent ambiguous grouping.</summary>
internal static class SwingNumberParser
{
    // Preserve every decimal place when populating an editor or checking for user edits.
    public static string FormatForEdit(decimal? value) =>
        value?.ToString("0.############################", CultureInfo.InvariantCulture) ?? "";

    public static bool TryParseStrictDecimal(string? text, out decimal value) =>
        decimal.TryParse(text?.Trim(), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out value);

    public static bool TryParseAlertThreshold(AlertMetric metric, string? text, out decimal value) =>
        TryParseStrictDecimal(text, out value) && PriceAlertRule.IsValidThreshold(metric, value);

    public static string AlertThresholdError(AlertMetric metric) => metric == AlertMetric.Price
        ? $"最新价阈值需在 {FundSwingCalculator.MinValidPriceOrNav} ~ {FundSwingCalculator.MaxValidPriceOrNav} 之间，不支持科学计数法。"
        : $"涨跌幅阈值需在 {FundSwingCalculator.MinValidThresholdPercent} ~ {FundSwingCalculator.MaxValidThresholdPercent} 之间，不支持科学计数法。";

    public static bool TryParseOptionalDecimal(string? text, out decimal? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
            return true;

        var input = text.Trim();
        if (input.EndsWith('%'))
            input = input[..^1];
        if (!TryParseStrictDecimal(input, out var parsed))
            return false;

        value = parsed;
        return true;
    }
}
