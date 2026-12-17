using MarketWatch.Core.Models;

namespace MarketWatch.Core.Services;

/// <summary>
/// Evaluates price and change-percent threshold crossing alerts.
/// Enforces cooldown, re-arm hysteresis, and strict stale-data rejection.
/// </summary>
public sealed class PriceAlertEvaluator
{
    private sealed class RuleRuntimeState
    {
        public InstrumentId InstrumentId { get; init; }
        public AlertMetric Metric { get; init; }
        public AlertDirection Direction { get; init; }
        public decimal Threshold { get; init; }
        public decimal? LastObservedValue { get; set; }
        public DateTimeOffset? LastObservedQuoteTime { get; set; }
        public DateTimeOffset? LastTriggeredAtUtc { get; set; }
        public bool NeedsRearm { get; set; }
    }

    private readonly Dictionary<string, RuleRuntimeState> _states = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private static readonly TimeSpan MaxFutureClockSkew = TimeSpan.FromMinutes(2);

    public static bool IsQuoteFreshForAlert(Quote quote, DateTimeOffset utcNow)
    {
        if (!quote.HasPrice)
            return false;
        // Require a valid exchange quote timestamp so freshness and provider monotonicity are always verifiable
        if (!quote.QuoteTime.HasValue)
            return false;
        if (!string.IsNullOrWhiteSpace(quote.Error))
            return false;
        if (quote.DelayStatus == DelayStatus.Stale)
            return false;

        // Reject future timestamps before they can advance the rule's high-water mark.
        var receiveAge = utcNow - quote.ReceivedAt;
        var quoteAge = utcNow - quote.QuoteTime.Value;
        if (receiveAge < -MaxFutureClockSkew || quoteAge < -MaxFutureClockSkew ||
            receiveAge > TimeSpan.FromMinutes(3))
            return false;

        // During active trading, reject severely stale exchange timestamps
        if (quote.MarketStatus == MarketStatus.Trading)
        {
            if (quoteAge > TimeSpan.FromMinutes(20))
                return false;
        }

        return true;
    }

    public void SyncRules(IReadOnlyList<PriceAlertRule> rules)
    {
        lock (_sync)
        {
            SyncRulesLocked(rules);
        }
    }

    private void SyncRulesLocked(IReadOnlyList<PriceAlertRule> rules)
    {
        var enabledById = new Dictionary<string, PriceAlertRule>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (rule is not null && rule.IsEnabled && !string.IsNullOrWhiteSpace(rule.Id))
            {
                enabledById[rule.Id] = rule;
            }
        }

        foreach (var (id, state) in _states.ToList())
        {
            if (!enabledById.TryGetValue(id, out var rule) ||
                state.InstrumentId != rule.InstrumentId ||
                state.Metric != rule.Metric ||
                state.Direction != rule.Direction ||
                state.Threshold != rule.Threshold)
            {
                _states.Remove(id);
            }
        }
    }

    public IReadOnlyList<PriceAlertRecord> Evaluate(
        IReadOnlyList<PriceAlertRule> rules,
        IReadOnlyDictionary<InstrumentId, Quote> quotes,
        DateTimeOffset utcNow)
    {
        var triggered = new List<PriceAlertRecord>();

        lock (_sync)
        {
            // Prune deleted, disabled, or condition-modified rules so stale baselines never cause false crossings
            SyncRulesLocked(rules);

            foreach (var rule in rules)
            {
                if (!rule.IsEnabled)
                    continue;

                if (!quotes.TryGetValue(rule.InstrumentId, out var quote))
                    continue;

                if (!IsQuoteFreshForAlert(quote, utcNow))
                    continue;

                var currentOpt = rule.Metric switch
                {
                    AlertMetric.Price => quote.LastPrice,
                    AlertMetric.ChangePercent => quote.ChangePercent,
                    _ => null
                };

                if (!currentOpt.HasValue)
                    continue;

                var current = currentOpt.Value;
                if (!_states.TryGetValue(rule.Id, out var state))
                {
                    state = new RuleRuntimeState
                    {
                        InstrumentId = rule.InstrumentId,
                        Metric = rule.Metric,
                        Direction = rule.Direction,
                        Threshold = rule.Threshold,
                        LastObservedValue = current,
                        LastObservedQuoteTime = quote.QuoteTime,
                        NeedsRearm = IsAlreadyBeyondThreshold(rule.Direction, current, rule.Threshold)
                    };
                    _states[rule.Id] = state;
                    continue;
                }

                // Guard against out-of-order/older quotes when failing over or switching providers
                if (state.LastObservedQuoteTime.HasValue)
                {
                    if (!quote.QuoteTime.HasValue || quote.QuoteTime.Value < state.LastObservedQuoteTime.Value)
                        continue;
                }

                if (quote.QuoteTime.HasValue)
                {
                    state.LastObservedQuoteTime = quote.QuoteTime.Value;
                }

                // Update re-arm condition if previously triggered or started beyond threshold
                if (state.NeedsRearm)
                {
                    if (IsRearmed(rule.Direction, current, rule.Threshold))
                    {
                        state.NeedsRearm = false;
                    }
                    state.LastObservedValue = current;
                    continue;
                }

                var prev = state.LastObservedValue ?? current;
                var crossed = rule.Direction switch
                {
                    AlertDirection.CrossAbove => prev < rule.Threshold && current >= rule.Threshold,
                    AlertDirection.CrossBelow => prev > rule.Threshold && current <= rule.Threshold,
                    _ => false
                };

                state.LastObservedValue = current;

                if (!crossed)
                    continue;

                var cooldown = TimeSpan.FromMinutes(Math.Max(0, rule.CooldownMinutes));
                if (state.LastTriggeredAtUtc.HasValue && utcNow - state.LastTriggeredAtUtc.Value < cooldown)
                {
                    continue;
                }

                state.LastTriggeredAtUtc = utcNow;
                state.NeedsRearm = true;

                triggered.Add(new PriceAlertRecord
                {
                    RuleId = rule.Id,
                    InstrumentId = rule.InstrumentId,
                    InstrumentName = string.IsNullOrWhiteSpace(rule.InstrumentName) ? quote.Name : rule.InstrumentName,
                    TriggeredAt = ChinaTimeHelper.ToChinaTime(utcNow),
                    Metric = rule.Metric,
                    Direction = rule.Direction,
                    Threshold = rule.Threshold,
                    ActualValue = current,
                    QuoteTime = quote.QuoteTime,
                    Source = quote.Source
                });
            }
        }

        return triggered;
    }

    public void ResetRuleState(string ruleId)
    {
        lock (_sync)
        {
            _states.Remove(ruleId);
        }
    }

    private static bool IsAlreadyBeyondThreshold(AlertDirection direction, decimal current, decimal threshold) =>
        direction switch
        {
            AlertDirection.CrossAbove => current >= threshold,
            AlertDirection.CrossBelow => current <= threshold,
            _ => false
        };

    private static bool IsRearmed(AlertDirection direction, decimal current, decimal threshold) =>
        direction switch
        {
            AlertDirection.CrossAbove => current < threshold,
            AlertDirection.CrossBelow => current > threshold,
            _ => false
        };
}
