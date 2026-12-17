using MarketWatch.App.ViewModels;
using MarketWatch.App.Views;
using MarketWatch.Core.Interfaces;
using MarketWatch.Core.Models;

namespace MarketWatch.App.Services;

/// <summary>
/// Presents independent silent Topmost visual alert popups on the UI dispatcher,
/// deduplicating active popups by trigger key, enforcing Win32 HWND_TOPMOST Z-order
/// even while MiniFloatingWindow is visible, and notifying the mini window to pulse.
/// </summary>
public sealed class ReminderPresentationService
{
    private readonly IClock _clock;
    private readonly AppStateCoordinator _coordinator;
    private readonly ThemeManager _themeManager;
    private readonly IAppLogger _logger;
    private readonly Dictionary<string, ReminderPopupWindow> _activeWindows = new(StringComparer.Ordinal);

    public event Action<string>? AlertPresented;

    public ReminderPresentationService(
        IClock clock,
        AppStateCoordinator coordinator,
        ThemeManager themeManager,
        IAppLogger logger)
    {
        _clock = clock;
        _coordinator = coordinator;
        _themeManager = themeManager;
        _logger = logger;
    }

    public void ShowScheduledReminder(ScheduledReminderEvent ev)
    {
        RunOnUi(() =>
        {
            if (_activeWindows.TryGetValue(ev.TriggerKey, out var existing))
            {
                ScreenPlacementHelper.CenterAndPromoteTopmost(existing, flashTaskbar: true);
                return;
            }

            var vm = new ReminderPopupViewModel(ev, _clock, _coordinator, _themeManager);
            var settings = _coordinator.Settings;
            var useOverlay = ev.Rule.Strength == ReminderStrength.Strong &&
                             (settings.EnableFullScreenOverlayForStrong || ev.Rule.AllowFullScreenOverlay);
            var useSound = settings.EnableReminderSound || ev.Rule.AllowSound;

            ShowPopupWindow(ev.TriggerKey, vm, useOverlay, useSound, $"{ev.ScheduledTime:HH:mm} 交易提醒");
        });
    }

    public void ShowPriceAlert(PriceAlertRecord alert)
    {
        RunOnUi(() =>
        {
            var key = $"PRICE|{alert.RuleId}|{alert.TriggeredAt.ToUnixTimeSeconds()}";
            var vm = new ReminderPopupViewModel(alert, _clock, _coordinator, _themeManager);
            ShowPopupWindow(key, vm, useOverlay: false, useSound: _coordinator.Settings.EnableReminderSound, $"价格预警 · {alert.InstrumentName}");
        });
    }

    public void ShowSwingClosingAlert(SwingClosingAlertEvent ev)
    {
        RunOnUi(() =>
        {
            if (_activeWindows.TryGetValue(ev.TriggerKey, out var existing))
            {
                if (existing.DataContext is ReminderPopupViewModel existingVm)
                {
                    MergeSwingClosingAlert(existingVm, ev.HitItems);
                }
                ScreenPlacementHelper.CenterAndPromoteTopmost(existing, flashTaskbar: true);
                return;
            }

            var vm = new ReminderPopupViewModel(ev, _clock, _coordinator, _themeManager);
            var settings = _coordinator.Settings;
            ShowPopupWindow(ev.TriggerKey, vm, useOverlay: false, useSound: settings.EnableReminderSound, SwingBadge(vm));
        });
    }

    internal void MergeSwingClosingAlert(ReminderPopupViewModel popup, IReadOnlyList<SwingClosingAlertItem> hits)
    {
        popup.MergeSwingClosingHits(hits);
        AlertPresented?.Invoke(SwingBadge(popup));
    }

    private static string SwingBadge(ReminderPopupViewModel popup) =>
        popup.SwingHitRows.Count > 0 ? $"尾盘触线({popup.SwingHitRows.Count})" : "尾盘波段提醒";

    public void BringActivePopupsToFront()
    {
        RunOnUi(() =>
        {
            foreach (var win in _activeWindows.Values.ToList())
            {
                ScreenPlacementHelper.CenterAndPromoteTopmost(win, flashTaskbar: false);
            }
        });
    }

    private void ShowPopupWindow(
        string key,
        ReminderPopupViewModel vm,
        bool useOverlay,
        bool useSound,
        string miniFlashBadge)
    {
        var win = new ReminderPopupWindow(vm, useOverlay, useSound);
        _activeWindows[key] = win;
        win.Closed += (_, _) => _activeWindows.Remove(key);
        win.Show();
        ScreenPlacementHelper.CenterAndPromoteTopmost(win, flashTaskbar: true);
        _logger.Info("Popup", $"Presented reminder popup '{key}' at ({win.Left:0},{win.Top:0}) size=({win.ActualWidth:0}x{win.ActualHeight:0}) visible={win.IsVisible}.");
        AlertPresented?.Invoke(miniFlashBadge);
    }

    public void CloseAll()
    {
        RunOnUi(() =>
        {
            foreach (var win in _activeWindows.Values.ToList())
            {
                try { win.Close(); } catch { }
            }
            _activeWindows.Clear();
        });
    }

    private static void RunOnUi(Action action)
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d is null || d.CheckAccess() || d.HasShutdownStarted || d.HasShutdownFinished || !d.Thread.IsAlive) action();
        else d.BeginInvoke(action);
    }
}
