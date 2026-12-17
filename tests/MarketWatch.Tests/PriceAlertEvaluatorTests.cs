using MarketWatch.Core.Models;
using MarketWatch.Core.Services;
using Xunit;

namespace MarketWatch.Tests;

public sealed class PriceAlertEvaluatorTests
{
    private static Quote MakeQuote(decimal? price, decimal? pct, DateTimeOffset now, DelayStatus delay = DelayStatus.NearRealtime, string? err = null) =>
        new()
        {
            InstrumentId = DefaultPresets.HstechId,
            Name = "恒生科技指数",
            LastPrice = price,
            ChangePercent = pct,
            QuoteTime = now.AddSeconds(-5),
            ReceivedAt = now,
            Source = "Tencent",
            MarketStatus = MarketStatus.Trading,
            DelayStatus = delay,
            Error = err
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FutureTimestamps_NeverTriggerOrBlockLaterCrossing(bool futureExchangeTime)
    {
        var evaluator = new PriceAlertEvaluator();
        var rule = new PriceAlertRule { InstrumentId = DefaultPresets.HstechId };
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<PriceAlertRecord> Evaluate(Quote q) =>
            evaluator.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = q }, now);
        Assert.Empty(Evaluate(MakeQuote(100m, 0m, now)));
        var normal = MakeQuote(97m, -3m, now) with { QuoteTime = now, MarketStatus = MarketStatus.Closed };
        Quote Ahead(TimeSpan skew) => futureExchangeTime
            ? normal with { QuoteTime = now + skew }
            : normal with { ReceivedAt = now + skew };
        Assert.True(PriceAlertEvaluator.IsQuoteFreshForAlert(Ahead(TimeSpan.FromMinutes(2)), now));
        Assert.False(PriceAlertEvaluator.IsQuoteFreshForAlert(Ahead(TimeSpan.FromSeconds(121)), now));
        Assert.Empty(Evaluate(Ahead(TimeSpan.FromHours(2))));
        Assert.Single(Evaluate(normal));
    }

    [Fact]
    public void CrossBelow_TriggersOnce_RespectsRearmAndCooldown()
    {
        var eval = new PriceAlertEvaluator();
        var rule = new PriceAlertRule
        {
            Id = "r1",
            InstrumentId = DefaultPresets.HstechId,
            InstrumentName = "恒生科技指数",
            Metric = AlertMetric.ChangePercent,
            Direction = AlertDirection.CrossBelow,
            Threshold = -2.0m,
            CooldownMinutes = 5,
            IsEnabled = true
        };
        var t0 = DateTimeOffset.UtcNow;

        // Tick 1: -1.5% (baseline observation)
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3400, -1.5m, t0) }, t0));

        // Tick 2: -2.1% -> crosses below -2.0%, triggers!
        var t1 = t0.AddSeconds(10);
        var fired = eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3380, -2.1m, t1) }, t1);
        Assert.Single(fired);
        Assert.Equal(-2.1m, fired[0].ActualValue);

        // Tick 3: still -2.5% -> needs re-arm, must NOT spam
        var t2 = t1.AddSeconds(10);
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3360, -2.5m, t2) }, t2));

        // Tick 4: bounces to -1.8% (re-arms), then drops to -2.2% within 5-min cooldown -> suppressed by cooldown
        var t3 = t2.AddMinutes(1);
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3390, -1.8m, t3) }, t3));
        var t4 = t3.AddSeconds(20);
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3375, -2.2m, t4) }, t4));

        // Tick 5: after cooldown expires (6 min later), bounces to -1.7% then crosses below -2.0% -> triggers again!
        var t5 = t1.AddMinutes(6);
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3395, -1.7m, t5) }, t5));
        var t6 = t5.AddSeconds(15);
        var firedAgain = eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3370, -2.3m, t6) }, t6);
        Assert.Single(firedAgain);
    }

    [Fact]
    public void StaleOrErroredQuotes_NeverTriggerAlerts()
    {
        var eval = new PriceAlertEvaluator();
        var rule = new PriceAlertRule
        {
            Id = "r2",
            InstrumentId = DefaultPresets.HstechId,
            InstrumentName = "恒生科技指数",
            Metric = AlertMetric.Price,
            Direction = AlertDirection.CrossAbove,
            Threshold = 3500m,
            CooldownMinutes = 1,
            IsEnabled = true
        };
        var t0 = DateTimeOffset.UtcNow;

        // Baseline 3450
        eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3450, 0m, t0) }, t0);

        // Stale quote at 3550 -> MUST NOT trigger
        var t1 = t0.AddSeconds(10);
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3550, 2m, t1, DelayStatus.Stale) }, t1));

        // Errored quote at 3550 -> MUST NOT trigger
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = MakeQuote(3550, 2m, t1, DelayStatus.NearRealtime, "网络失败") }, t1));

        // Old ReceivedAt (> 3 min) -> MUST NOT trigger
        var staleReceived = MakeQuote(3550, 2m, t1.AddMinutes(-5));
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = staleReceived }, t1));
    }

    [Fact]
    public void ProviderFailover_OutOfOrderOlderQuoteTime_NeverTriggersFalseCrossing()
    {
        var eval = new PriceAlertEvaluator();
        var rule = new PriceAlertRule
        {
            Id = "r-order",
            InstrumentId = DefaultPresets.HstechId,
            InstrumentName = "恒生科技指数",
            Metric = AlertMetric.ChangePercent,
            Direction = AlertDirection.CrossBelow,
            Threshold = 0.5m,
            CooldownMinutes = 1,
            IsEnabled = true
        };

        var t0 = new DateTimeOffset(2026, 11, 27, 1, 35, 0, TimeSpan.Zero); // 09:35 CST
        // Fresh near-realtime Eastmoney tick: QuoteTime 09:34:55, +1.2%
        var qNew = new Quote
        {
            InstrumentId = DefaultPresets.HstechId,
            Name = "恒生科技指数",
            LastPrice = 3460m,
            ChangePercent = 1.2m,
            QuoteTime = t0.AddSeconds(-5),
            ReceivedAt = t0,
            Source = "Eastmoney",
            MarketStatus = MarketStatus.Trading,
            DelayStatus = DelayStatus.NearRealtime
        };
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = qNew }, t0));

        // 10 seconds later, failover to delayed Tencent tick with OLDER QuoteTime (09:20:00, 15 min behind), 0.0%
        var t1 = t0.AddSeconds(10);
        var qOlder = new Quote
        {
            InstrumentId = DefaultPresets.HstechId,
            Name = "恒生科技指数",
            LastPrice = 3417m,
            ChangePercent = 0.0m,
            QuoteTime = t0.AddMinutes(-15),
            ReceivedAt = t1,
            Source = "Tencent",
            MarketStatus = MarketStatus.Trading,
            DelayStatus = DelayStatus.Delayed
        };
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = qOlder }, t1));
    }

    [Fact]
    public void FirstQuoteMissingExchangeQuoteTime_IsRejectedAndCannotCauseFalseAlert()
    {
        var eval = new PriceAlertEvaluator();
        var rule = new PriceAlertRule
        {
            Id = "r-missing-qt",
            InstrumentId = DefaultPresets.HstechId,
            InstrumentName = "恒生科技指数",
            Metric = AlertMetric.Price,
            Direction = AlertDirection.CrossBelow,
            Threshold = 3450m,
            CooldownMinutes = 1,
            IsEnabled = true
        };

        var t0 = new DateTimeOffset(2026, 11, 27, 1, 35, 0, TimeSpan.Zero);
        // First quote has NO exchange QuoteTime -> MUST NOT seed LastObservedValue!
        var missingQt = new Quote
        {
            InstrumentId = DefaultPresets.HstechId,
            Name = "恒生科技指数",
            LastPrice = 3480m,
            QuoteTime = null,
            ReceivedAt = t0,
            Source = "Unknown",
            MarketStatus = MarketStatus.Trading,
            DelayStatus = DelayStatus.Unknown
        };
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = missingQt }, t0));

        // Second quote arrives with valid QuoteTime at 3417 (below 3450) -> since Tick 1 was rejected,
        // Tick 2 only establishes baseline (NeedsRearm = true), MUST NOT false-trigger!
        var t1 = t0.AddSeconds(10);
        var validDelayed = new Quote
        {
            InstrumentId = DefaultPresets.HstechId,
            Name = "恒生科技指数",
            LastPrice = 3417m,
            QuoteTime = t0.AddMinutes(-15),
            ReceivedAt = t1,
            Source = "Tencent",
            MarketStatus = MarketStatus.Trading,
            DelayStatus = DelayStatus.Delayed
        };
        Assert.Empty(eval.Evaluate([rule], new Dictionary<InstrumentId, Quote> { [rule.InstrumentId] = validDelayed }, t1));
    }

    [Fact]
    public void SyncRules_ClearsDisabledDeletedOrChangedRuleState_WhilePreservingUnchangedRuleCooldownAndRearm()
    {
        var eval = new PriceAlertEvaluator();
        var ruleA = new PriceAlertRule
        {
            Id = "rule-a",
            InstrumentId = DefaultPresets.HstechId,
            InstrumentName = "恒生科技指数",
            Metric = AlertMetric.Price,
            Direction = AlertDirection.CrossAbove,
            Threshold = 100m,
            CooldownMinutes = 5,
            IsEnabled = true
        };
        var ruleB = new PriceAlertRule
        {
            Id = "rule-b",
            InstrumentId = DefaultPresets.HstechId,
            InstrumentName = "恒生科技指数",
            Metric = AlertMetric.Price,
            Direction = AlertDirection.CrossAbove,
            Threshold = 100m,
            CooldownMinutes = 5,
            IsEnabled = true
        };

        var t0 = new DateTimeOffset(2026, 12, 17, 2, 0, 0, TimeSpan.Zero);
        // Tick 1: baseline 94 for both rules
        Assert.Empty(eval.Evaluate([ruleA, ruleB], new Dictionary<InstrumentId, Quote> { [ruleA.InstrumentId] = MakeQuote(94m, 0m, t0) }, t0));

        // Disable Rule A while Rule B remains enabled
        ruleA.IsEnabled = false;
        eval.SyncRules([ruleA, ruleB]);

        // Tick 2: price jumps to 106 -> ONLY Rule B triggers (Rule A is disabled & its old baseline 94 was cleared)
        var t1 = t0.AddSeconds(10);
        var fired1 = eval.Evaluate([ruleA, ruleB], new Dictionary<InstrumentId, Quote> { [ruleA.InstrumentId] = MakeQuote(106m, 2m, t1) }, t1);
        var hitB = Assert.Single(fired1);
        Assert.Equal("rule-b", hitB.RuleId);

        // Re-enable Rule A and evaluate again at 106 -> MUST NOT falsely cross using stale baseline 94!
        // Meanwhile Rule B stays armed-out (NeedsRearm = true) and in cooldown.
        ruleA.IsEnabled = true;
        eval.SyncRules([ruleA, ruleB]);
        var t2 = t1.AddSeconds(10);
        Assert.Empty(eval.Evaluate([ruleA, ruleB], new Dictionary<InstrumentId, Quote> { [ruleA.InstrumentId] = MakeQuote(106m, 2m, t2) }, t2));

        // Price dips to 95 (re-arms Rule B) then rises to 107 within 5-min cooldown:
        // Rule A (freshly baselined at 106, dipped to 95, now 107) triggers cleanly;
        // Rule B (unchanged!) is STILL suppressed by its 5-min cooldown!
        var t3 = t2.AddSeconds(10);
        Assert.Empty(eval.Evaluate([ruleA, ruleB], new Dictionary<InstrumentId, Quote> { [ruleA.InstrumentId] = MakeQuote(95m, 0m, t3) }, t3));
        var t4 = t3.AddSeconds(10);
        var fired2 = eval.Evaluate([ruleA, ruleB], new Dictionary<InstrumentId, Quote> { [ruleA.InstrumentId] = MakeQuote(107m, 2.5m, t4) }, t4);
        var hitA = Assert.Single(fired2);
        Assert.Equal("rule-a", hitA.RuleId);

        // Modifying threshold on Rule A clears its state so an immediate tick above the new threshold only sets baseline
        ruleA.Threshold = 105m;
        eval.SyncRules([ruleA, ruleB]);
        var t5 = t4.AddSeconds(10);
        Assert.Empty(eval.Evaluate([ruleA, ruleB], new Dictionary<InstrumentId, Quote> { [ruleA.InstrumentId] = MakeQuote(108m, 3m, t5) }, t5));
    }
}
