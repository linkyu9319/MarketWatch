using System.IO;
using Microsoft.Win32;
using MarketWatch.Core.Interfaces;

namespace MarketWatch.App.Services;

public sealed class WindowsAutoStartService : IAutoStartService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string AppValueName = "MarketWatchDesktop";
    private static readonly byte[] EnabledStartupApprovedBytes = [0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

    private readonly IAppLogger _logger;
    private readonly Func<string?> _currentProcessPathProvider;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string?> _readRunValue;
    private readonly Action<string?> _writeRunValue;
    private readonly Func<byte[]?> _readStartupApproved;
    private readonly Action<byte[]?> _writeStartupApproved;

    public WindowsAutoStartService(IAppLogger logger)
        : this(
            logger,
            () => Environment.ProcessPath,
            File.Exists,
            ReadRegistryRunValue,
            WriteRegistryRunValue,
            ReadRegistryStartupApproved,
            WriteRegistryStartupApproved)
    {
    }

    internal WindowsAutoStartService(
        IAppLogger logger,
        Func<string?> currentProcessPathProvider,
        Func<string, bool> fileExists,
        Func<string?> readRunValue,
        Action<string?> writeRunValue,
        Func<byte[]?> readStartupApproved,
        Action<byte[]?> writeStartupApproved)
    {
        _logger = logger;
        _currentProcessPathProvider = currentProcessPathProvider;
        _fileExists = fileExists;
        _readRunValue = readRunValue;
        _writeRunValue = writeRunValue;
        _readStartupApproved = readStartupApproved;
        _writeStartupApproved = writeStartupApproved;
    }

    public bool IsEnabled()
    {
        try
        {
            var runValue = _readRunValue();
            var exePath = TryExtractExecutablePath(runValue);
            if (string.IsNullOrWhiteSpace(exePath) || !_fileExists(exePath))
                return false;

            return IsWindowsStartupApproved(_readStartupApproved());
        }
        catch (Exception ex)
        {
            _logger.Warn("AutoStart", $"Failed reading auto-start registry key: {ex.Message}");
            return false;
        }
    }

    public bool EnsureSyncedWithCurrentExecutable(bool preferredEnabled)
    {
        try
        {
            var approvedBytes = _readStartupApproved();
            if (!IsWindowsStartupApproved(approvedBytes))
            {
                _logger.Warn("AutoStart", "Auto-start is disabled in Windows Task Manager (StartupApproved); respecting OS setting.");
                return false;
            }

            var existingCmd = _readRunValue();
            var existingExe = TryExtractExecutablePath(existingCmd);
            var existingExeExists = !string.IsNullOrWhiteSpace(existingExe) && _fileExists(existingExe);

            if (!preferredEnabled && !existingExeExists)
                return false;

            var currentExe = ResolveCurrentAppExecutablePath();
            if (string.IsNullOrWhiteSpace(currentExe))
            {
                return existingExeExists;
            }

            var expectedCmd = BuildCommandLine(currentExe);
            if (!string.Equals(existingCmd?.Trim(), expectedCmd, StringComparison.OrdinalIgnoreCase))
            {
                _writeRunValue(expectedCmd);
                _logger.Info("AutoStart", $"Synced auto-start registry entry to \"{currentExe}\" (previous: {existingCmd ?? "<none>"}).");
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("AutoStart", $"Failed syncing auto-start registry entry on startup: {ex.Message}");
            return IsEnabled();
        }
    }

    public void SetEnabled(bool enabled)
    {
        try
        {
            if (enabled)
            {
                var exePath = ResolveCurrentAppExecutablePath();
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    throw new InvalidOperationException("当前运行于开发/测试宿主进程，请使用发布版 MarketWatch.exe 开启开机自启动。");
                }

                _writeRunValue(BuildCommandLine(exePath));

                var approvedBytes = _readStartupApproved();
                if (approvedBytes is not null && !IsWindowsStartupApproved(approvedBytes))
                {
                    _writeStartupApproved(EnabledStartupApprovedBytes);
                }
            }
            else
            {
                _writeRunValue(null);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("AutoStart", $"Failed updating auto-start registry key (enabled={enabled})", ex);
            throw;
        }
    }

    internal static string BuildCommandLine(string exePath) => $"\"{exePath}\" --minimized";

    internal static string? TryExtractExecutablePath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote <= 1)
                return null;
            var quoted = trimmed[1..endQuote].Trim();
            return string.IsNullOrWhiteSpace(quoted) ? null : quoted;
        }

        var exeIdx = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
        {
            return trimmed[..(exeIdx + 4)].Trim();
        }

        var spaceIdx = trimmed.IndexOf(' ');
        return spaceIdx > 0 ? trimmed[..spaceIdx].Trim() : trimmed;
    }

    internal static bool IsWindowsStartupApproved(byte[]? data)
    {
        if (data is null || data.Length == 0)
            return true;

        // Windows 10/11 StartupApproved\Run stores a 12-byte binary value:
        // even first byte (e.g. 0x02, 0x06) = enabled; odd first byte (e.g. 0x03, 0x07) = disabled by user/Task Manager.
        return (data[0] & 0x01) == 0;
    }

    internal static bool IsHostRunnerExecutable(string exePath)
    {
        var fileName = Path.GetFileName(exePath);
        if (string.IsNullOrWhiteSpace(fileName))
            return true;

        return fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("testhost", StringComparison.OrdinalIgnoreCase);
    }

    private string? ResolveCurrentAppExecutablePath()
    {
        var exePath = _currentProcessPathProvider()?.Trim();
        if (string.IsNullOrWhiteSpace(exePath) || IsHostRunnerExecutable(exePath) || !_fileExists(exePath))
            return null;
        return exePath;
    }

    private static string? ReadRegistryRunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(AppValueName) as string;
    }

    private static void WriteRegistryRunValue(string? value)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                     ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (key is null)
            return;

        if (string.IsNullOrWhiteSpace(value))
            key.DeleteValue(AppValueName, throwOnMissingValue: false);
        else
            key.SetValue(AppValueName, value);
    }

    private static byte[]? ReadRegistryStartupApproved()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: false);
        return key?.GetValue(AppValueName) as byte[];
    }

    private static void WriteRegistryStartupApproved(byte[]? value)
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true)
                     ?? Registry.CurrentUser.CreateSubKey(StartupApprovedRunKeyPath);
        if (key is null)
            return;

        if (value is null || value.Length == 0)
            key.DeleteValue(AppValueName, throwOnMissingValue: false);
        else
            key.SetValue(AppValueName, value, RegistryValueKind.Binary);
    }
}
