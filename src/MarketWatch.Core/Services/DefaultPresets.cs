using MarketWatch.Core.Models;

namespace MarketWatch.Core.Services;

public static class DefaultPresets
{
    public static readonly InstrumentId HstechId = new(Market.HK, AssetType.Index, "HSTECH");
    public static readonly InstrumentId HsiId = new(Market.HK, AssetType.Index, "HSI");
    public static readonly InstrumentId HsceiId = new(Market.HK, AssetType.Index, "HSCEI");
    public static readonly InstrumentId ShCompositeId = new(Market.CN, AssetType.Index, "SH000001");
    public static readonly InstrumentId NdxId = new(Market.US, AssetType.Index, "NDX");
    public static readonly InstrumentId QqqId = new(Market.US, AssetType.Etf, "QQQ");
    public static readonly InstrumentId LondonGoldId = new(Market.Futures, AssetType.Spot, "XAU");
    public static readonly InstrumentId ComexGoldId = new(Market.Futures, AssetType.Futures, "GC00Y");
    public static readonly InstrumentId ShfeGoldId = new(Market.Futures, AssetType.Futures, "AUM");
    public static readonly InstrumentId ShanghaiGold9999Id = new(Market.Futures, AssetType.Spot, "AU9999");

    public static List<Instrument> CreateDefaultWatchlist() =>
    [
        new()
        {
            Id = HstechId,
            Name = "恒生科技指数",
            DisplayCode = "HSTECH",
            Currency = "HKD",
            TencentCodeHint = "hkHSTECH",
            EastmoneySecIdHint = "124.HSTECH"
        },
        new()
        {
            Id = HsiId,
            Name = "恒生指数",
            DisplayCode = "HSI",
            Currency = "HKD",
            TencentCodeHint = "hkHSI",
            EastmoneySecIdHint = "100.HSI"
        },
        new()
        {
            Id = ShCompositeId,
            Name = "上证指数",
            DisplayCode = "SH 000001",
            Currency = "CNY",
            TencentCodeHint = "sh000001",
            EastmoneySecIdHint = "1.000001"
        },
        new()
        {
            Id = NdxId,
            Name = "纳斯达克100",
            DisplayCode = "NDX",
            Currency = "USD",
            TencentCodeHint = "us.NDX",
            EastmoneySecIdHint = "100.NDX100"
        },
        new()
        {
            Id = QqqId,
            Name = "纳指100ETF-QQQ",
            DisplayCode = "QQQ",
            Currency = "USD",
            TencentCodeHint = "usQQQ",
            EastmoneySecIdHint = "105.QQQ"
        }
    ];

    public static IReadOnlyList<Instrument> CreateFullCatalog() =>
    [
        // HK Indices
        new() { Id = HstechId, Name = "恒生科技指数", DisplayCode = "HSTECH", Currency = "HKD", TencentCodeHint = "hkHSTECH", EastmoneySecIdHint = "124.HSTECH" },
        new() { Id = HsiId, Name = "恒生指数", DisplayCode = "HSI", Currency = "HKD", TencentCodeHint = "hkHSI", EastmoneySecIdHint = "100.HSI" },
        new() { Id = HsceiId, Name = "国企指数", DisplayCode = "HSCEI", Currency = "HKD", TencentCodeHint = "hkHSCEI", EastmoneySecIdHint = "100.HSCEI" },
        // HK Stocks
        new() { Id = new(Market.HK, AssetType.Stock, "00700"), Name = "腾讯控股", DisplayCode = "00700", Currency = "HKD", TencentCodeHint = "hk00700", EastmoneySecIdHint = "116.00700" },
        new() { Id = new(Market.HK, AssetType.Stock, "01810"), Name = "小米集团-W", DisplayCode = "01810", Currency = "HKD", TencentCodeHint = "hk01810", EastmoneySecIdHint = "116.01810" },
        new() { Id = new(Market.HK, AssetType.Stock, "09988"), Name = "阿里巴巴-W", DisplayCode = "09988", Currency = "HKD", TencentCodeHint = "hk09988", EastmoneySecIdHint = "116.09988" },
        // CN Indices
        new() { Id = ShCompositeId, Name = "上证指数", DisplayCode = "SH 000001", Currency = "CNY", TencentCodeHint = "sh000001", EastmoneySecIdHint = "1.000001" },
        new() { Id = new(Market.CN, AssetType.Index, "SZ399001"), Name = "深证成指", DisplayCode = "SZ 399001", Currency = "CNY", TencentCodeHint = "sz399001", EastmoneySecIdHint = "0.399001" },
        new() { Id = new(Market.CN, AssetType.Index, "SZ399006"), Name = "创业板指", DisplayCode = "SZ 399006", Currency = "CNY", TencentCodeHint = "sz399006", EastmoneySecIdHint = "0.399006" },
        new() { Id = new(Market.CN, AssetType.Index, "SH000300"), Name = "沪深300", DisplayCode = "SH 000300", Currency = "CNY", TencentCodeHint = "sh000300", EastmoneySecIdHint = "1.000300" },
        // CN Stocks & ETFs
        new() { Id = new(Market.CN, AssetType.Stock, "SH600519"), Name = "贵州茅台", DisplayCode = "SH 600519", Currency = "CNY", TencentCodeHint = "sh600519", EastmoneySecIdHint = "1.600519" },
        new() { Id = new(Market.CN, AssetType.Etf, "SH513130"), Name = "恒生科技ETF华泰柏瑞", DisplayCode = "SH 513130", Currency = "CNY", TencentCodeHint = "sh513130", EastmoneySecIdHint = "1.513130" },
        new() { Id = new(Market.CN, AssetType.Etf, "SH513180"), Name = "恒生科技ETF华夏", DisplayCode = "SH 513180", Currency = "CNY", TencentCodeHint = "sh513180", EastmoneySecIdHint = "1.513180" },
        new() { Id = new(Market.CN, AssetType.Etf, "SH518880"), Name = "黄金ETF华安", DisplayCode = "SH 518880", Currency = "CNY", TencentCodeHint = "sh518880", EastmoneySecIdHint = "1.518880" },
        new() { Id = new(Market.CN, AssetType.Etf, "SZ159937"), Name = "黄金ETF博时", DisplayCode = "SZ 159937", Currency = "CNY", TencentCodeHint = "sz159937", EastmoneySecIdHint = "0.159937" },
        // US Indices
        new() { Id = NdxId, Name = "纳斯达克100", DisplayCode = "NDX", Currency = "USD", TencentCodeHint = "us.NDX", EastmoneySecIdHint = "100.NDX100" },
        new() { Id = new(Market.US, AssetType.Index, "SPX"), Name = "标普500", DisplayCode = "SPX", Currency = "USD", TencentCodeHint = "us.INX", EastmoneySecIdHint = "100.SPX" },
        new() { Id = new(Market.US, AssetType.Index, "DJI"), Name = "道琼斯", DisplayCode = "DJI", Currency = "USD", TencentCodeHint = "us.DJI", EastmoneySecIdHint = "100.DJIA" },
        new() { Id = new(Market.US, AssetType.Index, "HXC"), Name = "纳斯达克中国金龙指数", DisplayCode = "HXC", Currency = "USD", TencentCodeHint = "us.HXC", EastmoneySecIdHint = "251.HXC" },
        new() { Id = new(Market.US, AssetType.Index, "SOX"), Name = "费城半导体指数", DisplayCode = "SOX", Currency = "USD", TencentCodeHint = "us.SOX", EastmoneySecIdHint = "251.SOX" },
        // US Stocks & ETFs
        new() { Id = new(Market.US, AssetType.Stock, "NVDA"), Name = "英伟达", DisplayCode = "NVDA", Currency = "USD", TencentCodeHint = "usNVDA", EastmoneySecIdHint = "105.NVDA" },
        new() { Id = new(Market.US, AssetType.Stock, "AAPL"), Name = "苹果", DisplayCode = "AAPL", Currency = "USD", TencentCodeHint = "usAAPL", EastmoneySecIdHint = "105.AAPL" },
        new() { Id = QqqId, Name = "纳指100ETF-QQQ", DisplayCode = "QQQ", Currency = "USD", TencentCodeHint = "usQQQ", EastmoneySecIdHint = "105.QQQ" },
        // Futures & Precious Metals (London Gold, COMEX Gold, Shanghai Gold, Silver, Crude Oil)
        new() { Id = LondonGoldId, Name = "伦敦金（现货黄金）", DisplayCode = "XAU", Currency = "USD", TencentCodeHint = "hf_XAU", EastmoneySecIdHint = "122.XAU" },
        new() { Id = ComexGoldId, Name = "纽约金（COMEX黄金）", DisplayCode = "COMEX GC", Currency = "USD", TencentCodeHint = "hf_GC", EastmoneySecIdHint = "101.GC00Y" },
        new() { Id = ShfeGoldId, Name = "沪金主连（上期所）", DisplayCode = "SHFE AU", Currency = "CNY", EastmoneySecIdHint = "113.aum" },
        new() { Id = ShanghaiGold9999Id, Name = "上海金（Au99.99现货）", DisplayCode = "Au99.99", Currency = "CNY", EastmoneySecIdHint = "118.AU9999" },
        new() { Id = new(Market.Futures, AssetType.Spot, "SHAU"), Name = "上海金基准（SHAU）", DisplayCode = "SHAU", Currency = "CNY", EastmoneySecIdHint = "118.SHAU" },
        new() { Id = new(Market.Futures, AssetType.Spot, "AUTD"), Name = "黄金T+D（上金所）", DisplayCode = "Au(T+D)", Currency = "CNY", EastmoneySecIdHint = "118.AUTD" },
        new() { Id = new(Market.Futures, AssetType.Spot, "XAG"), Name = "伦敦银（现货白银）", DisplayCode = "XAG", Currency = "USD", TencentCodeHint = "hf_XAG", EastmoneySecIdHint = "122.XAG" },
        new() { Id = new(Market.Futures, AssetType.Futures, "SI00Y"), Name = "纽约银（COMEX白银）", DisplayCode = "COMEX SI", Currency = "USD", TencentCodeHint = "hf_SI", EastmoneySecIdHint = "101.SI00Y" },
        new() { Id = new(Market.Futures, AssetType.Futures, "AGM"), Name = "沪银主连（上期所）", DisplayCode = "SHFE AG", Currency = "CNY", EastmoneySecIdHint = "113.agm" },
        new() { Id = new(Market.Futures, AssetType.Futures, "CL00Y"), Name = "WTI原油（NYMEX）", DisplayCode = "WTI CL", Currency = "USD", TencentCodeHint = "hf_CL", EastmoneySecIdHint = "102.CL00Y" },
        new() { Id = new(Market.Futures, AssetType.Futures, "B00Y"), Name = "布伦特原油主连", DisplayCode = "BRENT", Currency = "USD", TencentCodeHint = "hf_OIL", EastmoneySecIdHint = "112.B00Y" }
    ];

    public static List<ReminderRule> CreateDefaultReminderRules() =>
    [
        new()
        {
            Id = "hstech-1430",
            Name = "恒生科技基金交易提醒",
            TargetInstrumentId = HstechId,
            TriggerTime = new TimeOnly(14, 30),
            CutoffTime = new TimeOnly(15, 0),
            RepeatMode = RepeatMode.FundTradingDays,
            Strength = ReminderStrength.Normal,
            IsEnabled = true,
            AllowFullScreenOverlay = false,
            AllowSound = false
        },
        new()
        {
            Id = "hstech-1445",
            Name = "恒生科技基金交易提醒",
            TargetInstrumentId = HstechId,
            TriggerTime = new TimeOnly(14, 45),
            CutoffTime = new TimeOnly(15, 0),
            RepeatMode = RepeatMode.FundTradingDays,
            Strength = ReminderStrength.Normal,
            IsEnabled = true,
            AllowFullScreenOverlay = false,
            AllowSound = false
        },
        new()
        {
            Id = "hstech-1455",
            Name = "恒生科技基金交易提醒",
            TargetInstrumentId = HstechId,
            TriggerTime = new TimeOnly(14, 55),
            CutoffTime = new TimeOnly(15, 0),
            RepeatMode = RepeatMode.FundTradingDays,
            Strength = ReminderStrength.Strong,
            IsEnabled = true,
            AllowFullScreenOverlay = false,
            AllowSound = false
        }
    ];

    public static AppSettings CreateDefaultSettings() => new()
    {
        Watchlist = CreateDefaultWatchlist(),
        ReminderRules = CreateDefaultReminderRules(),
        PriceAlerts = new(),
        RefreshIntervalSeconds = 10,
        ThemeMode = ThemeMode.Dark,
        ColorScheme = ColorScheme.ChinaRedUpGreenDown,
        MinimizeToTray = true,
        CloseToTray = true,
        TopMostMainWindow = false,
        EnableAnimations = true,
        EnableReminderSound = false,
        EnableFullScreenOverlayForStrong = false,
        AutoStartEnabled = false,
        DefaultCalendarMode = RepeatMode.FundTradingDays,
        PrimaryProvider = "Eastmoney"
    };
}
