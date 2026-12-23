namespace MarketWatch.Core.Services;

public enum UiExceptionDisposition
{
    HandleAndLog,
    AbortProcessAsFatalStorm,
    AlreadyAborting
}

/// <summary>
/// Circuit breaker for WPF DispatcherUnhandledException loops (such as DirectWrite font or layout MeasureOverride
/// failures that would otherwise spin infinitely at 100% CPU and flood disk logs if unconditionally swallowed).
/// </summary>
public sealed class UiExceptionStormGuard
{
    private readonly object _sync = new();
    private readonly Queue<DateTimeOffset> _recentTimestamps = new();
    private readonly Queue<DateTimeOffset> _recentRenderLoopTimestamps = new();
    private readonly TimeSpan _window;
    private readonly int _maxExceptionsInWindow;
    private readonly int _maxRenderLoopExceptionsInWindow;
    private bool _tripped;

    public UiExceptionStormGuard(
        TimeSpan? window = null,
        int maxExceptionsInWindow = 8,
        int maxRenderLoopExceptionsInWindow = 3)
    {
        _window = window ?? TimeSpan.FromSeconds(5);
        _maxExceptionsInWindow = Math.Max(2, maxExceptionsInWindow);
        _maxRenderLoopExceptionsInWindow = Math.Max(2, maxRenderLoopExceptionsInWindow);
    }

    public bool IsTripped
    {
        get
        {
            lock (_sync)
                return _tripped;
        }
    }

    public UiExceptionDisposition Record(Exception? exception, DateTimeOffset utcNow, out int recentCount)
    {
        lock (_sync)
        {
            if (_tripped)
            {
                recentCount = _recentTimestamps.Count;
                return UiExceptionDisposition.AlreadyAborting;
            }

            Prune(_recentTimestamps, utcNow);
            Prune(_recentRenderLoopTimestamps, utcNow);

            _recentTimestamps.Enqueue(utcNow);
            var isRenderLoop = IsWpfRenderOrLayoutPipelineException(exception);
            if (isRenderLoop)
            {
                _recentRenderLoopTimestamps.Enqueue(utcNow);
            }

            recentCount = isRenderLoop
                ? Math.Max(_recentTimestamps.Count, _recentRenderLoopTimestamps.Count)
                : _recentTimestamps.Count;

            if (_recentTimestamps.Count >= _maxExceptionsInWindow ||
                _recentRenderLoopTimestamps.Count >= _maxRenderLoopExceptionsInWindow)
            {
                _tripped = true;
                return UiExceptionDisposition.AbortProcessAsFatalStorm;
            }

            return UiExceptionDisposition.HandleAndLog;
        }
    }

    public static bool IsWpfRenderOrLayoutPipelineException(Exception? exception)
    {
        for (var cur = exception; cur is not null; cur = cur.InnerException)
        {
            var stack = cur.StackTrace;
            if (string.IsNullOrEmpty(stack))
                continue;

            if (stack.Contains("ContextLayoutManager.UpdateLayout", StringComparison.Ordinal) ||
                stack.Contains("MediaContext.RenderMessageHandler", StringComparison.Ordinal) ||
                stack.Contains("MS.Internal.Text.TextInterface.", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private void Prune(Queue<DateTimeOffset> queue, DateTimeOffset utcNow)
    {
        while (queue.Count > 0)
        {
            var head = queue.Peek();
            if (utcNow < head || (utcNow - head) > _window)
                queue.Dequeue();
            else
                break;
        }
    }
}
