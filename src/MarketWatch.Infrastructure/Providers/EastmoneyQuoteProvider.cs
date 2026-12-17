using System.Globalization;
using System.Text.Json;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;

namespace MarketWatch.Infrastructure.Providers;

/// <summary>
/// Eastmoney public market data adapter (push2.eastmoney.com & searchapi.eastmoney.com).
/// Provides UTF-8 JSON batch quotes, cross-market search, and full minute intraday curves (including US).
/// Strictly treats "-" as null and never substitutes 0 for missing prices.
/// </summary>
public sealed class EastmoneyQuoteProvider : IQuoteProvider
{
    private readonly HttpClient _httpClient;
    private readonly IClock _clock;
    private readonly ITradingCalendar _calendar;

    private const string QuoteFields = "f1,f2,f3,f4,f12,f13,f14,f15,f16,f17,f18,f124,f152,f292";
    private const string SearchToken = "D43BF722C8E33BDC906FB84D85E326E8";

    public EastmoneyQuoteProvider(HttpClient httpClient, IClock clock, ITradingCalendar calendar)
    {
        _httpClient = httpClient;
        _clock = clock;
        _calendar = calendar;
    }

    public string Name => "Eastmoney";

    public ProviderCapabilities Capabilities =>
        ProviderCapabilities.BatchQuotes |
        ProviderCapabilities.Search |
        ProviderCapabilities.IntradayHk |
        ProviderCapabilities.IntradayCn |
        ProviderCapabilities.IntradayUs |
        ProviderCapabilities.IntradayFutures |
        ProviderCapabilities.Kline;

    public static string? ResolveEastmoneySecId(Instrument instrument)
    {
        if (!string.IsNullOrWhiteSpace(instrument.EastmoneySecIdHint))
            return instrument.EastmoneySecIdHint.Trim();

        var code = instrument.Id.Code.Trim().ToUpperInvariant();
        return instrument.Id.Market switch
        {
            Market.HK => ResolveHkSecId(instrument.Id.AssetType, code),
            Market.CN => ResolveCnSecId(code),
            Market.US => ResolveUsSecId(instrument.Id.AssetType, code),
            Market.Futures => ResolveFuturesSecId(code),
            _ => null
        };
    }

    private static string? ResolveFuturesSecId(string code) => code switch
    {
        "XAU" => "122.XAU",
        "XAG" => "122.XAG",
        "XPT" => "122.XPT",
        "XPD" => "122.XPD",
        "GC00Y" or "GC" => "101.GC00Y",
        "SI00Y" or "SI" => "101.SI00Y",
        "HG00Y" or "HG" => "101.HG00Y",
        "CL00Y" or "CL" => "102.CL00Y",
        "NG00Y" or "NG" => "102.NG00Y",
        "B00Y" => "112.B00Y",
        "CN00Y" => "104.CN00Y",
        "AUM" or "AU0" => "113.aum",
        "AGM" or "AG0" => "113.agm",
        "CUM" or "CU0" => "113.cum",
        "SCM" or "SC0" => "142.scm",
        "AU9999" => "118.AU9999",
        "AUTD" => "118.AUTD",
        "SHAU" => "118.SHAU",
        "AG999" => "118.AG999",
        _ => null
    };

    private static string ResolveHkSecId(AssetType assetType, string code)
    {
        if (code == "HSTECH")
            return "124.HSTECH";
        if (assetType == AssetType.Index)
            return $"100.{code}";
        return $"116.{code}";
    }

    private static string ResolveCnSecId(string code)
    {
        if (code.StartsWith("SH", StringComparison.OrdinalIgnoreCase))
            return $"1.{code[2..]}";
        if (code.StartsWith("SZ", StringComparison.OrdinalIgnoreCase) || code.StartsWith("BJ", StringComparison.OrdinalIgnoreCase))
            return $"0.{code[2..]}";
        return code.StartsWith('6') || code.StartsWith('5') || code.StartsWith("900") ? $"1.{code}" : $"0.{code}";
    }

    private static string ResolveUsSecId(AssetType assetType, string code)
    {
        if (assetType == AssetType.Index)
        {
            return code switch
            {
                "NDX" or "NDX100" => "100.NDX100",
                "SPX" or "INX" => "100.SPX",
                "DJI" or "DJIA" => "100.DJIA",
                "IXIC" => "100.NDX",
                "HXC" => "251.HXC",
                "SOX" => "251.SOX",
                _ => $"100.{code}"
            };
        }
        return $"105.{code}";
    }

    public async Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(
        IReadOnlyList<Instrument> instruments,
        CancellationToken cancellationToken = default)
    {
        var secIdToInstruments = new Dictionary<string, List<Instrument>>(StringComparer.OrdinalIgnoreCase);
        var secIds = new List<string>();

        foreach (var inst in instruments)
        {
            var secId = ResolveEastmoneySecId(inst);
            if (string.IsNullOrWhiteSpace(secId))
                continue;

            if (!secIdToInstruments.TryGetValue(secId, out var list))
            {
                list = new List<Instrument>();
                secIdToInstruments[secId] = list;
                secIds.Add(secId);
            }
            list.Add(inst);
        }

        if (secIds.Count == 0)
            return new Dictionary<InstrumentId, Quote>();

        var url = $"https://push2.eastmoney.com/api/qt/ulist.np/get?fltt=2&invt=2&fields={QuoteFields}&secids={Uri.EscapeDataString(string.Join(',', secIds))}";
        using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var receivedAt = _clock.UtcNow;

        return ParseBatchPayload(json, secIdToInstruments, receivedAt, _calendar);
    }

    public static IReadOnlyDictionary<InstrumentId, Quote> ParseBatchPayload(
        string json,
        IReadOnlyDictionary<string, List<Instrument>> secIdToInstruments,
        DateTimeOffset receivedAt,
        ITradingCalendar calendar)
    {
        var result = new Dictionary<InstrumentId, Quote>();
        using var doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("data", out var dataNode) ||
            dataNode.ValueKind != JsonValueKind.Object ||
            !dataNode.TryGetProperty("diff", out var diffNode) ||
            diffNode.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in diffNode.EnumerateArray())
        {
            var f13 = ReadStringOrNumber(item, "f13");
            var f12 = ReadStringOrNumber(item, "f12");
            if (string.IsNullOrWhiteSpace(f13) || string.IsNullOrWhiteSpace(f12))
                continue;

            var secId = $"{f13}.{f12}";
            if (!secIdToInstruments.TryGetValue(secId, out var matchedInstruments))
                continue;

            var nameRaw = ReadStringOrNumber(item, "f14");
            var lastPrice = ReadNullablePositiveDecimal(item, "f2");
            var changePct = ReadNullableDecimal(item, "f3");
            var change = ReadNullableDecimal(item, "f4");
            var high = ReadNullablePositiveDecimal(item, "f15");
            var low = ReadNullablePositiveDecimal(item, "f16");
            var open = ReadNullablePositiveDecimal(item, "f17");
            var prevClose = ReadNullablePositiveDecimal(item, "f18");
            var unixSec = ReadNullableLong(item, "f124");

            foreach (var inst in matchedInstruments)
            {
                var quoteTime = unixSec.HasValue && unixSec.Value > 0
                    ? (inst.Id.Market == Market.US
                        ? ChinaTimeHelper.ToUsEasternTime(DateTimeOffset.FromUnixTimeSeconds(unixSec.Value))
                        : ChinaTimeHelper.ToChinaTime(DateTimeOffset.FromUnixTimeSeconds(unixSec.Value)))
                    : (DateTimeOffset?)null;

                var marketStatus = ChinaTimeHelper.ComputeInstrumentMarketStatus(inst, receivedAt, calendar);
                var delayStatus = lastPrice.HasValue
                    ? TencentQuoteProvider.InferDelayStatus(marketStatus, quoteTime, receivedAt)
                    : DelayStatus.Unknown;

                var resolvedName = inst.Id.Market == Market.Futures && !string.IsNullOrWhiteSpace(inst.Name)
                    ? inst.Name
                    : (string.IsNullOrWhiteSpace(nameRaw) ? inst.Name : nameRaw.Trim());

                result[inst.Id] = new Quote
                {
                    InstrumentId = inst.Id,
                    Name = resolvedName,
                    Currency = inst.Currency ?? ChinaTimeHelper.GetDefaultCurrency(inst.Id.Market),
                    LastPrice = lastPrice,
                    PreviousClose = prevClose,
                    Change = change,
                    ChangePercent = changePct,
                    Open = open,
                    High = high,
                    Low = low,
                    QuoteTime = quoteTime,
                    ReceivedAt = receivedAt,
                    Source = "Eastmoney",
                    MarketStatus = marketStatus,
                    DelayStatus = delayStatus,
                    Error = lastPrice.HasValue ? null : "盘前或暂未产出最新成交价"
                };
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<SearchResultItem>> SearchAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<SearchResultItem>();

        var url = $"https://searchapi.eastmoney.com/api/suggest/get?input={Uri.EscapeDataString(query.Trim())}&type=14&token={SearchToken}&count=15";
        using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        return ParseSearchPayload(json);
    }

    public static IReadOnlyList<SearchResultItem> ParseSearchPayload(string json)
    {
        var list = new List<SearchResultItem>();
        using var doc = JsonDocument.Parse(json);

        if (!doc.RootElement.TryGetProperty("QuotationCodeTable", out var table) ||
            !table.TryGetProperty("Data", out var dataArr) ||
            dataArr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in dataArr.EnumerateArray())
        {
            var code = ReadStringOrNumber(item, "Code")?.Trim().ToUpperInvariant();
            var name = ReadStringOrNumber(item, "Name")?.Trim();
            var mktNum = ReadStringOrNumber(item, "MktNum")?.Trim();
            var quoteId = ReadStringOrNumber(item, "QuoteID")?.Trim();
            var classify = ReadStringOrNumber(item, "Classify")?.Trim() ?? "";
            var secTypeName = ReadStringOrNumber(item, "SecurityTypeName")?.Trim() ?? "";

            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(mktNum))
                continue;

            var mapped = MapEastmoneySearchItem(code, name, mktNum, quoteId ?? $"{mktNum}.{code}", classify, secTypeName);
            if (mapped is not null)
                list.Add(mapped);
        }

        return list;
    }

    private static SearchResultItem? MapEastmoneySearchItem(
        string code,
        string name,
        string mktNum,
        string quoteId,
        string classify,
        string secTypeName)
    {
        var isFundOrEtf = classify.Equals("Fund", StringComparison.OrdinalIgnoreCase) ||
                          secTypeName.Contains("ETF", StringComparison.OrdinalIgnoreCase) ||
                          secTypeName.Contains("基金", StringComparison.OrdinalIgnoreCase);
        var isIndex = classify.Contains("Index", StringComparison.OrdinalIgnoreCase) ||
                      secTypeName.Contains("指数", StringComparison.OrdinalIgnoreCase);
        var assetType = isIndex ? AssetType.Index : isFundOrEtf ? AssetType.Etf : AssetType.Stock;

        switch (mktNum)
        {
            case "1": // Shanghai
            case "0": // Shenzhen
            {
                var prefix = mktNum == "1" ? "SH" : "SZ";
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.CN, assetType, prefix + code),
                        Name = name,
                        DisplayCode = $"{prefix} {code}",
                        Currency = "CNY",
                        TencentCodeHint = prefix.ToLowerInvariant() + code,
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = mktNum == "1" ? "沪市" : "深市",
                    SecurityTypeLabel = string.IsNullOrWhiteSpace(secTypeName) ? "A股" : secTypeName,
                    Source = "Eastmoney"
                };
            }
            case "116": // HK stock/ETF
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.HK, assetType, code),
                        Name = name,
                        DisplayCode = code,
                        Currency = "HKD",
                        TencentCodeHint = "hk" + code,
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = "港股",
                    SecurityTypeLabel = string.IsNullOrWhiteSpace(secTypeName) ? "港股" : secTypeName,
                    Source = "Eastmoney"
                };
            case "124": // HK index (e.g., HSTECH)
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.HK, AssetType.Index, code),
                        Name = name,
                        DisplayCode = code,
                        Currency = "HKD",
                        TencentCodeHint = "hk" + code,
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = "港股指数",
                    SecurityTypeLabel = "指数",
                    Source = "Eastmoney"
                };
            case "100": // Global/HK/US Index
            {
                if (code is "HSI" or "HSCEI" or "HSTECH")
                {
                    return new SearchResultItem
                    {
                        Instrument = new Instrument
                        {
                            Id = new InstrumentId(Market.HK, AssetType.Index, code),
                            Name = name,
                            DisplayCode = code,
                            Currency = "HKD",
                            TencentCodeHint = "hk" + code,
                            EastmoneySecIdHint = quoteId
                        },
                        MarketLabel = "港股指数",
                        SecurityTypeLabel = "指数",
                        Source = "Eastmoney"
                    };
                }

                var canonicalUsCode = code switch
                {
                    "NDX100" => "NDX",
                    "NDX" => "IXIC",
                    "DJIA" => "DJI",
                    _ => code
                };
                var txHint = canonicalUsCode switch
                {
                    "NDX" => "us.NDX",
                    "IXIC" => "us.IXIC",
                    "SPX" => "us.INX",
                    "DJI" => "us.DJI",
                    _ => null
                };
                if (txHint is null && code is not ("SPX" or "NDX100" or "NDX" or "DJIA"))
                    return null;

                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.US, AssetType.Index, canonicalUsCode),
                        Name = name,
                        DisplayCode = canonicalUsCode,
                        Currency = "USD",
                        TencentCodeHint = txHint,
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = "美股指数",
                    SecurityTypeLabel = "指数",
                    Source = "Eastmoney"
                };
            }
            case "251": // Nasdaq Global Indexes (e.g., HXC 纳斯达克中国金龙指数, SOX 费城半导体指数)
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.US, AssetType.Index, code),
                        Name = name,
                        DisplayCode = code,
                        Currency = "USD",
                        TencentCodeHint = "us." + code,
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = "美股指数",
                    SecurityTypeLabel = "指数",
                    Source = "Eastmoney"
                };
            case "105": // US NASDAQ
            case "106": // US NYSE
            case "107": // US AMEX
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.US, assetType, code),
                        Name = name,
                        DisplayCode = code,
                        Currency = "USD",
                        TencentCodeHint = "us" + code,
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = "美股",
                    SecurityTypeLabel = string.IsNullOrWhiteSpace(secTypeName) ? "美股" : secTypeName,
                    Source = "Eastmoney"
                };
            case "122": // Global spot precious metals (London Gold XAU, London Silver XAG, etc.)
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.Futures, AssetType.Spot, code),
                        Name = code switch { "XAU" => "伦敦金（现货黄金）", "XAG" => "伦敦银（现货白银）", _ => name },
                        DisplayCode = code,
                        Currency = "USD",
                        TencentCodeHint = code is "XAU" or "XAG" ? "hf_" + code : null,
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = "国际贵金属",
                    SecurityTypeLabel = "现货",
                    Source = "Eastmoney"
                };
            case "123": // Hong Kong precious metals (e.g., 港伦敦金 HLAU)
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.Futures, AssetType.Spot, code),
                        Name = name,
                        DisplayCode = code,
                        Currency = "HKD",
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = "港贵金属",
                    SecurityTypeLabel = "现货",
                    Source = "Eastmoney"
                };
            case "118": // Shanghai Gold Exchange spot (Au99.99, Au(T+D), SHAU, Ag999)
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.Futures, AssetType.Spot, code),
                        Name = name,
                        DisplayCode = code,
                        Currency = "CNY",
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = "上海金交所",
                    SecurityTypeLabel = "现货",
                    Source = "Eastmoney"
                };
            case "101": // COMEX (Gold GC00Y, Silver SI00Y, Copper HG00Y)
            case "102": // NYMEX (WTI Crude CL00Y, Natural Gas NG00Y)
            case "103": // CBOT
            case "104": // SGX (FTSE China A50 CN00Y)
            case "108": // LME / Overseas futures
            case "109":
            case "110":
            case "111":
            case "112": // ICE Brent Crude (B00Y)
            {
                var txFutHint = code switch
                {
                    "GC00Y" => "hf_GC",
                    "SI00Y" => "hf_SI",
                    "CL00Y" => "hf_CL",
                    "B00Y" => "hf_OIL",
                    _ => null
                };
                var exLabel = mktNum switch
                {
                    "101" => "COMEX",
                    "102" => "NYMEX",
                    "103" => "CBOT",
                    "104" => "SGX",
                    "112" => "ICE",
                    _ => "外盘期货"
                };
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.Futures, AssetType.Futures, code),
                        Name = name,
                        DisplayCode = code,
                        Currency = "USD",
                        TencentCodeHint = txFutHint,
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = exLabel,
                    SecurityTypeLabel = "外盘期货",
                    Source = "Eastmoney"
                };
            }
            case "113": // SHFE (上期所: 沪金主连 aum, 沪银主连 agm, 沪铜主连 cum)
            case "114": // DCE (大商所)
            case "115": // CZCE (郑商所)
            case "142": // INE (上期能源: 原油主连 scm)
            case "220": // CFFEX (中金所: 沪深主连 IFM)
            case "225": // GFEX (广期所: 碳酸锂主连 lcm)
            {
                var cnFutLabel = mktNum switch
                {
                    "113" => "上期所",
                    "114" => "大商所",
                    "115" => "郑商所",
                    "142" => "上期能源",
                    "220" => "中金所",
                    "225" => "广期所",
                    _ => "国内期货"
                };
                return new SearchResultItem
                {
                    Instrument = new Instrument
                    {
                        Id = new InstrumentId(Market.Futures, AssetType.Futures, code),
                        Name = name,
                        DisplayCode = code,
                        Currency = "CNY",
                        EastmoneySecIdHint = quoteId
                    },
                    MarketLabel = cnFutLabel,
                    SecurityTypeLabel = "国内期货",
                    Source = "Eastmoney"
                };
            }
            default:
                return null;
        }
    }

    public async Task<IntradaySeries> GetIntradayAsync(
        Instrument instrument,
        CancellationToken cancellationToken = default)
    {
        var secId = ResolveEastmoneySecId(instrument);
        if (string.IsNullOrWhiteSpace(secId))
        {
            return new IntradaySeries
            {
                InstrumentId = instrument.Id,
                Source = Name,
                IsSupported = false,
                StatusMessage = "无法映射该标的的东方财富分时代码"
            };
        }

        var url = $"https://push2.eastmoney.com/api/qt/stock/trends2/get?fields1=f1,f2,f3,f4,f5,f6,f7,f8,f9,f10,f11,f12,f13&fields2=f51,f52,f53,f54,f55,f56,f57,f58&ndays=1&iscr=0&secid={Uri.EscapeDataString(secId)}";
        using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        return ParseIntradayPayload(instrument.Id, json);
    }

    public static IntradaySeries ParseIntradayPayload(InstrumentId instrumentId, string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var dataNode) || dataNode.ValueKind != JsonValueKind.Object)
        {
            return new IntradaySeries
            {
                InstrumentId = instrumentId,
                Source = "Eastmoney",
                IsSupported = false,
                StatusMessage = "东方财富未返回该标的分时数据"
            };
        }

        var preClose = ReadNullablePositiveDecimal(dataNode, "preClose");
        var points = new List<IntradayPoint>();
        DateOnly? tradingDate = null;

        if (dataNode.TryGetProperty("trends", out var trends) && trends.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in trends.EnumerateArray())
            {
                var line = item.GetString();
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                // Format: "2026-11-25 22:30,open,close,high,low,vol,amount,avg"
                var parts = line.Split(',');
                if (parts.Length < 3)
                    continue;

                if (!DateTime.TryParseExact(parts[0].Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                    continue;

                if (!decimal.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var price) || price <= 0m)
                    continue;

                decimal? avg = parts.Length >= 8 && decimal.TryParse(parts[7].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && a > 0m
                    ? a : null;
                long? vol = parts.Length >= 6 && long.TryParse(parts[5].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                    ? v : null;

                var date = DateOnly.FromDateTime(dt);
                var ts = ChinaTimeHelper.CreateChinaDateTimeOffset(date, TimeOnly.FromDateTime(dt));
                points.Add(new IntradayPoint(ts, price, avg, vol));
            }
        }

        if (points.Count > 0)
        {
            var firstCstDate = ChinaTimeHelper.GetChinaDate(points[0].Timestamp);
            var lastCstDate = ChinaTimeHelper.GetChinaDate(points[^1].Timestamp);
            if (instrumentId.Market == Market.US)
            {
                tradingDate = DateOnly.FromDateTime(ChinaTimeHelper.ToUsEasternTime(points[^1].Timestamp).DateTime);
            }
            else if (firstCstDate == lastCstDate)
            {
                tradingDate = firstCstDate;
            }
            else
            {
                // Cross-day night+day session (e.g., 12-16 21:00 ~ 12-17 10:00):
                // never treat the night-session start calendar date as the trading day.
                tradingDate = lastCstDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
                    ? null
                    : lastCstDate;
            }
        }

        return new IntradaySeries
        {
            InstrumentId = instrumentId,
            TradingDate = tradingDate,
            PreviousClose = preClose,
            Points = points,
            Source = "Eastmoney",
            IsSupported = true,
            StatusMessage = points.Count == 0 ? "当前尚未开盘或暂无当日分时数据" : null
        };
    }

    public async Task<KlineSeries> GetKlineAsync(
        Instrument instrument,
        ChartPeriod period,
        int count = 80,
        CancellationToken cancellationToken = default)
    {
        var secId = ResolveEastmoneySecId(instrument);
        if (string.IsNullOrWhiteSpace(secId))
        {
            return new KlineSeries
            {
                InstrumentId = instrument.Id,
                Period = period,
                Source = Name,
                IsSupported = false,
                StatusMessage = "无法映射该标的的东方财富 K 线代码"
            };
        }

        var klt = period switch
        {
            ChartPeriod.Weekly => 102,
            ChartPeriod.Monthly => 103,
            ChartPeriod.Yearly => 106,
            _ => 101
        };
        var limit = Math.Clamp(count, 20, 240);
        var url = $"https://push2his.eastmoney.com/api/qt/stock/kline/get?secid={Uri.EscapeDataString(secId)}&fields1=f1,f2,f3,f4,f5,f6&fields2=f51,f52,f53,f54,f55,f56&klt={klt}&fqt=1&end=20500101&lmt={limit}";
        using var resp = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        return ParseKlinePayload(instrument.Id, period, json);
    }

    public static KlineSeries ParseKlinePayload(InstrumentId instrumentId, ChartPeriod period, string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var dataNode) || dataNode.ValueKind != JsonValueKind.Object)
        {
            return new KlineSeries
            {
                InstrumentId = instrumentId,
                Period = period,
                Source = "Eastmoney",
                IsSupported = false,
                StatusMessage = "东方财富未返回该标的 K 线数据"
            };
        }

        var byDate = new SortedDictionary<DateOnly, KlineBar>();
        if (dataNode.TryGetProperty("klines", out var klines) && klines.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in klines.EnumerateArray())
            {
                var line = item.GetString();
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                // Format: "yyyy-MM-dd,open,close,high,low,vol"
                var parts = line.Split(',');
                if (parts.Length < 5)
                    continue;

                if (!DateOnly.TryParseExact(parts[0].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    continue;
                if (!decimal.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var open) || open <= 0m)
                    continue;
                if (!decimal.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var close) || close <= 0m)
                    continue;
                if (!decimal.TryParse(parts[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var high) || high <= 0m)
                    continue;
                if (!decimal.TryParse(parts[4].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var low) || low <= 0m)
                    continue;

                decimal? vol = parts.Length >= 6 &&
                               decimal.TryParse(parts[5].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) &&
                               v >= 0m
                    ? v : null;

                var safeHigh = Math.Max(high, Math.Max(open, close));
                var safeLow = Math.Min(low, Math.Min(open, close));
                byDate[date] = new KlineBar(date, open, close, safeHigh, safeLow, vol);
            }
        }

        var bars = byDate.Values.ToList();
        return new KlineSeries
        {
            InstrumentId = instrumentId,
            Period = period,
            Bars = bars,
            Source = "Eastmoney",
            IsSupported = bars.Count > 0,
            StatusMessage = bars.Count == 0 ? "东方财富暂无该周期 K 线数据" : null
        };
    }

    private static string? ReadStringOrNumber(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v))
            return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        };
    }

    private static decimal? ReadNullableDecimal(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d))
            return d;
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (!string.IsNullOrWhiteSpace(s) && s != "-" &&
                decimal.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }
        return null;
    }

    private static decimal? ReadNullablePositiveDecimal(JsonElement el, string prop)
    {
        var v = ReadNullableDecimal(el, prop);
        return v.HasValue && v.Value > 0m ? v : null;
    }

    private static long? ReadNullableLong(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l))
            return l;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var parsed))
            return parsed;
        return null;
    }
}
