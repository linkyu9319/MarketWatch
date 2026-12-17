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
        var (rawHoldings, reportDate, isEtfFeeder) = holdingsTask.Result;
        var allocJson = allocTask.Result;
        var positionRatio = ParseAssetPositionRatio(allocJson, isEtfFeeder);

        // For ETF feeder funds (e.g. 000217 华安黄金ETF联接C -> 518880 黄金ETF华安), align displayed weight with ETF ratio
        IReadOnlyList<FundHolding> holdings = rawHoldings;
        if (isEtfFeeder && rawHoldings.Count == 1)
        {
            var effectiveRatio = positionRatio ?? 0.95m;
            positionRatio = effectiveRatio;
            var target = rawHoldings[0].Clone();
            target.WeightPercent = Math.Round(effectiveRatio * 100m, 2, MidpointRounding.AwayFromZero);
            holdings = [target];
        }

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
            throw new InvalidOperationException($"基金「{label}」未披露股票重仓或目标联接 ETF 持仓（可能为纯债基、货基或新发基金）。");
        }

        return new FundOfficialProfile(
            code,
            string.IsNullOrWhiteSpace(name) ? $"基金 {code}" : name,
            baseInfo?.LatestNav,
            baseInfo?.LatestNavDate,
            baseInfo?.LatestChangePercent,
            positionRatio,
            reportDate,
            holdings,
            isEtfFeeder);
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

    public async Task<IReadOnlyList<FundNavHistoryPoint>> FetchHistoricalNavAsync(string fundCode, CancellationToken cancellationToken = default)
    {
        var result = await FetchHistoricalNavSeriesAsync(fundCode, cancellationToken).ConfigureAwait(false);
        return result.Points;
    }

    public async Task<FundNavHistoryResult> FetchHistoricalNavSeriesAsync(string fundCode, CancellationToken cancellationToken = default)
    {
        var code = (fundCode ?? string.Empty).Trim();
        if (!FundSwingCalculator.IsValidSixDigitFundCode(code))
            return new FundNavHistoryResult(Array.Empty<FundNavHistoryPoint>());

        try
        {
            var url = $"https://fund.eastmoney.com/pingzhongdata/{code}.js";
            var js = await GetStringAsync(url, "https://fund.eastmoney.com/", cancellationToken).ConfigureAwait(false);
            var parsed = ParsePingzhongNetWorthTrend(js);
            if (parsed.Count > 0)
                return new FundNavHistoryResult(parsed, IsTruncatedFallback: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("FundApi", $"FetchHistoricalNav pingzhongdata({code}) failed: {ex.Message}");
        }

        // Fallback to recent 20-day lsjz official table (marked truncated so Weekly/Monthly/Yearly K-lines never misrepresent 20 days as full periods)
        try
        {
            var url = $"https://api.fund.eastmoney.com/f10/lsjz?fundCode={code}&pageIndex=1&pageSize=20";
            var json = await GetStringAsync(url, WebF10Referer, cancellationToken).ConfigureAwait(false);
            var recent = ParseLsjzHistory(json);
            return new FundNavHistoryResult(
                recent,
                IsTruncatedFallback: true,
                FallbackNotice: "仅获取到近20日官方净值（降级接口）");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("FundApi", $"FetchHistoricalNav lsjz fallback({code}) failed: {ex.Message}");
            return new FundNavHistoryResult(Array.Empty<FundNavHistoryPoint>(), IsTruncatedFallback: true);
        }
    }

    public static IReadOnlyList<FundNavHistoryPoint> ParsePingzhongNetWorthTrend(string js)
    {
        if (string.IsNullOrWhiteSpace(js))
            return Array.Empty<FundNavHistoryPoint>();

        const string marker = "Data_netWorthTrend";
        var idx = js.IndexOf(marker, StringComparison.Ordinal);
        if (idx < 0)
            return Array.Empty<FundNavHistoryPoint>();

        var arrStart = js.IndexOf('[', idx);
        if (arrStart < 0)
            return Array.Empty<FundNavHistoryPoint>();

        var depth = 0;
        var arrEnd = -1;
        var inString = false;
        for (var i = arrStart; i < js.Length; i++)
        {
            var ch = js[i];
            // Dividend descriptions can contain brackets, escaped quotes and backslashes.
            if (inString && ch == '\\')
            {
                i++;
                continue;
            }
            if (ch == '"')
                inString = !inString;
            if (inString)
                continue;
            if (ch == '[') depth++;
            else if (ch == ']')
            {
                depth--;
                if (depth == 0)
                {
                    arrEnd = i;
                    break;
                }
            }
        }
        if (arrEnd <= arrStart)
            return Array.Empty<FundNavHistoryPoint>();

        var jsonArray = js[arrStart..(arrEnd + 1)];
        var byDate = new SortedDictionary<DateOnly, FundNavHistoryPoint>();
        using var doc = JsonDocument.Parse(jsonArray);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return Array.Empty<FundNavHistoryPoint>();

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            if (!item.TryGetProperty("x", out var xEl) || xEl.ValueKind != JsonValueKind.Number || !xEl.TryGetInt64(out var ms))
                continue;

            var nav = ReadDecimal(item, "y");
            if (nav is not > 0m)
                continue;

            var ret = ReadDecimal(item, "equityReturn");
            var date = ChinaTimeHelper.GetChinaDate(DateTimeOffset.FromUnixTimeMilliseconds(ms));
            byDate[date] = new FundNavHistoryPoint(date, nav.Value, ret);
        }

        return byDate.Values.ToList();
    }

    public static IReadOnlyList<FundNavHistoryPoint> ParseLsjzHistory(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<FundNavHistoryPoint>();

        var byDate = new SortedDictionary<DateOnly, FundNavHistoryPoint>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Data", out var data) || data.ValueKind != JsonValueKind.Object)
            return Array.Empty<FundNavHistoryPoint>();
        if (!data.TryGetProperty("LSJZList", out var list) || list.ValueKind != JsonValueKind.Array)
            return Array.Empty<FundNavHistoryPoint>();

        foreach (var row in list.EnumerateArray())
        {
            var date = ReadDateOnly(row, "FSRQ");
            var nav = ReadDecimal(row, "DWJZ");
            if (!date.HasValue || nav is not > 0m)
                continue;
            var ret = ReadDecimal(row, "JZZZL");
            byDate[date.Value] = new FundNavHistoryPoint(date.Value, nav.Value, ret);
        }

        return byDate.Values.ToList();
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

    private async Task<(IReadOnlyList<FundHolding> Holdings, string? ReportDate, bool IsEtfFeeder)> TryFetchHoldingsAsync(string code, CancellationToken ct)
    {
        try
        {
            var url = $"https://fundmobapi.eastmoney.com/FundMNewApi/FundMNInverstPosition?FCODE={code}&deviceid=Wap&plat=Wap&product=EFund&version=2.0.0";
            var json = await GetStringAsync(url, MobileReferer, ct).ConfigureAwait(false);
            return ParseHoldingsWithMode(json);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("FundApi", $"FetchHoldings({code}) failed: {ex.Message}");
            return ([], null, false);
        }
    }

    private async Task<string?> TryFetchStockRatioAsync(string code, CancellationToken ct)
    {
        try
        {
            var url = $"https://fundmobapi.eastmoney.com/FundMNewApi/FundMNAssetAllocation?FCODE={code}&deviceid=Wap&plat=Wap&product=EFund&version=2.0.0";
            return await GetStringAsync(url, MobileReferer, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("FundApi", $"FetchAssetAllocation({code}) failed: {ex.Message}");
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
        var (holdings, reportDate, _) = ParseHoldingsWithMode(json);
        return (holdings, reportDate);
    }

    public static (IReadOnlyList<FundHolding> Holdings, string? ReportDate, bool IsEtfFeeder) ParseHoldingsWithMode(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return ([], null, false);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var reportDate = ReadString(root, "Expansion");
        if (string.IsNullOrWhiteSpace(reportDate))
            reportDate = null;

        if (!root.TryGetProperty("Datas", out var datas) || datas.ValueKind != JsonValueKind.Object)
            return ([], reportDate, false);

        var result = new List<FundHolding>();
        var seen = new HashSet<InstrumentId>();

        if (datas.TryGetProperty("fundStocks", out var stocks) && stocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in stocks.EnumerateArray())
            {
                if (result.Count >= 10)
                    break;

                var code = ReadString(item, "GPDM");
                var name = ReadString(item, "GPJC");
                var weight = ReadDecimal(item, "JZBL");
                var newTexch = ReadString(item, "NEWTEXCH");

                if (string.IsNullOrWhiteSpace(code) || weight is not (> 0m and <= FundHolding.MaxWeightPercent))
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
        }

        if (result.Count > 0)
            return (result, reportDate, false);

        // ETF feeder funds (ETF联接基金, e.g. 000217 华安黄金ETF联接C -> ETFCODE: 518880 黄金ETF华安)
        var etfCode = ReadString(datas, "ETFCODE")?.Trim();
        var etfName = ReadString(datas, "ETFSHORTNAME")?.Trim();
        if (!string.IsNullOrWhiteSpace(etfCode))
        {
            try
            {
                var holding = FundSwingCalculator.CreateHoldingFromCode(
                    etfCode,
                    string.IsNullOrWhiteSpace(etfName) ? etfCode : etfName,
                    95.00m);
                result.Add(holding);
                return (result, reportDate, true);
            }
            catch
            {
                // Fall through if target ETF code is malformed
            }
        }

        return (result, reportDate, false);
    }

    public static decimal? ParseStockRatio(string? json) => ParseAssetPositionRatio(json, isEtfFeeder: false);

    public static decimal? ParseAssetPositionRatio(string? json, bool isEtfFeeder)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("Datas", out var datas) || datas.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var row in datas.EnumerateArray())
        {
            var gp = ReadDecimal(row, "GP");
            var jj = ReadDecimal(row, "JJ");

            if (isEtfFeeder)
            {
                var combined = (jj is > 0m ? jj.Value : 0m) + (gp is > 0m ? gp.Value : 0m);
                if (combined > 0m)
                {
                    return Math.Round(Math.Clamp(combined / 100m, 0.10m, 1.00m), 4, MidpointRounding.AwayFromZero);
                }
            }
            else if (gp is > 0m)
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
