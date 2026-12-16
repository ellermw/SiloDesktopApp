using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Localization;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>Signing out ends sessions. A device can use its Silo app key to establish another.</summary>
internal sealed class AppDeviceReturnNotice : StackPanel
{
    private readonly Func<CancellationToken, Task<bool>> _read;
    private readonly Func<bool> _current;
    private readonly Action? _openDevices;
    private CancellationTokenSource? _visit;
    private bool _busy, _available, _failed;

    internal AppDeviceReturnNotice(Func<CancellationToken, Task<bool>> read, Func<bool> current, Action? openDevices)
    {
        _read = read;
        _current = current;
        _openDevices = openDevices;
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(this, "AppDeviceReturnNotice");
        Loaded += async (_, _) => { if (_visit == null) await ReadAsync(); };
        Unloaded += (_, _) =>
        {
            if (IsLoaded) return;
            _visit?.Cancel();
            _visit?.Dispose();
            _visit = null;
            _available = _failed = false;
            Children.Clear();
            Visibility = Visibility.Collapsed;
        };
        AppLocalization.Register(this, Render);
    }

    internal void SetBusy(bool busy)
    {
        if (busy == _busy) return;
        _busy = busy;
        Render();
    }

    private async Task ReadAsync()
    {
        if (!IsLoaded || !_current()) return;
        _visit?.Cancel();
        _visit?.Dispose();
        var visit = _visit = new CancellationTokenSource();
        _available = _failed = false;
        Render();
        bool available;
        try { available = await _read(visit.Token); }
        catch (Exception)
        {
            if (!ReferenceEquals(visit, _visit) || !_current()) return;
            available = false;
            _failed = true;
        }
        if (!ReferenceEquals(visit, _visit) || !_current()) return;
        _available = available;
        Render();
    }

    private void Render()
    {
        Children.Clear();
        Visibility = Visibility.Collapsed;
        if (!_available && !_failed || !_current()) return;
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14,
            Foreground = (Brush)Application.Current.Resources["SecondaryTextBrush"] };
        Children.Add(block);
        Visibility = Visibility.Visible;
        if (_failed)
        {
            block.Text = AppStrings.Get("web.settings.signedInSessions.loadFailed", fallback: "Couldn’t load session settings.");
            AutomationProperties.SetLiveSetting(block, AutomationLiveSetting.Assertive);
            var retry = new HyperlinkButton { Content = AppStrings.Get("common.retry", fallback: "Retry"),
                IsEnabled = !_busy, Padding = new(0), MinHeight = 24 };
            AutomationProperties.SetAutomationId(retry, "AppDeviceReturnRetry");
            retry.Click += async (_, _) => { if (!_busy && _failed) await ReadAsync(); };
            Children.Add(retry);
            return;
        }

        const string lead = "Devices signed in with the Silo app sign back in by themselves. ";
        const string action = "Remove a device";
        if (!AppStrings.TryGetTagged("web.settings.appKeys.signsBackIn", null, out var message, out var spans) || message == null)
        {
            message = lead + action + " to stop it.";
            spans = [new("link", lead.Length, action.Length)];
        }
        var span = spans.FirstOrDefault(s => s.Name == "link");
        if (_busy || _openDevices == null || span == null)
        {
            block.Text = message;
            return;
        }
        block.Inlines.Add(new Run { Text = message[..span.Start] });
        var link = new Hyperlink { Foreground = (Brush)Application.Current.Resources["PrimaryTextBrush"] };
        link.Inlines.Add(new Run { Text = message.Substring(span.Start, span.Length) });
        link.Click += (_, _) =>
        {
            if (!_busy && _available && IsLoaded && _current()) _openDevices();
        };
        block.Inlines.Add(link);
        block.Inlines.Add(new Run { Text = message[(span.Start + span.Length)..] });
        AutomationProperties.SetName(block, message);
    }
}
