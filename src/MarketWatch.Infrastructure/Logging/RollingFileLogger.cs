using System.Text;
using MarketWatch.Core.Interfaces;

namespace MarketWatch.Infrastructure.Logging;

/// <summary>
/// Thread-safe daily rolling file logger with per-file size cap, total directory quota,
/// duplicate warn/error storm throttling, and automatic retention cleanup.
/// Never logs secrets or collects telemetry.
/// </summary>
public sealed class RollingFileLogger : IAppLogger
{
    private readonly record struct ThrottleSignature(
        string Level,
        string Category,
        string Message,
        string? ExceptionType,
        string? ExceptionMessage);

    private readonly string _logDir;
    private readonly long _maxFileBytes;
    private readonly int _retentionDays;
    private readonly int _maxFiles;
    private readonly long _maxTotalBytes;
    private readonly TimeSpan _duplicateSuppressWindow;
    private readonly Func<DateTimeOffset> _nowProvider;
    private readonly object _sync = new();
    private DateOnly _lastCleanupDate;
    private ThrottleSignature? _lastThrottleSignature;
    private DateTimeOffset _lastThrottleStart;
    private int _suppressedCount;

    public RollingFileLogger(
        string? logDirectory = null,
        long maxFileBytes = 2 * 1024 * 1024,
        int retentionDays = 7,
        int maxFiles = 10,
        long maxTotalBytes = 20 * 1024 * 1024,
        TimeSpan? duplicateSuppressWindow = null,
        Func<DateTimeOffset>? nowProvider = null)
    {
        _logDir = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MarketWatch",
            "logs");
        _maxFileBytes = Math.Max(256, maxFileBytes);
        _retentionDays = Math.Max(1, retentionDays);
        _maxFiles = Math.Max(1, maxFiles);
        _maxTotalBytes = Math.Max(_maxFileBytes, maxTotalBytes);
        _duplicateSuppressWindow = duplicateSuppressWindow ?? TimeSpan.FromSeconds(5);
        _nowProvider = nowProvider ?? (() => DateTimeOffset.Now);
    }

    public string LogDirectory => _logDir;

    public void Info(string category, string message) => Write("INFO", category, message, null);
    public void Warn(string category, string message) => Write("WARN", category, message, null);
    public void Error(string category, string message, Exception? ex = null) => Write("ERROR", category, message, ex);

    private void Write(string level, string category, string message, Exception? ex)
    {
        try
        {
            lock (_sync)
            {
                var now = _nowProvider();
                var today = DateOnly.FromDateTime(now.DateTime);
                string? suppressedSummary = null;

                var isThrottleCandidate = level is "WARN" or "ERROR" && _duplicateSuppressWindow > TimeSpan.Zero;
                if (isThrottleCandidate)
                {
                    var sig = new ThrottleSignature(
                        level,
                        category,
                        message,
                        ex?.GetType().FullName,
                        ex?.Message);

                    if (_lastThrottleSignature.HasValue &&
                        _lastThrottleSignature.Value == sig &&
                        now >= _lastThrottleStart &&
                        (now - _lastThrottleStart) < _duplicateSuppressWindow)
                    {
                        _suppressedCount++;
                        return;
                    }

                    if (_suppressedCount > 0 && _lastThrottleSignature.HasValue)
                    {
                        suppressedSummary = FormatSuppressedSummary(now, _lastThrottleSignature.Value, _suppressedCount);
                        _suppressedCount = 0;
                    }

                    _lastThrottleSignature = sig;
                    _lastThrottleStart = now;
                }
                else if (_suppressedCount > 0 &&
                         _lastThrottleSignature.HasValue &&
                         (now < _lastThrottleStart || (now - _lastThrottleStart) >= _duplicateSuppressWindow))
                {
                    suppressedSummary = FormatSuppressedSummary(now, _lastThrottleSignature.Value, _suppressedCount);
                    _suppressedCount = 0;
                    _lastThrottleSignature = null;
                }

                Directory.CreateDirectory(_logDir);
                var filePath = Path.Combine(_logDir, $"marketwatch-{today:yyyyMMdd}.log");
                var rotated = false;

                if (File.Exists(filePath) && new FileInfo(filePath).Length >= _maxFileBytes)
                {
                    var rotatedPath = BuildUniqueRotatedPath(today, now);
                    File.Move(filePath, rotatedPath, overwrite: true);
                    rotated = true;
                }

                var sb = new StringBuilder();
                if (suppressedSummary is not null)
                {
                    sb.Append(suppressedSummary);
                }

                sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"))
                  .Append(" [").Append(level).Append("] [").Append(category).Append("] ")
                  .AppendLine(message);
                if (ex is not null)
                {
                    sb.AppendLine(ex.ToString());
                }

                File.AppendAllText(filePath, sb.ToString(), Encoding.UTF8);

                if (_lastCleanupDate != today)
                {
                    _lastCleanupDate = today;
                    CleanupOldLogs(today, filePath);
                }
                else if (rotated)
                {
                    EnforceDiskQuota(filePath);
                }
            }
        }
        catch
        {
            // Logging must never crash the application
        }
    }

    private static string FormatSuppressedSummary(DateTimeOffset now, ThrottleSignature sig, int count)
    {
        var exSuffix = string.IsNullOrEmpty(sig.ExceptionType)
            ? ""
            : $" ({sig.ExceptionType}: {sig.ExceptionMessage})";
        return $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} [WARN] [LogThrottle] Suppressed {count} repeated [{sig.Level}] [{sig.Category}] log(s): {sig.Message}{exSuffix}{Environment.NewLine}";
    }

    private string BuildUniqueRotatedPath(DateOnly today, DateTimeOffset now)
    {
        var basePath = Path.Combine(_logDir, $"marketwatch-{today:yyyyMMdd}-{now:HHmmssfff}.log");
        if (!File.Exists(basePath))
            return basePath;

        for (var i = 1; i < 1000; i++)
        {
            var candidate = Path.Combine(_logDir, $"marketwatch-{today:yyyyMMdd}-{now:HHmmssfff}-{i:D3}.log");
            if (!File.Exists(candidate))
                return candidate;
        }
        return basePath;
    }

    private void CleanupOldLogs(DateOnly today, string activeFilePath)
    {
        try
        {
            var cutoff = today.AddDays(-_retentionDays).ToDateTime(TimeOnly.MinValue);
            var activeFull = Path.GetFullPath(activeFilePath);
            foreach (var file in Directory.EnumerateFiles(_logDir, "marketwatch-*.log"))
            {
                if (string.Equals(Path.GetFullPath(file), activeFull, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
            // Best-effort retention cleanup
        }

        EnforceDiskQuota(activeFilePath);
    }

    private void EnforceDiskQuota(string activeFilePath)
    {
        try
        {
            var files = Directory.EnumerateFiles(_logDir, "marketwatch-*.log")
                .Select(path => new FileInfo(path))
                .Where(fi => fi.Exists)
                .OrderBy(fi => fi.LastWriteTimeUtc)
                .ThenBy(fi => fi.Name, StringComparer.Ordinal)
                .ToList();

            var totalCount = files.Count;
            long totalBytes = files.Sum(f => f.Length);
            var activeFull = Path.GetFullPath(activeFilePath);

            foreach (var fi in files)
            {
                if (totalCount <= _maxFiles && totalBytes <= _maxTotalBytes)
                    break;
                if (string.Equals(fi.FullName, activeFull, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var len = fi.Length;
                    fi.Delete();
                    totalCount--;
                    totalBytes -= len;
                }
                catch
                {
                    // Skip locked files gracefully
                }
            }
        }
        catch
        {
            // Best-effort quota cleanup
        }
    }
}
