using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvAccessText;
using U = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// "Check access" of one profile (official <c>AccessExplain</c>): pick a channel, or none for the whole lineup, and read each rule with its
/// result, reason and what it came through. The answer is of access alone, so a notice says when Live itself is off.
/// </summary>
internal sealed class AdminTvAccessChecker : IDisposable
{
    private readonly AdminTvAllowances _model;
    private readonly string _userId, _profileId;
    private readonly AdminTvAccessPicker _channel;
    private readonly Button _clear;
    private readonly ContentControl _off = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false, Visibility = Visibility.Collapsed };
    private readonly ContentControl _result = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false, MinHeight = 48 };
    private CancellationTokenSource? _reading;
    private bool _disposed, _settingsRead;

    internal AdminTvAccessChecker(AdminTvAllowances model, string userId, string profileId)
    {
        (_model, _userId, _profileId) = (model, userId, profileId);
        _channel = new AdminTvAccessPicker(Text.T("access.explain.pick"), Text.T("access.explain.anyChannel"), "LiveAccess_Channel",
            (search, cursor, ct) => _model.ReadAsync((api, lease, token) => api.ChannelsAsync(lease, search, cursor, token), ct), debounce: true);
        _clear = U.Action(Text.T("access.explain.noChannel"), "LiveAccess_ClearChannel", style: "GhostButtonStyle", height: 36);
        _clear.VerticalAlignment = VerticalAlignment.Bottom;
        _clear.Visibility = Visibility.Collapsed;
        _channel.Picked += () =>
        {
            U.Show(_clear, true);
            _ = CheckAsync();
        };
        _clear.Click += (_, _) =>
        {
            _channel.Clear();
            U.Show(_clear, false);
            _ = CheckAsync();
        };

        var pick = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        pick.Children.Add(_channel.Root);
        pick.Children.Add(_clear);

        Root = new StackPanel { Spacing = 12 };
        Root.Children.Add(U.Text(Text.T("access.explain.help"), 14, true));
        Root.Children.Add(_off);
        Root.Children.Add(pick);
        Root.Children.Add(_result);
        AutomationProperties.SetAutomationId(_result, "LiveAccess_Result");
    }

    internal StackPanel Root { get; }

    internal async Task CheckAsync()
    {
        if (_disposed) return;
        _reading?.Cancel();
        var reading = _reading = new CancellationTokenSource();
        _result.Content = AdminTvAllowancesCard.Skeleton(48);
        _ = ReadSettingsAsync();
        var channel = _channel.Value?.Id;
        AdminTvAccessExplanation explanation;
        IReadOnlyList<AdminTvAccessOption> sources = [], collections = [];
        try
        {
            explanation = await _model.ReadAsync((api, lease, token) => api.ExplainAsync(lease, _userId, _profileId, channel, token), reading.Token);
            if (reading.IsCancellationRequested || _disposed) return;
            // Show the verified result immediately; optional names may take a full request deadline.
            _result.Content = Explanation(explanation, sources, collections);
            var refs = Refs(explanation);
            if (refs.Any(reference => reference.Target.SourceId != null))
                sources = await NamesAsync((api, lease, token) => api.SourcesAsync(lease, token), reading.Token);
            if (refs.Any(reference => reference.Target.CollectionId != null))
                collections = await NamesAsync((api, lease, token) => api.CollectionsAsync(lease, token), reading.Token);
            if (!reading.IsCancellationRequested && !_disposed && (sources.Count > 0 || collections.Count > 0))
                _result.Content = Explanation(explanation, sources, collections);
        }
        catch (Exception error) when (!reading.IsCancellationRequested && !_disposed && error is not MonitorAuthorityRetiredException)
        {
            _result.Content = Failed(AdminTvAllowances.Describe(error, Text.T("access.explain.failed")));
            return;
        }
        catch (Exception) { return; }
    }

    private static IReadOnlyList<AdminTvAccessGrantRef> Refs(AdminTvAccessExplanation explanation) => explanation.Channel is { } channel
        ? (channel.Rules ?? []).SelectMany(rule => rule.Via ?? []).ToArray()
        : explanation.Allowances ?? [];

    /// <summary>A list that names targets; when it cannot be read the targets show their ids.</summary>
    private async Task<IReadOnlyList<AdminTvAccessOption>> NamesAsync(
        Func<SiloPlayer.Core.Api.AdminTvAccessApi, MonitorAuthorityLease, CancellationToken, Task<IReadOnlyList<AdminTvAccessOption>>> read, CancellationToken ct)
    {
        try { return await _model.ReadAsync(read, ct); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not MonitorAuthorityRetiredException) { return []; }
    }

    private async Task ReadSettingsAsync()
    {
        if (_settingsRead) return;
        _settingsRead = true;
        AdminTvAccessSettings settings;
        try { settings = await _model.ReadAsync((api, lease, token) => api.SettingsAsync(lease, token)); }
        catch (Exception)
        {
            _settingsRead = false;
            return;
        }
        if (_disposed || settings.Enabled && settings.LiveEnabled) return;
        var text = settings.Enabled ? Text.Rich("live.off.live") : Text.Rich("live.off.tv", ("label", Text.Label));
        _off.Content = new Border
        {
            Child = AdminTvAllowancesCard.Linked(text, "/admin/settings/live-tv", "LiveAccess_OffLink"),
            Background = AdminTvAllowancesCard.Tint(0.05), BorderBrush = U.Line, BorderThickness = new(1), CornerRadius = new(U.RadiusLg), Padding = new(12),
        };
        AutomationProperties.SetAutomationId(_off, "LiveAccess_Off");
        _off.Visibility = Visibility.Visible;
    }

    private FrameworkElement Failed(string message)
    {
        var panel = new StackPanel { Spacing = 8 };
        var text = U.Text(message);
        text.Foreground = Ui.Brush("ErrorBrush");
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);
        panel.Children.Add(text);
        var again = U.Action(Text.T("access.explain.run"), "LiveAccess_CheckAgain");
        again.HorizontalAlignment = HorizontalAlignment.Left;
        again.Click += (_, _) => _ = CheckAsync();
        panel.Children.Add(again);
        return panel;
    }

    private static FrameworkElement Explanation(AdminTvAccessExplanation result, IReadOnlyList<AdminTvAccessOption> sources,
        IReadOnlyList<AdminTvAccessOption> collections)
    {
        string Ref(AdminTvAccessGrantRef reference) => Text.T("access.explain.via." + reference.Subject.Kind,
            ("target", Text.Target(reference.Target, sources.FirstOrDefault(x => x.Id == reference.Target.SourceId)?.Label,
                collections.FirstOrDefault(x => x.Id == reference.Target.CollectionId)?.Label)));
        var panel = new StackPanel { Spacing = 4 };
        if (result.Channel is { } channel)
        {
            var heading = U.Text(Text.T(channel.Visible ? "access.explain.sees" : "access.explain.doesNotSee", ("channel", channel.Name)), medium: true);
            heading.TextReadingOrder = TextReadingOrder.DetectFromContent;
            panel.Children.Add(heading);
            foreach (var rule in channel.Rules ?? [])
            {
                var line = new Controls.WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 2 };
                line.Children.Add(U.Text(Text.Rule(rule.Rule), medium: true));
                var verdict = U.Text(Text.Result(rule.Result), 14, rule.Result == "skipped");
                if (rule.Result == "deny") verdict.Foreground = Ui.Brush("ErrorBrush");
                line.Children.Add(verdict);
                if (!string.IsNullOrEmpty(rule.Reason)) line.Children.Add(U.Text(Text.Reason(rule.Reason), 14, true));
                panel.Children.Add(line);
                if (rule.Via is { Count: > 0 } via)
                {
                    var through = U.Text(SiloPlayer.Core.Localization.AppStrings.JoinList([.. via.Select(Ref)]), 12, true);
                    through.TextReadingOrder = TextReadingOrder.DetectFromContent;
                    through.Margin = new(16, 0, 0, 0);
                    panel.Children.Add(through);
                }
            }
            if (channel.Visible) panel.Children.Add(U.Text(Text.T("access.explain.slots"), 12, true));
        }
        else
        {
            panel.Spacing = 12;
            panel.Children.Add(U.Text(result.Allowed
                ? Text.Counted("access.explain.allowed", result.Channels, ("label", Text.Label))
                : Text.T("access.explain.notAllowed", ("label", Text.Label)), medium: true));
            if (result.Allowances is { Count: > 0 } allowances)
            {
                var list = new StackPanel { Spacing = 4 };
                list.Children.Add(U.Text(Text.T("access.explain.allowances"), medium: true));
                foreach (var reference in allowances)
                {
                    var item = U.Text("\u2022  " + Ref(reference), 14, true);
                    item.TextReadingOrder = TextReadingOrder.DetectFromContent;
                    item.Margin = new(8, 0, 0, 0);
                    list.Children.Add(item);
                }
                panel.Children.Add(list);
            }
            if (result.User?.Administrator == true) panel.Children.Add(U.Text(Text.T("access.explain.administrator")));
        }
        var box = new Border { Child = panel, BorderBrush = U.Line, BorderThickness = new(1), CornerRadius = new(U.RadiusLg), Padding = new(16) };
        AutomationProperties.SetLiveSetting(box, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(box, "LiveAccess_Explanation");
        return box;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reading?.Cancel();
        _channel.Dispose();
    }
}
