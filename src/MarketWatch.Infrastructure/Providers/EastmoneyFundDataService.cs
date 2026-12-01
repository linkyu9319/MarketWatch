using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.Infrastructure.Providers;

/// <summary>
/// Fetches official public mutual fund data from Eastmoney / Tiantian Fund JSON APIs:
/// 1. Official Top-10 stock holdings & quarterly report date (FundMNInverstPosition)
/// 2. Official quarterly stock allocation ratio (FundMNAssetAllocation)
/// 3. Official confirmed daily NAV & return after close (lsjz & FundBaseTypeInformation)
/// </summary>
public sealed class EastmoneyFundDataService : IFundDataService
{
    private const string MobileReferer = "https://m.1234567.com.cn/";
    private const string WebF10Referer = "https://fundf10.eastmoney.com/";

    private readonly HttpClient _http;
    private readonly IAppLogger _logger;

    public EastmoneyFundDataService(HttpClient http, IAppLogger logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<FundOfficialProfile> FetchFundProfileAsync(string fundCode, CancellationToken cancellationToken = default)
    {
        var code = (fundCode ?? string.Empty).Trim();
        if (!FundSwingCalculator.IsValidSixDigitFundCode(code))
            throw new ArgumentException("请输入有效的 6 位数字基金代码（例如 016530）。", nameof(fundCode));

        var baseTask = TryFetchBaseInfoAsync(code, cancellationToken);
        var holdingsTask = TryFetchHoldingsAsync(code, cancellationToken);
        var allocTask = TryFetchStockRatioAsync(code, cancellationToken);

        await Task.WhenAll(baseTask, holdingsTask, allocTask).ConfigureAwait(false);

        var baseInfo = baseTask.Result;
        var (holdings, reportDate) = holdingsTask.Result;
        var stockRatio = allocTask.Result;

        // Fallback to lsjz if baseInfo lacked latest official NAV/date/return
        if (baseInfo is null || !baseInfo.LatestNav.HasValue || !baseInfo.LatestNavDate.HasValue)
        {
            var lsjz = await TryFetchLsjzNavAsync(code, cancellationToken).ConfigureAwait(false);
            if (lsjz is not null)
            {
                baseInfo = new FundOfficialNavInfo(
                    code,
                    baseInfo?.ShortName,
                    lsjz.LatestNav ?? baseInfo?.LatestNav,
                    lsjz.LatestNavDate ?? baseInfo?.LatestNavDate,
                    lsjz.LatestChangePercent ?? baseInfo?.LatestChangePercent);
            }
        }

        var name = !string.IsNullOrWhiteSpace(baseInfo?.ShortName) ? baseInfo!.ShortName!.Trim() : "";
        if (string.IsNullOrWhiteSpace(name) && holdings.Count == 0 && baseInfo?.LatestNav is null)
        {
            throw new InvalidOperationException($"未查询到基金代码 {code} 的公开信息，请检查代码是否正确。");
        }

        if (holdings.Count == 0)
        {
            var label = string.IsNullOrWhiteSpace(name) ? code : $"{name} ({code})";
            throw new InvalidOperationException($"基金「{label}」未披露股票重仓持仓（可能为债基、货基、新发基金或 ETF 联接基金）。");
        }

        return new FundOfficialProfile(
            code,
            string.IsNullOrWhiteSpace(name) ? $"基金 {code}" : name,
            baseInfo?.LatestNav,
            baseInfo?.LatestNavDate,
            baseInfo?.LatestChangePercent,
            stockRatio,
            reportDate,
            holdings);
    }

    public async Task<FundOfficialNavInfo?> FetchLatestOfficialNavAsync(string fundCode, CancellationToken cancellationToken = default)
    {
        var code = (fundCode ?? string.Empty).Trim();
        if (!FundSwingCalculator.IsValidSixDigitFundCode(code))
            return null;

        var lsjz = await TryFetchLsjzNavAsync(code, cancellationToken).ConfigureAwait(false);
        if (lsjz is not null && lsjz.LatestNav.HasValue && lsjz.LatestNavDate.HasValue)
        {
            return lsjz;
        }

        var baseInfo = await TryFetchBaseInfoAsync(code, cancellationToken).ConfigureAwait(false);
        if (baseInfo is not null && baseInfo.LatestNav.HasValue)
        {
            return baseInfo;
        }

        return lsjz;
    }

    private async Task<FundOfficialNavInfo?> TryFetchBaseInfoAsync(string code, CancellationToken ct)
    {
        try
        {
            var url = $"https://fundmobapi.eastmoney.com/FundMApi/FundBaseTypeInformation.ashx?FCODE={code}&deviceid=Wap&plat=Wap&product=EFund&version=2.0.0";
            var json = await GetStringAsync(url, MobileReferer, ct).ConfigureAwait(false);
            return ParseBaseInfo(code, json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("FundApi", $"FetchBaseInfo({code}) failed: {ex.Message}");
            return null;
        }
    }

    private async Task<FundOfficialNavInfo?> TryFetchLsjzNavAsync(string code, CancellationToken ct)
    {
        try
        {
            var url = $"https://api.fund.eastmoney.com/f10/lsjz?fundCode={code}&pageIndex=1&pageSize=2";
            var json = await GetStringAsync(url, WebF10Referer, ct).ConfigureAwait(false);
            return ParseLsjzNav(code, json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("FundApi", $"FetchLsjz({code}) failed: {ex.Message}");
            return null;
        }
    }

    private async Task<(IReadOnlyList<FundHolding> Holdings, string? ReportDate)> TryFetchHoldingsAsync(string code, CancellationToken ct)
    {
        try
        {
            var url = $"https://fundmobapi.eastmoney.com/FundMNewApi/FundMNInverstPosition?FCODE={code}&deviceid=Wap&plat=Wap&product=EFund&version=2.0.0";
            var json = await GetStringAsync(url, MobileReferer, ct).ConfigureAwait(false);
            return ParseHoldings(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("FundApi", $"FetchHoldings({code}) failed: {ex.Message}");
            return ([], null);
        }
    }

    private async Task<decimal?> TryFetchStockRatioAsync(string code, CancellationToken ct)
    {
        try
        {
            var url = $"https://fundmobapi.eastmoney.com/FundMNewApi/FundMNAssetAllocation?FCODE={code}&deviceid=Wap&plat=Wap&product=EFund&version=2.0.0";
            var json = await GetStringAsync(url, MobileReferer, ct).ConfigureAwait(false);
            return ParseStockRatio(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("FundApi", $"FetchStockRatio({code}) failed: {ex.Message}");
            return null;
        }
    }

    private async Task<string> GetStringAsync(string url, string referer, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Referer", referer);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    public static FundOfficialNavInfo? ParseBaseInfo(string code, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Datas", out var datas) || datas.ValueKind != JsonValueKind.Object)
            return null;

        var shortName = ReadString(datas, "SHORTNAME");
        var nav = ReadDecimal(datas, "DWJZ");
        var navDate = ReadDateOnly(datas, "FSRQ");
        var changePct = ReadDecimal(datas, "RZDF");

        if (string.IsNullOrWhiteSpace(shortName) && !nav.HasValue)
            return null;

        return new FundOfficialNavInfo(
            code,
            string.IsNullOrWhiteSpace(shortName) ? null : shortName.Trim(),
            nav is > 0m ? nav : null,
            navDate,
            changePct);
    }

    public static FundOfficialNavInfo? ParseLsjzNav(string code, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Data", out var data) || data.ValueKind != JsonValueKind.Object)
            return null;
        if (!data.TryGetProperty("LSJZList", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            return null;

        var first = list[0];
        var nav = ReadDecimal(first, "DWJZ");
        var navDate = ReadDateOnly(first, "FSRQ");
        var changePct = ReadDecimal(first, "JZZZL");

        if (nav is not > 0m && !navDate.HasValue)
            return null;

        return new FundOfficialNavInfo(
            code,
            null,
            nav is > 0m ? nav : null,
            navDate,
            changePct);
    }

    public static (IReadOnlyList<FundHolding> Holdings, string? ReportDate) ParseHoldings(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return ([], null);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var reportDate = ReadString(root, "Expansion");
        if (string.IsNullOrWhiteSpace(reportDate))
            reportDate = null;

        if (!root.TryGetProperty("Datas", out var datas) || datas.ValueKind != JsonValueKind.Object)
            return ([], reportDate);
        if (!datas.TryGetProperty("fundStocks", out var stocks) || stocks.ValueKind != JsonValueKind.Array)
            return ([], reportDate);

        var result = new List<FundHolding>();
        var seen = new HashSet<InstrumentId>();

        foreach (var item in stocks.EnumerateArray())
        {
            if (result.Count >= 10)
                break;

            var code = ReadString(item, "GPDM");
            var name = ReadString(item, "GPJC");
            var weight = ReadDecimal(item, "JZBL");
            var newTexch = ReadString(item, "NEWTEXCH");

            if (string.IsNullOrWhiteSpace(code) || weight is not > 0m)
                continue;

            try
            {
                var holding = FundSwingCalculator.CreateHoldingFromEastmoneyExchange(code, name, weight.Value, newTexch);
                if (seen.Add(holding.InstrumentId))
                {
                    result.Add(holding);
                }
            }
            catch
            {
                // Skip malformed entry gracefully
            }
        }

        return (result, reportDate);
    }

    public static decimal? ParseStockRatio(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Datas", out var datas) || datas.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var row in datas.EnumerateArray())
        {
            var gp = ReadDecimal(row, "GP");
            if (gp is > 0m)
            {
                return Math.Round(Math.Clamp(gp.Value / 100m, 0.10m, 1.00m), 4, MidpointRounding.AwayFromZero);
            }
        }

        return null;
    }

    private static string? ReadString(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var el))
            return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null
        };
    }

    private static decimal? ReadDecimal(JsonElement obj, string propName)
    {
        var raw = ReadString(obj, propName)?.Trim().TrimEnd('%');
        if (string.IsNullOrWhiteSpace(raw) || raw == "--")
            return null;
        return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var val)
            ? val
            : null;
    }

    private static DateOnly? ReadDateOnly(JsonElement obj, string propName)
    {
        var raw = ReadString(obj, propName)?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (raw.Length >= 10)
            raw = raw[..10];
        return DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : null;
    }
}
