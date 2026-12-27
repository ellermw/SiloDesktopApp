using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The channels a live source lists, in the source's page (official WebUI <c>pages/admin-tv/live/SourceChannelsPanel.tsx</c> at
/// cd3a4e46d89a192bf62cc5f32da2b9dc5d6ee565): what is said of channels without a guide, the filters, what is chosen and what is done with it, and the
/// list with its pages.
/// <para>
/// <see cref="AdminTvSourceChannelsController"/> holds all of it. The section draws what it says into views that stay: another page of the list, a
/// write and a new read change the views in place.
/// </para>
/// </summary>
internal sealed partial class AdminTvSourceChannelsSection : IAdminTvSourceChannels
{
    /// <summary>The groups are waited for this long after the list, so that all the filters are there when the section is drawn.</summary>
    private static readonly TimeSpan RevealAfter = TimeSpan.FromMilliseconds(700);

    private readonly AdminTvSourceChannelsController _controller;
    private readonly Page _page;
    private readonly DispatcherQueue _dispatcher;
    private readonly AdminTvLogos _logos = new();
    private readonly AdminTvSourceChannelsDialogs _dialogs;
    private readonly DispatcherQueueTimer _reveal;
    private readonly Dictionary<string, bool> _opens = new(StringComparer.Ordinal);

    private readonly StackPanel _root = new() { Spacing = 12 };
    private readonly TextBlock _summary = Kit.Named(Kit.Text(" ", muted: true), "TvSourceChannelsSummary");
    private readonly TextBlock _none = Kit.Named(Kit.Text(Text.T("live.channels.none"), muted: true), "TvSourceChannelsNone");
    private readonly StackPanel _list = new() { Spacing = 12 };
    private readonly Border _advice;
    private readonly TextBlock _adviceText = Kit.Polite(Kit.Named(Kit.Text(""), "TvSourceChannelsAdvice"));
    private readonly Button _trouble, _refresh, _unmatched;
    private bool _queued, _revealed, _disposed;

    /// <summary>The section's model, for tests and fixtures.</summary>
    internal AdminTvSourceChannelsController Controller => _controller;
    /// <summary>The placeholders are gone and every row of the page of channels is drawn.</summary>
    internal bool IsDrawn => _revealed && _rowsMissing == 0;

    internal AdminTvSourceChannelsSection(AdminTvSourceChannelsApi api, AdminTvSourceChannelsContext context)
    {
        _page = context.Page;
        _dispatcher = context.Page.DispatcherQueue;
        _controller = new(api, context.Owner, context.SourceId, context.SourceChanged);
        _dialogs = new(context.Page, _controller, QueueDraw);
        _reveal = _dispatcher.CreateTimer();
        _reveal.Interval = RevealAfter;
        _reveal.IsRepeating = false;
        _reveal.Tick += (_, _) => { if (!_disposed) Reveal(); };

        var heading = Kit.Named(Kit.Text(Text.T("live.channels.title"), 18), "TvSourceChannelsHeading");
        heading.FontWeight = FontWeights.SemiBold;
        heading.LineHeight = 28;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        _root.Children.Add(new StackPanel { Spacing = 4, Children = { heading, _summary } });

        // --- What is said of channels without a guide
        _trouble = Kit.Action("", "TvSourceChannelsOpenGuide");
        _trouble.Click += (_, _) => { if (_controller.Advice?.Trouble is { } guide) AdminShellPage.TryOpenHref(GuideHref(guide.Id)); };
        _refresh = Kit.Action(Text.T("live.channels.refreshGuide"), "TvSourceChannelsRefreshGuide");
        // Its other name, while it works, does not move what is beside it.
        _refresh.MinWidth = 148;
        _refresh.Click += (_, _) => _ = _controller.RefreshGuidesAsync();
        _unmatched = Kit.Action(Text.T("live.channels.showNoGuide"), "TvSourceChannelsShowUnmatched");
        _unmatched.Click += (_, _) => _controller.ShowUnmatched();
        _advice = Kit.Subtle(new AdminTvSourceChannelsFlow { Gap = 16, RowGap = 8, Grows = _adviceText, Basis = 256, Children = { _adviceText, _trouble, _refresh, _unmatched } });

        BuildFilters();
        BuildBar();
        BuildRows();
        foreach (var part in new FrameworkElement[] { _advice, _filters, _groupsFailed, _barPlace, _failed, _noMatch, _tablePanel, _pager }) _list.Children.Add(part);
        _root.Children.Add(_none);
        _root.Children.Add(_list);
        Kit.Named(_root, "TvSourceChannelsSection", Text.T("live.channels.title"));
        _root.SizeChanged += (_, args) => { if (args.NewSize.Width != args.PreviousSize.Width) Fit(args.NewSize.Width); };
        _root.Loaded += (_, _) => QueueDraw();

        _controller.Changed += QueueDraw;
        _controller.Toast += Say;
        if (App.MainWindowInstance is { } window)
        {
            window.VisibilityChanged += OnWindowVisibilityChanged;
            _controller.Shown = window.Visible;
        }
        ShowPlaceholders();
    }

    // --- What the page says ----------------------------------------------------------------

    public FrameworkElement Root => _root;

    public void Show(JsonObject source, IReadOnlyList<JsonObject> guideSources) => _controller.Show(source, guideSources);
    public void ChannelsAdded() => _controller.ChannelsAdded();
    public void LineupChanged() => _controller.LineupChanged();
    public void MatchNow() => _controller.MatchNow();

    /// <summary>The page is left. A write on its way still lands, and is still said.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reveal.Stop();
        if (App.MainWindowInstance is { } window) window.VisibilityChanged -= OnWindowVisibilityChanged;
        _groupFlyout.Hide();
        _picker?.Close();
        _dialogs.Dispose();
        _controller.Dispose();
        _logos.Dispose();
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args) => _controller.Shown = args.Visible;

    // --- Going elsewhere ---------------------------------------------------------------------

    private static string GuideHref(string id) => "/admin/tv/guide-sources/" + Uri.EscapeDataString(id);

    /// <summary>The pages there are do not change while this one is shown: each address is looked up once.</summary>
    private bool CanOpen(string href)
    {
        if (!_opens.TryGetValue(href, out var opens)) _opens[href] = opens = AdminShellPage.CanOpenHref(href);
        return opens;
    }

    private static void Say(AdminTvListToast toast)
    {
        const string shared = "/admin/tv/channels?show=shared";
        if (App.Services.GetService<ToastService>() is not { } toasts) return;
        var opens = toast is { ShowsShared: true, ActionLabel: not null } && AdminShellPage.CanOpenHref(shared);
        switch (toast.Kind)
        {
            case AdminTvToastKind.Error: toasts.Error(toast.Message); break;
            case AdminTvToastKind.Warning when opens:
                toasts.Warning(toast.Message, toast.ActionLabel!, () => { AdminShellPage.TryOpenHref(shared); return Task.CompletedTask; }, toast.DurationMs ?? 4000);
                break;
            case AdminTvToastKind.Warning: toasts.Warning(toast.Message); break;
            default: toasts.Success(toast.Message); break;
        }
    }

    // --- Drawing -------------------------------------------------------------------------------

    /// <summary>Changes that come together are drawn together.</summary>
    private void QueueDraw()
    {
        if (_queued || _disposed) return;
        _queued = _dispatcher.TryEnqueue(() =>
        {
            _queued = false;
            try { Draw(); }
            // A dispatcher callback must not throw into WinUI's message loop.
            catch (Exception error) { LocalLog.AppendException("admin_monitor.txt", error, "tv source channels draw"); }
        });
    }

    private void Draw()
    {
        if (_disposed) return;
        var empty = _controller is { IsOpening: false, IsEmpty: true };
        if (!_revealed && !empty)
        {
            if (!_controller.IsOpening) Uncover();
            else if ((_controller.Page != null || _controller.Failed) && !_reveal.IsRunning) _reveal.Start();
        }
        if (_controller.Source.Id.Length > 0) Kit.SetText(_summary, Presentation.Summary(_controller.Source));
        Parts.Show(_none, empty);
        Parts.Show(_list, !empty);
        if (!empty)
        {
            DrawAdvice();
            if (_revealed)
            {
                DrawFilters();
                DrawBar();
                DrawRows();
                DrawPager();
            }
        }
        _picker?.Follow(_controller.Picker);
        _dialogs.Sync();
    }

    private void DrawAdvice()
    {
        var advice = _controller.Advice;
        Parts.Show(_advice, advice != null);
        if (advice == null) return;
        AdminSettingsUi.UpdateLiveText(_adviceText, _controller.AdviceText ?? "");
        Parts.Show(_trouble, advice.Trouble is { } guide && CanOpen(GuideHref(guide.Id)));
        if (advice.Trouble != null) Kit.Relabel(_trouble, Text.T("live.steps.choose.open", ("name", advice.Trouble.Name)));
        Parts.Show(_refresh, advice.Kind == AdminTvGuideAdviceKind.Behind);
        Kit.Relabel(_refresh, Text.T(_controller.IsRefreshingGuides ? "live.channels.refreshingGuide" : "live.channels.refreshGuide"));
        _refresh.IsEnabled = !_controller.IsRefreshingGuides;
        Parts.Show(_unmatched, _controller.OffersUnmatched);
    }

    /// <summary>The section before anything is read: every part where it will be.</summary>
    private void ShowPlaceholders()
    {
        _revealed = false;
        foreach (var part in new FrameworkElement[] { _none, _advice, _groupsFailed, _failed, _noMatch, _pager }) Parts.Show(part, false);
        CoverFilters(true);
        HoldBar();
        ClearRows();
    }

    private void Uncover()
    {
        _reveal.Stop();
        _revealed = true;
        CoverFilters(false);
    }

    private void Reveal()
    {
        if (_revealed) return;
        Uncover();
        QueueDraw();
    }

    private void Fit(double width)
    {
        FitFilters(width);
        FitBar(width);
    }
}
