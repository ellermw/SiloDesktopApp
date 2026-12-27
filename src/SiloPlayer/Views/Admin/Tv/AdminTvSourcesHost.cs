using Microsoft.Extensions.DependencyInjection;
using SiloPlayer.Controls;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// What a page of Live › Sources shows, drawn from the model it owns. Its views stay for as long as it does: a newer answer changes them in place.
/// </summary>
internal abstract class AdminTvSourcesView(AdminTvSourcesHost host)
{
    protected AdminTvSourcesHost Host { get; } = host;
    internal StackPanel Root { get; } = new() { Spacing = 24 };
    /// <summary>What stands over the page and does not scroll with it.</summary>
    internal virtual FrameworkElement? Overlay => null;
    internal abstract AdminTvSourcesModel Model { get; }
    internal abstract bool IsDrawn { get; }
    internal virtual bool IsDirty => false;
    internal virtual void Discard() { }
    /// <summary>The page's address was replaced in place, which gives the window the title of the route again.</summary>
    internal virtual void Readdressed() { }
    /// <summary>Opens the model. The placeholders are up.</summary>
    internal abstract void Open();
    /// <summary>Shows the placeholders, and nothing of what was read.</summary>
    internal abstract void Cover();
    /// <summary>Releases the view's resources even when the model stays to finish a write.</summary>
    internal virtual void Leave() { }
    internal abstract void Draw();
    /// <param name="window">The window's width, which the WebUI's breakpoints are of.</param>
    internal virtual void Fit(double window) { }
    /// <summary>The question that is asked now, by a name of its own; null while there is none.</summary>
    internal virtual string? Asked => null;
    internal virtual AdminTvSourcesDialog Ask(string question) => throw new InvalidOperationException(question);
}

/// <summary>
/// The life of a page of Live › Sources: its scroller, its model from arrival to departure, drawing once a turn, its toasts and dialogs, and asking
/// before unsaved edits are left.
/// </summary>
internal sealed class AdminTvSourcesHost
{
    private readonly AdminMonitorAuthority _authority;
    private readonly AdminRoute _route;
    private readonly Func<AdminTvSourcesHost, AdminTvSourcesView> _create;
    private readonly ScrollViewer _scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
    };
    private readonly Grid _slot = new();
    private readonly AdminTvSourcesDialogs _dialogs;
    private readonly AdminLeaveGuard _leave;
    private AdminTvSourcesView? _view;
    private AdminRouteRequest? _replacement;
    private ContentDialog? _discarding;
    private Func<string, bool> _canOpen = _ => false;
    private bool _navigated, _active, _queued;
    private double _window;

    internal AdminTvSourcesHost(Page page, AdminRoute route, AdminMonitorAuthority authority, Func<AdminTvSourcesHost, AdminTvSourcesView> create)
    {
        (Page, _route, _authority, _create) = (page, route, authority, create);
        Request = new(route);
        _dialogs = new(page, Queue);
        _leave = new(() => Model?.Owner, () => _view?.IsDirty == true, () => _view?.Discard());
        // The shell puts its restart notice into the body: what the page shows has a place of its own in it.
        Body.Children.Add(_slot);
        _scroll.Content = Body;
        Root.Children.Add(_scroll);
        Body.SizeChanged += (_, _) => Fit();
        page.Loaded += (_, _) => { Fit(); if (_navigated) Activate(); Queue(); };
        page.Unloaded += (_, _) => { if (!page.IsLoaded) Deactivate(finish: true); };
    }

    internal Page Page { get; }
    internal Grid Root { get; } = new();
    internal StackPanel Body { get; } = new() { Padding = new(0, 0, 0, 24) };
    internal AdminRouteRequest Request { get; private set; }
    internal AdminTvSourcesModel? Model => _view?.Model;
    internal bool IsDrawn => _view?.IsDrawn == true;
    internal bool RequiresLeaveConfirmation => _leave.RequiresConfirmation;
    /// <summary>The size of the window, for a dialog that has to fit in it.</summary>
    internal Windows.Foundation.Size Window => Page.XamlRoot?.Size ?? new(1440, 900);

    internal Task<bool> CanLeaveAsync() => _leave.CanLeaveAsync(owner =>
        AdminSettingsUi.ConfirmDiscardAsync(Page, owner, () => _discarding, dialog => _discarding = dialog));

    // --- Coming and going -----------------------------------------------------------

    internal void NavigatedTo(AdminRouteRequest? request)
    {
        if (request?.Route == _route) Request = request;
        _navigated = true;
        Activate();
    }

    internal void NavigatedFrom()
    {
        _navigated = false;
        Deactivate(finish: true);
    }

    /// <summary>The whole Admin area is left: every request and question ends, and nothing goes on from here.</summary>
    internal void Suspend()
    {
        _navigated = false;
        Deactivate(finish: false);
    }

    private void Activate()
    {
        if (_active || !_navigated || !_authority.IsAvailable) return;
        _active = true;
        _canOpen = Remembered(AdminShellPage.CreateHrefProbe());
        var view = _view = _create(this);
        _slot.Children.Add(view.Root);
        if (view.Overlay is { } overlay) Root.Children.Add(overlay);
        view.Model.Changed += Queue;
        view.Model.Retired += OnRetired;
        view.Model.Toast += Say;
        if (App.MainWindowInstance is { } window)
        {
            window.VisibilityChanged += OnWindowVisibilityChanged;
            view.Model.Shown = window.Visible;
            // The page is not in the window yet: it is laid out for it from the start all the same.
            if (_window <= 0) _window = window.Bounds.Width;
        }
        if (_window > 0) view.Fit(_window);
        Open(view);
    }

    private void Open(AdminTvSourcesView view)
    {
        view.Cover();
        try { view.Open(); }
        catch (MonitorAuthorityRetiredException) { } // The shell leaves with the authority.
        // What was read before, by another page of these or for the sidebar's mark, is on screen at once and not after a moment of placeholders.
        Draw(view.Draw);
        Queue();
    }

    private void Deactivate(bool finish)
    {
        if (!_active) return;
        _active = false;
        _dialogs.Close();
        if (App.MainWindowInstance is { } window) window.VisibilityChanged -= OnWindowVisibilityChanged;
        if (_view is not { } view) return;
        _view = null;
        view.Model.Changed -= Queue;
        view.Model.Retired -= OnRetired;
        view.Leave();
        _slot.Children.Clear();
        if (view.Overlay is { } overlay) Root.Children.Remove(overlay);
        if (finish && view.Model is { IsWriting: true, Owner: { IsCurrent: true } }) LetFinish(view.Model);
        else view.Model.Dispose();
    }

    /// <summary>
    /// A write that was sent is answered, though its page is left: it is not undone by ending the request, and its toast says what became of it. Then
    /// the model goes.
    /// </summary>
    private void LetFinish(AdminTvSourcesModel model)
    {
        model.Shown = false;
        var ended = false;
        model.Changed += Look;
        model.Retired += End;
        // What the write leads to is said right after it is over: the model is looked at a turn later.
        void Look() => Page.DispatcherQueue.TryEnqueue(() => { if (!model.IsWriting) End(); });
        void End()
        {
            if (ended) return;
            ended = true;
            model.Dispose();
        }
    }

    private void OnRetired()
    {
        if (!_active || _view is not { } view) return;
        _dialogs.Close();
        if (_authority.IsAvailable) Open(view);
        else view.Cover();
    }

    private void OnWindowVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        if (Model is { } model) model.Shown = args.Visible;
    }

    // --- Going elsewhere ---------------------------------------------------------------

    /// <summary>The pages there are do not change while this one is shown: each kind of address is looked up once, not once a row.</summary>
    private static Func<string, bool> Remembered(Func<string, bool> probe)
    {
        var known = new Dictionary<string, bool>(StringComparer.Ordinal);
        return href =>
        {
            // Whether a record's page exists does not depend on which record it is.
            var parts = href.Split('/');
            var key = parts.Length == 5 ? string.Join('/', parts, 0, 4) + "/" : href;
            if (!known.TryGetValue(key, out var opens)) known[key] = opens = probe(href);
            return opens;
        };
    }

    internal bool CanOpen(string href) => _canOpen(href);

    internal void Go(string href)
    {
        if (_active) AdminShellPage.TryOpenHref(href);
    }

    /// <summary>What opens an address, or null when there is no such page: its words are then drawn without a link.</summary>
    internal Action? Opener(string href) => CanOpen(href) ? () => Go(href) : null;

    /// <summary>Goes on from something that is gone: Back does not lead to it again.</summary>
    internal void Leave(string href)
    {
        if (!_active) return;
        var frame = Page.Frame;
        var left = Request;
        AdminShellPage.TryOpenHref(href);
        if (frame == null || ReferenceEquals(frame.Content, Page)) return;
        var stack = frame.BackStack;
        if (stack.Count > 0 && stack[stack.Count - 1].Parameter is AdminRouteRequest last && last.Route == left.Route && last.Segments.SequenceEqual(left.Segments))
            stack.RemoveAt(stack.Count - 1);
    }

    /// <summary>Puts what the page shows into its address, so that Back returns to it. It is done with the next drawing: the shell knows the page then.</summary>
    internal void Replace(AdminRouteRequest request)
    {
        _replacement = request;
        Queue();
    }

    private void Say(AdminTvSourcesToast toast)
    {
        if (App.Services.GetService<ToastService>() is not { } toasts) return;
        var open = toast is { ActionLabel: not null, ActionHref: { } href } && AdminShellPage.CanOpenHref(href)
            ? () => { AdminShellPage.TryOpenHref(href); return Task.CompletedTask; } : (Func<Task>?)null;
        switch (toast.Kind)
        {
            case AdminTvSourcesToastKind.Error: toasts.Error(toast.Message); break;
            case AdminTvSourcesToastKind.Warning when open != null: toasts.Warning(toast.Message, toast.ActionLabel!, open, toast.DurationMs ?? 4000); break;
            case AdminTvSourcesToastKind.Warning: toasts.Warning(toast.Message); break;
            default: toasts.Success(toast.Message); break;
        }
    }

    // --- Drawing -------------------------------------------------------------------------

    /// <summary>Changes that come together are drawn together, once, on the next turn.</summary>
    internal void Queue()
    {
        if (_queued || !_active) return;
        _queued = Page.DispatcherQueue.TryEnqueue(() =>
        {
            _queued = false;
            Draw(DrawAll);
        });
    }

    private static void Draw(Action draw)
    {
        try { draw(); }
        // Neither a dispatcher callback nor a navigation must throw into WinUI's message loop.
        catch (Exception error) { LocalLog.AppendException("admin_monitor.txt", error, "tv sources draw"); }
    }

    private void DrawAll()
    {
        if (!_active || _view is not { } view) return;
        if (_replacement is { } request && AdminShellPage.TryReplace(Page, request))
        {
            (_replacement, Request) = (null, request);
            view.Readdressed();
        }
        view.Draw();
        if (_active) _dialogs.Sync(view.Asked, view.Ask);
    }

    private void Fit()
    {
        var window = Page.XamlRoot?.Size.Width is > 0 and var width ? width : Body.ActualWidth;
        if (window <= 0) return;
        _window = window;
        _view?.Fit(window);
    }

    /// <summary>Moves the keyboard once what was asked for is drawn.</summary>
    internal void Focus(Func<Control?> target) => Page.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (!_active || target() is not { } control) return;
        control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        control.Focus(FocusState.Programmatic);
    });
}
