using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using MarketWatch.Infrastructure.Calendar;
using MarketWatch.Infrastructure.Providers;
using Xunit;

namespace MarketWatch.Tests;

public sealed class ProviderParsingTests
{
    [Fact]
    public void Holdings_RejectsExcessWeightBeforeDeduplication()
    {
        const string json = """
            {"Datas":{"fundStocks":[
              {"GPDM":"600519","JZBL":"1000.01"},
              {"GPDM":"600519","JZBL":"8.5"},
              {"GPDM":"600000","JZBL":"1000"}
            ]}}
            """;
        var (holdings, _, _) = EastmoneyFundDataService.ParseHoldingsWithMode(json);
        Assert.Equal(new[] { 8.5m, 1000m }, holdings.Select(h => h.WeightPercent));
    }

    [Fact]
    public void Pingzhong_EscapedStringsDoNotEndTheNavArray()
    {
        const string js = """
            var Data_netWorthTrend = [
              {"x":1767196800000,"y":1.1,"unitMoney":"分红 \" ] 0.1元\\"},
              {"x":1767283200000,"y":1.2,"unitMoney":"[红利","extra":[1,2]}
            ]; var next = [1,2];
            """;
        var points = EastmoneyFundDataService.ParsePingzhongNetWorthTrend(js);
        Assert.Equal(new[] { 1.1m, 1.2m }, points.Select(p => p.Nav));
    }

    [Fact]
    public void TencentParser_ParsesRealCapturedHstechShUsPayloadsAccurately()
    {
        var raw =
            "v_hkHSTECH=\"100~恒生科技指数~HSTECH~3417.380~3378.260~3455.730~5048261~0~0~3417.380~0~0~0~0~0~0~0~0~0~3417.380~0~0~0~0~0~0~0~0~0~0.0~2026/11/26 16:08:28~39.120~1.16~3514.600~3417.380~3417.380~0~0~0~0~~0~0~2.88~0~0~Hang Seng TECH Index~0~6001.020~3367.150~0~0~0~0~0~0~0~0~0~0~0~0~0~ZS~~~0~0~0~0~0~0~0~~0~HKD~1~\";\n" +
            "v_sh000001=\"1~上证指数~000001~3476.88~3476.47~3490.14~454062959~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~20261126161427~0.41~0.01~3497.81~3455.04~3476.88~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~ZS~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~0~CNY~\";\n" +
            "v_usQQQ=\"200~纳指100ETF-Invesco~QQQ.OQ~633.93~638.10~617.10~81996734~0~0~636.54~0~0~0~0~0~0~0~0~0~636.62~0~0~0~0~0~0~0~0~0~0~2026-11-25 16:00:02~-4.17~-0.65~634.89~607.74~USD~0~0~0~0~0~0~0~0~0~0~Invesco~0~0~0~0~0~0~0~0~0~GP-ETF\";";

        var wl = DefaultPresets.CreateDefaultWatchlist();
        var map = new Dictionary<string, List<Instrument>>(StringComparer.OrdinalIgnoreCase)
        {
            ["hkHSTECH"] = [wl[0]],
            ["sh000001"] = [wl[2]],
            ["usQQQ"] = [wl[4]]
        };

        var receivedAt = new DateTimeOffset(2026, 11, 27, 1, 5, 19, TimeSpan.Zero);
        var quotes = TencentQuoteProvider.ParseBatchPayload(raw, map, receivedAt, new TradingCalendarService());

        var hstech = quotes[DefaultPresets.HstechId];
        Assert.Equal(3417.38m, hstech.LastPrice);
        Assert.Equal(3378.26m, hstech.PreviousClose);
        Assert.Equal(39.12m, hstech.Change);
        Assert.Equal(1.16m, hstech.ChangePercent);
        Assert.Equal("HKD", hstech.Currency);
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 16, 8, 28, TimeSpan.FromHours(8)), hstech.QuoteTime);

        var sh = quotes[DefaultPresets.ShCompositeId];
        Assert.Equal(3476.88m, sh.LastPrice);
        Assert.Equal("CNY", sh.Currency);

        var qqq = quotes[DefaultPresets.QqqId];
        Assert.Equal(633.93m, qqq.LastPrice);
        Assert.Equal(-0.65m, qqq.ChangePercent);
        Assert.Equal("USD", qqq.Currency);
        // US EST (Nov 25 is winter EST = UTC-5) -> 16:00:02 EST == 2026-11-26 05:00:02 CST
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 5, 0, 2, TimeSpan.FromHours(8)), ChinaTimeHelper.ToChinaTime(qqq.QuoteTime!.Value));
    }

    [Fact]
    public void EastmoneyParser_TreatsPreOpenDashesAsNull_NeverZero()
    {
        var json = """
        {
          "data": {
            "diff": [
              {"f2":"-","f3":"-","f4":"-","f12":"HSTECH","f13":124,"f14":"恒生科技指数","f15":"-","f16":"-","f17":"-","f18":3417.38,"f124":1795741504,"f292":2},
              {"f2":26046.9,"f3":-0.64,"f4":-167.27,"f12":"NDX100","f13":100,"f14":"纳斯达克100","f15":26081.65,"f16":24970.66,"f17":25309.61,"f18":26214.17,"f124":1795640400,"f292":5}
            ]
          }
        }
        """;

        var wl = DefaultPresets.CreateDefaultWatchlist();
        var map = new Dictionary<string, List<Instrument>>(StringComparer.OrdinalIgnoreCase)
        {
            ["124.HSTECH"] = [wl[0]],
            ["100.NDX100"] = [wl[3]]
        };

        var receivedAt = new DateTimeOffset(2026, 11, 27, 1, 5, 19, TimeSpan.Zero);
        var quotes = EastmoneyQuoteProvider.ParseBatchPayload(json, map, receivedAt, new TradingCalendarService());

        var hstech = quotes[DefaultPresets.HstechId];
        Assert.Null(hstech.LastPrice);
        Assert.Null(hstech.ChangePercent);
        Assert.Equal(3417.38m, hstech.PreviousClose);

        var ndx = quotes[DefaultPresets.NdxId];
        Assert.Equal(26046.9m, ndx.LastPrice);
        Assert.Equal(-0.64m, ndx.ChangePercent);
    }

    [Fact]
    public async Task Aggregator_FailsOverToSecondary_AndRetainsStaleLastGoodQuoteOnTotalOutage()
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var primary = new StubQuoteProvider("Tencent", shouldFail: true, price: null);
        var backup = new StubQuoteProvider("Eastmoney", shouldFail: false, price: 3425.50m);
        var agg = new QuoteAggregatorService([primary, backup], clock, new NullLogger())
        {
            PrimaryProviderName = "Tencent"
        };

        var hstech = DefaultPresets.CreateDefaultWatchlist()[0];

        // Call 1: Primary fails, backup succeeds
        var r1 = await agg.GetQuotesAsync([hstech]);
        Assert.True(r1.AnyFreshData);
        Assert.Equal(3425.50m, r1.Quotes[hstech.Id].LastPrice);
        Assert.Equal("Eastmoney", r1.Quotes[hstech.Id].Source);
        var originalQuoteTime = r1.Quotes[hstech.Id].QuoteTime;

        // Call 2: Now BOTH providers fail -> must preserve last good quote with Stale status & original QuoteTime
        backup.ShouldFail = true;
        clock.Advance(TimeSpan.FromMinutes(2));
        var r2 = await agg.GetQuotesAsync([hstech]);
        Assert.False(r2.AnyFreshData);
        var stale = r2.Quotes[hstech.Id];
        Assert.Equal(3425.50m, stale.LastPrice);
        Assert.Equal(DelayStatus.Stale, stale.DelayStatus);
        Assert.Equal(originalQuoteTime, stale.QuoteTime); // Never faked with ReceivedAt!
        Assert.NotNull(stale.Error);

        // Call 3: While BOTH providers are in backoff (2s later), MUST NOT hammer either provider!
        var primaryCallsBefore = primary.CallCount;
        var backupCallsBefore = backup.CallCount;
        clock.Advance(TimeSpan.FromSeconds(2));
        var r3 = await agg.GetQuotesAsync([hstech]);
        Assert.Equal(primaryCallsBefore, primary.CallCount);
        Assert.Equal(backupCallsBefore, backup.CallCount);
        Assert.Contains("退避等待中", r3.OverallWarning);

        // Call 4: After backoff expires (65s later), retries cleanly
        backup.ShouldFail = false;
        clock.Advance(TimeSpan.FromSeconds(65));
        var r4 = await agg.GetQuotesAsync([hstech]);
        Assert.True(r4.AnyFreshData);
        Assert.True(backup.CallCount > backupCallsBefore);
    }

    [Fact]
    public void IntradayParsers_ParseTencentMinuteAndEastmoneyTrends2AndSearchAccurately()
    {
        var txJson = """
        {
          "code": 0,
          "data": {
            "sh000001": {
              "data": {
                "date": "20261126",
                "data": ["0930 3490.14 4730979 5408591854.20", "1130 3480.00 1000000 100", "1300 3481.50 1000500 200"]
              },
              "qt": { "sh000001": ["1","上证指数","000001","3476.88","3476.47"] }
            }
          }
        }
        """;
        var txSeries = TencentQuoteProvider.ParseIntradayPayload(DefaultPresets.ShCompositeId, "sh000001", txJson);
        Assert.True(txSeries.IsSupported);
        Assert.Equal(3, txSeries.Points.Count);
        Assert.Equal(3476.47m, txSeries.PreviousClose);
        Assert.Equal(new DateOnly(2026, 11, 26), txSeries.TradingDate);

        var emTrendsJson = """
        {
          "data": {
            "code": "NDX100",
            "preClose": 26214.17,
            "trends": [
              "2026-11-25 22:30,25309.61,25309.61,25309.61,25309.61,0,0.00,25309.610",
              "2026-11-26 05:00,26064.57,26046.90,26069.97,26033.07,318462512,0.00,25565.826"
            ]
          }
        }
        """;
        var emSeries = EastmoneyQuoteProvider.ParseIntradayPayload(DefaultPresets.NdxId, emTrendsJson);
        Assert.True(emSeries.IsSupported);
        Assert.Equal(2, emSeries.Points.Count);
        Assert.Equal(26214.17m, emSeries.PreviousClose);
        Assert.Equal(26046.90m, emSeries.Points[^1].Price);

        var emSearchJson = """
        {
          "QuotationCodeTable": {
            "Data": [
              {"Code":"HSTECH","Name":"恒生科技指数","Classify":"UniversalIndex","SecurityTypeName":"指数","MktNum":"124","QuoteID":"124.HSTECH"},
              {"Code":"NDX100","Name":"纳斯达克100","Classify":"UniversalIndex","SecurityTypeName":"指数","MktNum":"100","QuoteID":"100.NDX100"}
            ]
          }
        }
        """;
        var found = EastmoneyQuoteProvider.ParseSearchPayload(emSearchJson);
        Assert.Equal(2, found.Count);
        Assert.Equal(DefaultPresets.HstechId, found[0].Instrument.Id);
        Assert.Equal(DefaultPresets.NdxId, found[1].Instrument.Id);
        Assert.Equal("100.NDX100", found[1].Instrument.EastmoneySecIdHint);
    }

    [Fact]
    public void EastmoneySecId_PreservesSearchExchangeHintForNyseStockAfterWatchlistRemoval()
    {
        // NYSE stock BABA uses 106.BABA on Eastmoney (not default NASDAQ 105.BABA)
        var savedAlert = new PriceAlertRule
        {
            InstrumentId = new InstrumentId(Market.US, AssetType.Stock, "BABA"),
            InstrumentName = "阿里巴巴",
            DisplayCode = "BABA",
            TencentCodeHint = "usBABA",
            EastmoneySecIdHint = "106.BABA"
        };
        var reconstructed = new Instrument
        {
            Id = savedAlert.InstrumentId,
            Name = savedAlert.InstrumentName,
            DisplayCode = savedAlert.DisplayCode ?? savedAlert.InstrumentId.Code,
            TencentCodeHint = savedAlert.TencentCodeHint,
            EastmoneySecIdHint = savedAlert.EastmoneySecIdHint
        };
        Assert.Equal("106.BABA", EastmoneyQuoteProvider.ResolveEastmoneySecId(reconstructed));
        Assert.Equal("usBABA", TencentQuoteProvider.ResolveTencentCode(reconstructed));
    }

    private sealed class StubQuoteProvider : IQuoteProvider
    {
        public string Name { get; }
        public bool ShouldFail { get; set; }
        public int CallCount { get; private set; }
        private readonly decimal? _price;

        public ProviderCapabilities Capabilities => ProviderCapabilities.BatchQuotes;

        public StubQuoteProvider(string name, bool shouldFail, decimal? price)
        {
            Name = name;
            ShouldFail = shouldFail;
            _price = price;
        }

        public Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken cancellationToken = default)
        {
            CallCount++;
            if (ShouldFail)
                throw new HttpRequestException("Simulated outage");

            IReadOnlyDictionary<InstrumentId, Quote> dict = instruments.ToDictionary(
                i => i.Id,
                i => new Quote
                {
                    InstrumentId = i.Id,
                    Name = i.Name,
                    LastPrice = _price,
                    QuoteTime = new DateTimeOffset(2026, 11, 27, 9, 35, 0, TimeSpan.FromHours(8)),
                    ReceivedAt = DateTimeOffset.UtcNow,
                    Source = Name,
                    MarketStatus = MarketStatus.Trading,
                    DelayStatus = DelayStatus.NearRealtime
                });
            return Task.FromResult(dict);
        }

        public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());

        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IntradaySeries { InstrumentId = instrument.Id, Source = Name, IsSupported = false });
    }

    [Fact]
    public void TencentUsMinuteParser_MatchesTargetSymbolPrevCloseAndConvertsEasternTimeToChinaTime()
    {
        var hxcId = new InstrumentId(Market.US, AssetType.Index, "HXC");
        // Mirrors real Tencent /UsMinute/query payload where v_usDJI appears before us.HXC inside qt
        var usMinuteJson = """
        {
          "code": 0,
          "msg": "",
          "data": {
            "us.HXC": {
              "data": {
                "date": "20261127",
                "data": ["0930 5372.27 0", "0931 5380.10 0", "1300 5401.53 0"]
              },
              "qt": {
                "v_usDJI": ["200", "道琼斯", ".DJI", "50774.94", "50182.95"],
                "v_usSeason": ["1", "2", "3", "4"],
                "market": ["US_close"],
                "us.HXC": ["200", "纳斯达克中国金龙指数", ".HXC", "5401.53", "5243.02"],
                "zhishu": ["0", "0", "0", "1", "9"]
              }
            }
          }
        }
        """;

        var series = TencentQuoteProvider.ParseIntradayPayload(hxcId, "us.HXC", usMinuteJson);
        Assert.True(series.IsSupported);
        Assert.Equal("Tencent", series.Source);
        Assert.Equal(5243.02m, series.PreviousClose); // Must NOT pick v_usDJI's 50182.95
        Assert.Equal(3, series.Points.Count);
        // 2026-11-27 09:30 EST (UTC-5) == 2026-11-27 22:30 CST (UTC+8)
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 22, 30, 0, TimeSpan.FromHours(8)), series.Points[0].Timestamp);
        // 2026-11-27 13:00 EST (UTC-5) == 2026-11-28 02:00 CST (UTC+8)
        Assert.Equal(new DateTimeOffset(2026, 11, 28, 2, 0, 0, TimeSpan.FromHours(8)), series.Points[2].Timestamp);
    }

    [Fact]
    public void EastmoneyMapping_ResolvesHxcAndSoxToNdi251_AndParsesMktNum251Search()
    {
        var hxcNoHint = new Instrument { Id = new InstrumentId(Market.US, AssetType.Index, "HXC"), Name = "纳斯达克中国金龙指数", DisplayCode = "HXC" };
        var soxNoHint = new Instrument { Id = new InstrumentId(Market.US, AssetType.Index, "SOX"), Name = "费城半导体指数", DisplayCode = "SOX" };

        Assert.Equal("251.HXC", EastmoneyQuoteProvider.ResolveEastmoneySecId(hxcNoHint));
        Assert.Equal("251.SOX", EastmoneyQuoteProvider.ResolveEastmoneySecId(soxNoHint));

        var searchJson = """
        {
          "QuotationCodeTable": {
            "Data": [
              { "Code": "HXC", "Name": "纳斯达克中国金龙指数", "MktNum": "251", "QuoteID": "251.HXC", "Classify": "NDI", "SecurityTypeName": "指数" }
            ]
          }
        }
        """;
        var parsed = EastmoneyQuoteProvider.ParseSearchPayload(searchJson);
        var item = Assert.Single(parsed);
        Assert.Equal(new InstrumentId(Market.US, AssetType.Index, "HXC"), item.Instrument.Id);
        Assert.Equal("251.HXC", item.Instrument.EastmoneySecIdHint);
        Assert.Equal("us.HXC", item.Instrument.TencentCodeHint);
    }

    [Fact]
    public async Task Aggregator_UsIntraday_FallsBackToTencentWhenEastmoneyHasNoData()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 30, 8, 50, 0, TimeSpan.FromHours(8)));
        var hxc = new Instrument { Id = new InstrumentId(Market.US, AssetType.Index, "HXC"), Name = "纳斯达克中国金龙指数", DisplayCode = "HXC" };

        var eastmoneyEmpty = new StubIntradayProvider("Eastmoney", new IntradaySeries
        {
            InstrumentId = hxc.Id,
            Source = "Eastmoney",
            IsSupported = false,
            StatusMessage = "东方财富未返回该标的分时数据"
        });
        var tencentValid = new StubIntradayProvider("Tencent", new IntradaySeries
        {
            InstrumentId = hxc.Id,
            TradingDate = new DateOnly(2026, 11, 27),
            PreviousClose = 5243.02m,
            Points =
            [
                new IntradayPoint(new DateTimeOffset(2026, 11, 27, 22, 30, 0, TimeSpan.FromHours(8)), 5372.27m),
                new IntradayPoint(new DateTimeOffset(2026, 11, 28, 2, 0, 0, TimeSpan.FromHours(8)), 5401.53m)
            ],
            Source = "Tencent",
            IsSupported = true
        });

        var agg = new QuoteAggregatorService([eastmoneyEmpty, tencentValid], clock, new NullLogger())
        {
            PrimaryProviderName = "Eastmoney"
        };

        var result = await agg.GetIntradayAsync(hxc);
        Assert.True(result.IsSupported);
        Assert.Equal("Tencent", result.Source);
        Assert.Equal(2, result.Points.Count);
        Assert.Equal(5243.02m, result.PreviousClose);
    }

    [Fact]
    public void KlineParsers_ParseEastmoneyAndTencentDailyWeeklyAndQfqPayloadsAccurately()
    {
        const string emDailyJson = """
        {"data":{"code":"HSTECH","market":124,"klines":[
          "2026-11-27,3433.38,3637.88,3648.74,3433.38,2534040240",
          "2026-12-01,3601.83,3587.07,3617.32,3567.29,1587482992"
        ]}}
        """;
        var emDaily = EastmoneyQuoteProvider.ParseKlinePayload(DefaultPresets.HstechId, ChartPeriod.Daily, emDailyJson);
        Assert.True(emDaily.IsSupported);
        Assert.Equal("Eastmoney", emDaily.Source);
        Assert.Equal(ChartPeriod.Daily, emDaily.Period);
        Assert.Equal(2, emDaily.Bars.Count);
        Assert.Equal(new DateOnly(2026, 12, 1), emDaily.Bars[1].Date);
        Assert.Equal(3601.83m, emDaily.Bars[1].Open);
        Assert.Equal(3587.07m, emDaily.Bars[1].Close);
        Assert.Equal(3617.32m, emDaily.Bars[1].High);
        Assert.Equal(3567.29m, emDaily.Bars[1].Low);

        const string txWeeklyIndexJson = """
        {"code":0,"data":{"hkHSTECH":{"week":[
          ["2026-11-27","3443.760","3637.880","3648.740","3367.150","332677858299.000"],
          ["2026-12-01","3679.480","3587.070","3686.180","3567.290","95810096255.129"]
        ]}}}
        """;
        var txWeekly = TencentQuoteProvider.ParseKlinePayload(DefaultPresets.HstechId, "hkHSTECH", ChartPeriod.Weekly, txWeeklyIndexJson);
        Assert.True(txWeekly.IsSupported);
        Assert.Equal("Tencent", txWeekly.Source);
        Assert.Equal(2, txWeekly.Bars.Count);
        Assert.Equal(3679.480m, txWeekly.Bars[1].Open);
        Assert.Equal(3587.070m, txWeekly.Bars[1].Close);

        // Stock/ETF payloads on Tencent use "qfqday" rather than "day"
        var goldEtfId = new InstrumentId(Market.CN, AssetType.Etf, "SH518880");
        const string txQfqDayJson = """
        {"code":0,"data":{"sh518880":{"qfqday":[
          ["2026-11-30","7.499","7.442","7.504","7.416","5507507.000"],
          ["2026-12-01","7.336","7.411","7.442","7.298","6041305"]
        ]}}}
        """;
        var txQfq = TencentQuoteProvider.ParseKlinePayload(goldEtfId, "sh518880", ChartPeriod.Daily, txQfqDayJson);
        Assert.True(txQfq.IsSupported);
        Assert.Equal(2, txQfq.Bars.Count);
        Assert.Equal(7.411m, txQfq.Bars[1].Close);
    }

    [Fact]
    public async Task Aggregator_Kline_FallsBackToTencentWhenEastmoneyFails()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 1, 15, 10, 0, TimeSpan.FromHours(8)));
        var hstech = DefaultPresets.CreateDefaultWatchlist()[0];

        var emEmpty = new StubKlineProvider("Eastmoney", new KlineSeries
        {
            InstrumentId = hstech.Id,
            Period = ChartPeriod.Weekly,
            Source = "Eastmoney",
            IsSupported = false,
            StatusMessage = "empty"
        });
        var txValid = new StubKlineProvider("Tencent", new KlineSeries
        {
            InstrumentId = hstech.Id,
            Period = ChartPeriod.Weekly,
            Bars =
            [
                new KlineBar(new DateOnly(2026, 11, 27), 3443.76m, 3637.88m, 3648.74m, 3367.15m),
                new KlineBar(new DateOnly(2026, 12, 1), 3679.48m, 3587.07m, 3686.18m, 3567.29m)
            ],
            Source = "Tencent",
            IsSupported = true
        });

        var agg = new QuoteAggregatorService([emEmpty, txValid], clock, new NullLogger())
        {
            PrimaryProviderName = "Eastmoney"
        };

        var result = await agg.GetKlineAsync(hstech, ChartPeriod.Weekly);
        Assert.True(result.IsSupported);
        Assert.Equal("Tencent", result.Source);
        Assert.Equal(2, result.Bars.Count);
    }

    [Fact]
    public void TencentParsers_RejectMismatchedSymbolPayloadWithoutBlindFallback()
    {
        const string wrongIntradayJson = """
        {
          "code": 0,
          "data": {
            "sz399001": {
              "data": {
                "date": "20261201",
                "data": ["0930 10500.00 100", "0931 10510.00 200"]
              },
              "qt": {
                "sz399001": ["51", "深证成指", "399001", "10510.00", "10490.00"]
              }
            }
          }
        }
        """;
        var wrongIntraday = TencentQuoteProvider.ParseIntradayPayload(DefaultPresets.ShCompositeId, "sh000001", wrongIntradayJson);
        Assert.False(wrongIntraday.IsSupported);
        Assert.Empty(wrongIntraday.Points);

        const string wrongKlineJson = """
        {"code":0,"data":{"sz399001":{"day":[
          ["2026-11-30","10400.00","10490.00","10500.00","10380.00","1000"],
          ["2026-12-01","10500.00","10510.00","10520.00","10480.00","1200"]
        ]}}}
        """;
        var wrongKline = TencentQuoteProvider.ParseKlinePayload(DefaultPresets.ShCompositeId, "sh000001", ChartPeriod.Daily, wrongKlineJson);
        Assert.False(wrongKline.IsSupported);
        Assert.Empty(wrongKline.Bars);

        // Dot-normalized key match (us.HXC vs usHXC) must still succeed
        var hxcId = new InstrumentId(Market.US, AssetType.Index, "HXC");
        const string normalizedKlineJson = """
        {"code":0,"data":{"usHXC":{"day":[
          ["2026-12-01","5300.00","5401.53","5420.00","5290.00","1000"]
        ]}}}
        """;
        var okKline = TencentQuoteProvider.ParseKlinePayload(hxcId, "us.HXC", ChartPeriod.Daily, normalizedKlineJson);
        Assert.True(okKline.IsSupported);
        Assert.Single(okKline.Bars);
    }

    [Fact]
    public void ShanghaiBShareAndBeijingExchangeMapping_Resolves900ToShAnd920ToBj()
    {
        var shB = FundSwingCalculator.CreateHoldingFromCode("900901", "云赛B股", 5m);
        Assert.Equal(new InstrumentId(Market.CN, AssetType.Stock, "SH900901"), shB.InstrumentId);
        Assert.Equal("sh900901", shB.TencentCodeHint);
        Assert.Equal("1.900901", shB.EastmoneySecIdHint);

        var bj = FundSwingCalculator.CreateHoldingFromCode("920001", "北交测试", 5m);
        Assert.Equal(new InstrumentId(Market.CN, AssetType.Stock, "BJ920001"), bj.InstrumentId);
        Assert.Equal("bj920001", bj.TencentCodeHint);
        Assert.Equal("0.920001", bj.EastmoneySecIdHint);

        var shBInstNoHint = new Instrument { Id = new InstrumentId(Market.CN, AssetType.Stock, "900901"), Name = "云赛B股", DisplayCode = "900901" };
        var bjInstNoHint = new Instrument { Id = new InstrumentId(Market.CN, AssetType.Stock, "920001"), Name = "北交测试", DisplayCode = "920001" };
        Assert.Equal("1.900901", EastmoneyQuoteProvider.ResolveEastmoneySecId(shBInstNoHint));
        Assert.Equal("0.920001", EastmoneyQuoteProvider.ResolveEastmoneySecId(bjInstNoHint));
    }

    [Fact]
    public void YearlyKline_ParsesEastmoneyNative_TencentUsNative_AndAggregatesCnHkMonthlyToYearly()
    {
        // Eastmoney klt=106 forward-adjusted yearly K-line (must safely skip negative ancient bars)
        const string emYearlyJson = """
        {"data":{"code":"00700","market":116,"klines":[
          "2004-12-31,-41.329,-41.276,-40.946,-41.523,1668947012",
          "2025-12-31,410.000,595.000,620.000,390.000,7200000000",
          "2026-12-02,595.200,342.600,633.700,333.000,6282459760"
        ]}}
        """;
        var hkTencentId = new InstrumentId(Market.HK, AssetType.Stock, "00700");
        var emYearly = EastmoneyQuoteProvider.ParseKlinePayload(hkTencentId, ChartPeriod.Yearly, emYearlyJson);
        Assert.True(emYearly.IsSupported);
        Assert.Equal(ChartPeriod.Yearly, emYearly.Period);
        Assert.Equal(2, emYearly.Bars.Count);
        Assert.Equal(new DateOnly(2025, 12, 31), emYearly.Bars[0].Date);
        Assert.Equal(342.600m, emYearly.Bars[1].Close);

        // Tencent native US yearly payload (us.NDX)
        const string txUsYearJson = """
        {"code":0,"data":{"us.NDX":{"year":[
          ["2025-12-31","21000.00","25500.00","26100.00","19500.00","100000"],
          ["2026-12-01","25524.27","27523.77","31361.37","22841.42","314518"]
        ]}}}
        """;
        var txUsYearly = TencentQuoteProvider.ParseKlinePayload(DefaultPresets.NdxId, "us.NDX", ChartPeriod.Yearly, txUsYearJson);
        Assert.True(txUsYearly.IsSupported);
        Assert.Equal(ChartPeriod.Yearly, txUsYearly.Period);
        Assert.Equal(2, txUsYearly.Bars.Count);
        Assert.Equal(27523.77m, txUsYearly.Bars[1].Close);

        // Tencent CN/HK monthly -> yearly aggregation
        var monthly = new KlineSeries
        {
            InstrumentId = DefaultPresets.ShCompositeId,
            Period = ChartPeriod.Monthly,
            Source = "Tencent",
            IsSupported = true,
            Bars =
            [
                new KlineBar(new DateOnly(2025, 1, 27), 3300m, 3350m, 3400m, 3200m, 100m),
                new KlineBar(new DateOnly(2025, 12, 31), 3360m, 3980m, 4050m, 3310m, 250m),
                new KlineBar(new DateOnly(2026, 1, 30), 3986m, 4120m, 4258m, 3900m, 180m),
                new KlineBar(new DateOnly(2026, 12, 2), 3644m, 3655m, 3671m, 3455m, 220m)
            ]
        };
        var aggregated = TencentQuoteProvider.AggregateMonthlyToYearly(monthly);
        Assert.True(aggregated.IsSupported);
        Assert.Equal(ChartPeriod.Yearly, aggregated.Period);
        Assert.Equal(2, aggregated.Bars.Count);

        Assert.Equal(new DateOnly(2025, 12, 31), aggregated.Bars[0].Date);
        Assert.Equal(3300m, aggregated.Bars[0].Open);
        Assert.Equal(3980m, aggregated.Bars[0].Close);
        Assert.Equal(4050m, aggregated.Bars[0].High);
        Assert.Equal(3200m, aggregated.Bars[0].Low);
        Assert.Equal(350m, aggregated.Bars[0].Volume);

        Assert.Equal(new DateOnly(2026, 12, 2), aggregated.Bars[1].Date);
        Assert.Equal(3986m, aggregated.Bars[1].Open);
        Assert.Equal(3655m, aggregated.Bars[1].Close);
        Assert.Equal(4258m, aggregated.Bars[1].High);
        Assert.Equal(3455m, aggregated.Bars[1].Low);
        Assert.Equal(400m, aggregated.Bars[1].Volume);
    }

    [Fact]
    public void EastmoneyAndTencentFutures_ParseSearchQuotesAndSessionHoursAccurately()
    {
        const string searchJson = """
        {
          "QuotationCodeTable": {
            "Data": [
              {"Code":"XAU","Name":"黄金/美元","MktNum":"122","QuoteID":"122.XAU","Classify":"FORPM","SecurityTypeName":"现货"},
              {"Code":"GC00Y","Name":"COMEX黄金","MktNum":"101","QuoteID":"101.GC00Y","Classify":"UniversalFutures","SecurityTypeName":"期货"},
              {"Code":"aum","Name":"沪金主连","MktNum":"113","QuoteID":"113.aum","Classify":"Futures","SecurityTypeName":"期货"},
              {"Code":"AU9999","Name":"黄金9999","MktNum":"118","QuoteID":"118.AU9999","Classify":"SGE","SecurityTypeName":"现货"},
              {"Code":"B00Y","Name":"布伦特原油当月连续","MktNum":"112","QuoteID":"112.B00Y","Classify":"UniversalFutures","SecurityTypeName":"期货"},
              {"Code":"IFM","Name":"沪深主连","MktNum":"220","QuoteID":"220.IFM","Classify":"CFFEX","SecurityTypeName":"期货"},
              {"Code":"lcm","Name":"碳酸锂主连","MktNum":"225","QuoteID":"225.lcm","Classify":"GFEX","SecurityTypeName":"期货"}
            ]
          }
        }
        """;

        var items = EastmoneyQuoteProvider.ParseSearchPayload(searchJson);
        Assert.Equal(7, items.Count);

        var xau = items[0].Instrument;
        var gc = items[1].Instrument;
        var aum = items[2].Instrument;
        var au9999 = items[3].Instrument;

        // Canonical IDs from search MUST match DefaultPresets 1-to-1 (zero duplicate rows in search)
        Assert.Equal(DefaultPresets.LondonGoldId, xau.Id);
        Assert.Equal("hf_XAU", xau.TencentCodeHint);
        Assert.Equal("122.XAU", xau.EastmoneySecIdHint);

        Assert.Equal(DefaultPresets.ComexGoldId, gc.Id);
        Assert.Equal("hf_GC", gc.TencentCodeHint);
        Assert.Equal("101.GC00Y", gc.EastmoneySecIdHint);

        Assert.Equal(DefaultPresets.ShfeGoldId, aum.Id);
        Assert.Equal("113.aum", aum.EastmoneySecIdHint); // Must preserve lowercase aum for Eastmoney push2

        Assert.Equal(DefaultPresets.ShanghaiGold9999Id, au9999.Id);
        Assert.Equal("118.AU9999", au9999.EastmoneySecIdHint);

        // Eastmoney batch quote parsing preserves curated futures Name stably
        var catalog = DefaultPresets.CreateFullCatalog();
        var presetXau = catalog.First(i => i.Id == DefaultPresets.LondonGoldId);
        var presetAum = catalog.First(i => i.Id == DefaultPresets.ShfeGoldId);
        const string emBatchJson = """
        {"data":{"diff":[
          {"f12":"XAU","f13":122,"f14":"黄金/美元","f2":3651.98,"f3":-0.84,"f4":-30.94,"f15":3689.93,"f16":3641.46,"f17":3683.44,"f18":3682.92,"f124":1796970451},
          {"f12":"aum","f13":113,"f14":"沪金主连","f2":786.92,"f3":-3.38,"f4":-27.58,"f15":815.00,"f16":782.00,"f17":814.00,"f18":814.50,"f124":1796970451}
        ]}}
        """;
        var receivedAt = new DateTimeOffset(2026, 12, 11, 14, 28, 0, TimeSpan.FromHours(8));
        var secMap = new Dictionary<string, List<Instrument>>(StringComparer.OrdinalIgnoreCase)
        {
            ["122.XAU"] = [presetXau],
            ["113.aum"] = [presetAum]
        };
        var emQuotes = EastmoneyQuoteProvider.ParseBatchPayload(emBatchJson, secMap, receivedAt, new TradingCalendarService());
        Assert.Equal(3651.98m, emQuotes[presetXau.Id].LastPrice);
        Assert.Equal("伦敦金（现货黄金）", emQuotes[presetXau.Id].Name);
        Assert.Equal(786.92m, emQuotes[presetAum.Id].LastPrice);
        Assert.Equal(-3.38m, emQuotes[presetAum.Id].ChangePercent);

        // Tencent hf_* comma-delimited global futures backup parsing (London Gold & COMEX Gold)
        var presetGc = catalog.First(i => i.Id == DefaultPresets.ComexGoldId);
        const string txHfRaw = """
        v_hf_XAU="3651.74,-0.84,3651.74,3652.09,3689.93,3641.46,14:28:00,3682.70,3683.44,0,0,0,2026-12-11,伦敦金（现货黄金）";
        v_hf_GC="3670.93,-2.00,3671.80,3672.20,3712.60,3662.30,14:27:49,3745.80,3704.90,0,1,1,2026-12-11,纽约黄金";
        """;
        var txMap = new Dictionary<string, List<Instrument>>(StringComparer.OrdinalIgnoreCase)
        {
            ["hf_XAU"] = [presetXau],
            ["hf_GC"] = [presetGc]
        };
        var txQuotes = TencentQuoteProvider.ParseBatchPayload(txHfRaw, txMap, receivedAt, new TradingCalendarService());
        Assert.Equal(3651.74m, txQuotes[presetXau.Id].LastPrice);
        Assert.Equal(-0.84m, txQuotes[presetXau.Id].ChangePercent);
        Assert.Equal(3682.70m, txQuotes[presetXau.Id].PreviousClose);
        Assert.Equal(-30.96m, txQuotes[presetXau.Id].Change);
        Assert.Equal(DelayStatus.NearRealtime, txQuotes[presetXau.Id].DelayStatus);

        Assert.Equal(3670.93m, txQuotes[presetGc.Id].LastPrice);
        Assert.Equal(-2.00m, txQuotes[presetGc.Id].ChangePercent);
        Assert.Equal("纽约金（COMEX黄金）", txQuotes[presetGc.Id].Name);

        // Futures 24h/night session status: Fri night & Sat 03:00 Trading; Sat 10:00 & Sun & Mon 05:30 Closed
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeMarketStatus(Market.Futures, new DateTimeOffset(2026, 12, 11, 23, 30, 0, TimeSpan.FromHours(8)), true));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeMarketStatus(Market.Futures, new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.FromHours(8)), false));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeMarketStatus(Market.Futures, new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.FromHours(8)), false));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeMarketStatus(Market.Futures, new DateTimeOffset(2026, 12, 13, 15, 0, 0, TimeSpan.FromHours(8)), false));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeMarketStatus(Market.Futures, new DateTimeOffset(2026, 12, 14, 5, 30, 0, TimeSpan.FromHours(8)), true));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeMarketStatus(Market.Futures, new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.FromHours(8)), true));
    }

    [Fact]
    public async Task Aggregator_FuturesIntradayAndKline_RoutesToEastmoneyEvenWhenTencentIsPrimary()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 11, 14, 30, 0, TimeSpan.FromHours(8)));
        var xau = DefaultPresets.CreateFullCatalog().First(i => i.Id == DefaultPresets.LondonGoldId);

        var tencentNoFutures = new StubIntradayProvider("Tencent", new IntradaySeries
        {
            InstrumentId = xau.Id,
            Source = "Tencent",
            IsSupported = false
        }, ProviderCapabilities.IntradayHk | ProviderCapabilities.IntradayCn | ProviderCapabilities.IntradayUs | ProviderCapabilities.Kline);

        var eastmoneyWithFutures = new StubIntradayProvider("Eastmoney", new IntradaySeries
        {
            InstrumentId = xau.Id,
            TradingDate = new DateOnly(2026, 12, 11),
            PreviousClose = 3682.92m,
            Points =
            [
                new IntradayPoint(new DateTimeOffset(2026, 12, 11, 14, 27, 0, TimeSpan.FromHours(8)), 3651.52m),
                new IntradayPoint(new DateTimeOffset(2026, 12, 11, 14, 28, 0, TimeSpan.FromHours(8)), 3651.98m)
            ],
            Source = "Eastmoney",
            IsSupported = true
        }, ProviderCapabilities.IntradayHk | ProviderCapabilities.IntradayCn | ProviderCapabilities.IntradayUs | ProviderCapabilities.IntradayFutures | ProviderCapabilities.Kline);

        var agg = new QuoteAggregatorService([tencentNoFutures, eastmoneyWithFutures], clock, new NullLogger())
        {
            PrimaryProviderName = "Tencent"
        };

        var intraday = await agg.GetIntradayAsync(xau);
        Assert.True(intraday.IsSupported);
        Assert.Equal("Eastmoney", intraday.Source);
        Assert.Equal(2, intraday.Points.Count);
    }

    [Fact]
    public void FuturesMarketStatus_SplitsShfeSgeAndCmeSessionsAccuratelyAtSaturday0300AndBoundaries()
    {
        var calendar = new TradingCalendarService();
        var catalog = DefaultPresets.CreateFullCatalog();
        var xau = catalog.First(i => i.Id == DefaultPresets.LondonGoldId);        // 122.XAU (Global Spot)
        var comex = catalog.First(i => i.Id == DefaultPresets.ComexGoldId);       // 101.GC00Y (CME)
        var shfeAu = catalog.First(i => i.Id == DefaultPresets.ShfeGoldId);       // 113.aum (SHFE 21:00-02:30)
        var sgeAu9999 = catalog.First(i => i.Id == DefaultPresets.ShanghaiGold9999Id); // 118.AU9999 (SGE 20:00-02:30)
        var sgeShau = catalog.First(i => i.Id.Code == "SHAU");                    // 118.SHAU (daytime only)
        var shfeCu = new Instrument { Id = new(Market.Futures, AssetType.Futures, "CUM"), Name = "沪铜主连", DisplayCode = "CUM", EastmoneySecIdHint = "113.cum" };
        var dceIron = new Instrument { Id = new(Market.Futures, AssetType.Futures, "IM"), Name = "铁矿石主连", DisplayCode = "IM", EastmoneySecIdHint = "114.im" };

        // 1. Key scenario: Saturday 03:00 CST (2026-12-12 03:00 +08:00 == Fri 14:00 EST)
        // SHFE 沪金 and SGE Au99.99 closed at 02:30 -> MUST be Closed; COMEX & London Gold still open -> Trading!
        var sat0300 = new DateTimeOffset(2026, 12, 12, 3, 0, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, sat0300, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(sgeAu9999, sat0300, calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(comex, sat0300, calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(xau, sat0300, calendar));

        // Verify Eastmoney batch quote parsing at Saturday 03:00 CST reflects Closed/EndOfDay for SHFE & SGE vs Trading for COMEX
        const string sat0300Json = """
        {"data":{"diff":[
          {"f12":"aum","f13":113,"f14":"沪金主连","f2":786.92,"f3":-3.38,"f4":-27.58,"f18":814.50,"f124":1797013800},
          {"f12":"AU9999","f13":118,"f14":"黄金9999","f2":785.00,"f3":-3.21,"f4":-26.01,"f18":811.01,"f124":1797013800},
          {"f12":"GC00Y","f13":101,"f14":"COMEX黄金","f2":3672.20,"f3":-1.96,"f4":-73.60,"f18":3745.80,"f124":1797015590}
        ]}}
        """;
        var secMap = new Dictionary<string, List<Instrument>>(StringComparer.OrdinalIgnoreCase)
        {
            ["113.aum"] = [shfeAu],
            ["118.AU9999"] = [sgeAu9999],
            ["101.GC00Y"] = [comex]
        };
        var satQuotes = EastmoneyQuoteProvider.ParseBatchPayload(sat0300Json, secMap, sat0300, calendar);
        Assert.Equal(MarketStatus.Closed, satQuotes[shfeAu.Id].MarketStatus);
        Assert.Equal(DelayStatus.EndOfDay, satQuotes[shfeAu.Id].DelayStatus);
        Assert.Equal(MarketStatus.Closed, satQuotes[sgeAu9999.Id].MarketStatus);
        Assert.Equal(DelayStatus.EndOfDay, satQuotes[sgeAu9999.Id].DelayStatus);
        Assert.Equal(MarketStatus.Trading, satQuotes[comex.Id].MarketStatus);

        // 2. Saturday 02:15 CST: SHFE gold & SGE Au99.99 Friday night session still active; SHFE copper (01:00) & DCE (23:00) closed
        var sat0215 = new DateTimeOffset(2026, 12, 12, 2, 15, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, sat0215, calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(sgeAu9999, sat0215, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeCu, sat0215, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(dceIron, sat0215, calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(comex, sat0215, calendar));

        // 3. Weekday session boundaries: lunch break 12:00, 15:15 (SGE still open till 15:30 vs SHFE closed at 15:00), 20:30 (SGE night open vs SHFE opens 21:00)
        var fri1200 = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.LunchBreak, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, fri1200, calendar));
        Assert.Equal(MarketStatus.LunchBreak, ChinaTimeHelper.ComputeInstrumentMarketStatus(sgeAu9999, fri1200, calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(comex, fri1200, calendar));

        var fri1515 = new DateTimeOffset(2026, 12, 11, 15, 15, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, fri1515, calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(sgeAu9999, fri1515, calendar));

        var fri2030 = new DateTimeOffset(2026, 12, 11, 20, 30, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(sgeAu9999, fri2030, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, fri2030, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(sgeShau, fri2030, calendar));

        // 4. China National Day holiday (2026-10-01) & eve night (2026-09-30 21:30): domestic closed, COMEX & London Gold open
        var cnHolidayEveNight = new DateTimeOffset(2026, 9, 30, 21, 30, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, cnHolidayEveNight, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(sgeAu9999, cnHolidayEveNight, calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(comex, cnHolidayEveNight, calendar));

        // 5. CME daily maintenance break (Wed 17:30 EST == Thu 06:30 CST) & US Summer DST close (Fri 17:15 EDT == Sat 05:15 CST)
        var cmeBreak = new DateTimeOffset(2026, 12, 10, 6, 30, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(comex, cmeBreak, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(xau, cmeBreak, calendar));

        var summerSat0515 = new DateTimeOffset(2026, 7, 18, 5, 15, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(comex, summerSat0515, calendar));
    }

    [Fact]
    public void FuturesMarketStatus_SplitsMorningSessionBreak_IneByProduct_CffexByType_AndIceBrentSchedule()
    {
        var calendar = new TradingCalendarService();
        var shfeAu = new Instrument { Id = new(Market.Futures, AssetType.Futures, "AUM"), Name = "沪金主连", DisplayCode = "AUM", EastmoneySecIdHint = "113.aum" };
        var sgeAu = new Instrument { Id = new(Market.Futures, AssetType.Spot, "AU9999"), Name = "黄金9999", DisplayCode = "AU9999", EastmoneySecIdHint = "118.AU9999" };
        var ineSc = new Instrument { Id = new(Market.Futures, AssetType.Futures, "SCM"), Name = "原油主连", DisplayCode = "SCM", EastmoneySecIdHint = "142.scm" };
        var ineBc = new Instrument { Id = new(Market.Futures, AssetType.Futures, "BC2701"), Name = "国际铜2701", DisplayCode = "BC2701", EastmoneySecIdHint = "142.bc2701" };
        var ineLu = new Instrument { Id = new(Market.Futures, AssetType.Futures, "LU2701"), Name = "低硫燃料油2701", DisplayCode = "LU2701", EastmoneySecIdHint = "142.lu2701" };
        var ineEc = new Instrument { Id = new(Market.Futures, AssetType.Futures, "EC2704"), Name = "集运欧线2704", DisplayCode = "EC2704", EastmoneySecIdHint = "142.ec2704" };
        var cffexIf = new Instrument { Id = new(Market.Futures, AssetType.Futures, "IFM"), Name = "沪深主连", DisplayCode = "IFM", EastmoneySecIdHint = "220.IFM" };
        var cffexT = new Instrument { Id = new(Market.Futures, AssetType.Futures, "TM"), Name = "十债主连", DisplayCode = "TM", EastmoneySecIdHint = "220.TM" };
        var iceBrent = new Instrument { Id = new(Market.Futures, AssetType.Futures, "B00Y"), Name = "布伦特原油", DisplayCode = "B00Y", EastmoneySecIdHint = "112.B00Y" };
        var comex = new Instrument { Id = new(Market.Futures, AssetType.Futures, "GC00Y"), Name = "COMEX黄金", DisplayCode = "GC00Y", EastmoneySecIdHint = "101.GC00Y" };

        // 1. 2026-12-17 CST morning intermission 10:15-10:30 for SHFE/INE (SessionBreak), NOT for SGE/CFFEX
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, new DateTimeOffset(2026, 12, 17, 10, 14, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.SessionBreak, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, new DateTimeOffset(2026, 12, 17, 10, 15, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.SessionBreak, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, new DateTimeOffset(2026, 12, 17, 10, 20, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(shfeAu, new DateTimeOffset(2026, 12, 17, 10, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.SessionBreak, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineBc, new DateTimeOffset(2026, 12, 17, 10, 20, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(sgeAu, new DateTimeOffset(2026, 12, 17, 10, 20, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(cffexIf, new DateTimeOffset(2026, 12, 17, 10, 20, 0, TimeSpan.FromHours(8)), calendar));

        // CFFEX equity index closes at 15:00 while treasury futures trade until 15:15
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(cffexIf, new DateTimeOffset(2026, 12, 17, 15, 10, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(cffexT, new DateTimeOffset(2026, 12, 17, 15, 10, 0, TimeSpan.FromHours(8)), calendar));

        // 2. INE split by product on 2026-12-16/17:
        //    SC -> 02:30, BC -> 01:00, LU -> 23:00, EC -> daytime only
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineBc, new DateTimeOffset(2026, 12, 17, 0, 55, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineBc, new DateTimeOffset(2026, 12, 17, 1, 30, 0, TimeSpan.FromHours(8)), calendar));

        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineLu, new DateTimeOffset(2026, 12, 16, 22, 55, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineLu, new DateTimeOffset(2026, 12, 16, 23, 5, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineLu, new DateTimeOffset(2026, 12, 17, 0, 30, 0, TimeSpan.FromHours(8)), calendar));

        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineSc, new DateTimeOffset(2026, 12, 17, 2, 15, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineSc, new DateTimeOffset(2026, 12, 17, 2, 35, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineEc, new DateTimeOffset(2026, 12, 16, 21, 30, 0, TimeSpan.FromHours(8)), calendar));

        // 3. ICE Brent Crude (112.B00Y) winter EST & summer EDT daily break (18:00-20:00 ET) vs CME (17:00-18:00 ET)
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 12, 17, 6, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(comex, new DateTimeOffset(2026, 12, 17, 6, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 12, 17, 6, 55, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 12, 17, 7, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(comex, new DateTimeOffset(2026, 12, 17, 7, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 12, 17, 9, 5, 0, TimeSpan.FromHours(8)), calendar));

        // Winter Friday close (18:00 EST == Sat 07:00 CST) vs Sunday open (18:00 EST == Mon 07:00 CST)
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 12, 19, 6, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 12, 19, 7, 5, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 12, 14, 6, 55, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 12, 14, 7, 5, 0, TimeSpan.FromHours(8)), calendar));

        // Summer EDT (18:00-20:00 EDT == 06:00-08:00 CST)
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 7, 16, 5, 55, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 7, 16, 6, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 7, 16, 8, 5, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(iceBrent, new DateTimeOffset(2026, 7, 18, 6, 5, 0, TimeSpan.FromHours(8)), calendar));

        // 4. Pre-holiday eve night (2026-09-30 21:30 & post-midnight 2026-10-01 00:30): domestic INE/SHFE suspended
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineBc, new DateTimeOffset(2026, 9, 30, 21, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineBc, new DateTimeOffset(2026, 10, 1, 0, 30, 0, TimeSpan.FromHours(8)), calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(ineSc, new DateTimeOffset(2026, 10, 1, 1, 30, 0, TimeSpan.FromHours(8)), calendar));
    }

    [Fact]
    public void EastmoneyParseIntradayPayload_CrossDayFutures_PreservesPointTimestampsAndComputesTradingDate()
    {
        const string crossDayShfeJson = """
        {
          "data": {
            "preClose": 796.96,
            "trends": [
              "2026-12-16 21:00,792.50,792.50,792.50,792.50,0,0.00,792.500",
              "2026-12-17 10:00,795.30,795.40,795.50,795.22,317,252129000.00,794.120"
            ]
          }
        }
        """;

        var crossSeries = EastmoneyQuoteProvider.ParseIntradayPayload(DefaultPresets.ShfeGoldId, crossDayShfeJson);
        Assert.True(crossSeries.IsSupported);
        Assert.Equal(2, crossSeries.Points.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 21, 0, 0, TimeSpan.FromHours(8)), crossSeries.Points[0].Timestamp);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.FromHours(8)), crossSeries.Points[1].Timestamp);
        // Must NOT blindly treat first night-session calendar date (2026-12-16) as TradingDate
        Assert.Equal(new DateOnly(2026, 12, 17), crossSeries.TradingDate);

        // Friday-night-only crossing into Saturday early morning: do not claim Friday or Saturday as TradingDate
        const string friNightJson = """
        {
          "data": {
            "preClose": 796.96,
            "trends": [
              "2026-12-11 21:00,792.50,792.50,792.50,792.50,0,0.00,792.500",
              "2026-12-12 02:30,790.00,790.10,790.50,789.80,100,100000.00,791.000"
            ]
          }
        }
        """;
        var friSeries = EastmoneyQuoteProvider.ParseIntradayPayload(DefaultPresets.ShfeGoldId, friNightJson);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 21, 0, 0, TimeSpan.FromHours(8)), friSeries.Points[0].Timestamp);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 2, 30, 0, TimeSpan.FromHours(8)), friSeries.Points[1].Timestamp);
        Assert.Null(friSeries.TradingDate);

        // Same-day CN session retains same-day TradingDate
        const string sameDayCnJson = """
        {
          "data": {
            "preClose": 3400.00,
            "trends": [
              "2026-12-17 09:30,3405.00,3405.00,3405.00,3405.00,10,1000.00,3405.00",
              "2026-12-17 15:00,3420.00,3420.00,3420.00,3420.00,20,2000.00,3412.00"
            ]
          }
        }
        """;
        var cnSeries = EastmoneyQuoteProvider.ParseIntradayPayload(DefaultPresets.ShCompositeId, sameDayCnJson);
        Assert.Equal(new DateOnly(2026, 12, 17), cnSeries.TradingDate);
    }

    [Fact]
    public void FuturesMarketStatus_ShfeOffsetPaperHasNightSession_AndCffexTreasuryContinuousContractsTradeUntil1515()
    {
        var calendar = new TradingCalendarService();
        static Instrument MakeFut(string secId)
        {
            var code = secId[(secId.IndexOf('.') + 1)..].ToUpperInvariant();
            return new Instrument
            {
                Id = new(Market.Futures, AssetType.Futures, code),
                Name = code,
                DisplayCode = code,
                EastmoneySecIdHint = secId
            };
        }

        // 1. SHFE Offset Printing Paper (OP) has 21:00-23:00 night session; Wire Rod (WR) stays daytime-only
        var opMain = MakeFut("113.opm");
        var opContract = MakeFut("113.op2701");
        var wrMain = MakeFut("113.wrm");
        var wrContract = MakeFut("113.wr2705");

        var thu2130 = new DateTimeOffset(2026, 12, 17, 21, 30, 0, TimeSpan.FromHours(8));
        var thu2305 = new DateTimeOffset(2026, 12, 17, 23, 5, 0, TimeSpan.FromHours(8));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(opMain, thu2130, calendar));
        Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(opContract, thu2130, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(opMain, thu2305, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(wrMain, thu2130, calendar));
        Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(wrContract, thu2130, calendar));

        // 2. CFFEX Treasury futures (main, quarterly continuous *S0/*S1, specific month) trade until 15:15
        string[] treasurySecIds =
        [
            "220.TM", "220.TFM", "220.TSM", "220.TLM",
            "220.TFS0", "220.TLS0", "220.TSS0", "220.TS0",
            "220.T2703", "220.TF2703", "220.TS2703", "220.TL2703"
        ];
        var thu1455 = new DateTimeOffset(2026, 12, 17, 14, 55, 0, TimeSpan.FromHours(8));
        var thu1510 = new DateTimeOffset(2026, 12, 17, 15, 10, 0, TimeSpan.FromHours(8));
        var thu1516 = new DateTimeOffset(2026, 12, 17, 15, 16, 0, TimeSpan.FromHours(8));

        foreach (var secId in treasurySecIds)
        {
            var inst = MakeFut(secId);
            Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(inst, thu1510, calendar));
            Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(inst, thu1516, calendar));
            Assert.Equal(secId, inst.EastmoneySecIdHint); // Original quote request hint preserved untouched
        }

        // 3. CFFEX Equity index futures (main, quarterly continuous, specific month) close at 15:00
        string[] indexSecIds =
        [
            "220.IFM", "220.IHM", "220.ICM", "220.IMM",
            "220.IFS0", "220.IHS0", "220.ICS0", "220.IMS0",
            "220.IF2612", "220.IM2612"
        ];
        foreach (var secId in indexSecIds)
        {
            var inst = MakeFut(secId);
            Assert.Equal(MarketStatus.Trading, ChinaTimeHelper.ComputeInstrumentMarketStatus(inst, thu1455, calendar));
            Assert.Equal(MarketStatus.Closed, ChinaTimeHelper.ComputeInstrumentMarketStatus(inst, thu1510, calendar));
            Assert.Equal(secId, inst.EastmoneySecIdHint);
        }
    }

    private sealed class StubKlineProvider(string name, KlineSeries series) : IQuoteProvider
    {
        public string Name => name;
        public ProviderCapabilities Capabilities => ProviderCapabilities.Kline;
        public Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<InstrumentId, Quote>>(new Dictionary<InstrumentId, Quote>());
        public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken cancellationToken = default) =>
            Task.FromResult(new IntradaySeries { InstrumentId = instrument.Id, Source = Name, IsSupported = false });
        public Task<KlineSeries> GetKlineAsync(Instrument instrument, ChartPeriod period, int count = 80, CancellationToken cancellationToken = default) =>
            Task.FromResult(series);
    }

    private sealed class StubIntradayProvider(
        string name,
        IntradaySeries series,
        ProviderCapabilities capabilities = ProviderCapabilities.IntradayHk | ProviderCapabilities.IntradayCn | ProviderCapabilities.IntradayUs) : IQuoteProvider
    {
        public string Name => name;
        public ProviderCapabilities Capabilities => capabilities;
        public Task<IReadOnlyDictionary<InstrumentId, Quote>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<InstrumentId, Quote>>(new Dictionary<InstrumentId, Quote>());
        public Task<IReadOnlyList<SearchResultItem>> SearchAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SearchResultItem>>(Array.Empty<SearchResultItem>());
        public Task<IntradaySeries> GetIntradayAsync(Instrument instrument, CancellationToken cancellationToken = default) =>
            Task.FromResult(series);
    }
}
