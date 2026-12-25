using Microsoft.UI.Dispatching;

namespace SiloPlayer.Services;

/// <summary>
/// The app's text size for what a page draws after it was shown. The page is walked once it has loaded. Sections that arrive later are
/// reached by a few further looks that size only new text: after a layout change, at growing pauses, a bounded number of times within a
/// short window. Rows a list realizes afterwards are sized as the list prepares them, for as long as the page is watched. Nothing is walked,
/// laid out or watched while the text is at its default.
/// </summary>
internal sealed class TextSizeWatch(DispatcherQueue queue)
{
    internal static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FirstPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LongestPause = TimeSpan.FromMilliseconds(1600);
    /// <summary>The first walk and every later look, at most, for one page.</summary>
    internal const int MostLooks = 12;

    private readonly Dictionary<FrameworkElement, Action> _lists = [];
    private AccessibilityService? _accessibility;
    private FrameworkElement? _page;
    private DispatcherQueueTimer? _timer;
    private DateTimeOffset _until, _next;
    private TimeSpan _pause;
    private int _left;
    private bool _stale;
    private bool _newOnly;

    /// <summary>Walks of a page since this watch was made.</summary>
    internal int Walks { get; private set; }

    /// <summary>A page is still being looked at again after its layout changes.</summary>
    internal bool Looking => _timer?.IsRunning == true;

    /// <summary>
    /// Sizes <paramref name="page"/>, replacing whatever was watched before. With <paramref name="newOnly"/> the page has been walked by
    /// its own navigation and only what it has drawn since is sized.
    /// </summary>
    internal void Start(AccessibilityService? accessibility, FrameworkElement page, bool newOnly = false)
    {
        Stop();
        if (accessibility is not { NeedsApplySaved: true } || (newOnly && !accessibility.ChangesText)) return;
        _accessibility = accessibility;
        _page = page;
        _newOnly = newOnly;
        if (page.IsLoaded) FirstLook();
        else page.Loaded += OnLoaded;
    }

    /// <summary>Forgets the page: nothing of it is walked again.</summary>
    internal void Stop()
    {
        StopLooking();
        foreach (var unhook in _lists.Values) unhook();
        _lists.Clear();
        if (_page != null) _page.Loaded -= OnLoaded;
        _page = null;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_page == null || !ReferenceEquals(sender, _page)) return;
        _page.Loaded -= OnLoaded;
        FirstLook();
    }

    private void FirstLook()
    {
        if (_page is not { } page || _accessibility is not { } accessibility) return;
        var enlarges = accessibility.ChangesText;
        // Templates are applied first, so a control's text is sized from its own value and not from an already scaled parent.
        if (enlarges) page.UpdateLayout();
        Walks++;
        if (_newOnly) accessibility.ApplySavedToNew(page, HookList);
        else accessibility.ApplySaved(page, enlarges ? HookList : null);
        // Back at the default, the walk has put kept text back and what is drawn from now on is already right.
        if (!enlarges) return;
        var now = DateTimeOffset.UtcNow;
        _until = now + Settle;
        _pause = FirstPause;
        _next = now + _pause;
        _left = MostLooks - 1;
        _stale = false;
        page.LayoutUpdated += OnLayout;
        if (_timer == null)
        {
            _timer = queue.CreateTimer();
            _timer.Interval = FirstPause;
            _timer.Tick += (_, _) => Look();
        }
        _timer.Start();
    }

    private void OnLayout(object? sender, object args) => _stale = true;

    private void Look()
    {
        if (_page is not { } page || _accessibility is not { } accessibility) { StopLooking(); return; }
        var now = DateTimeOffset.UtcNow;
        if (_stale && now >= _next && page.IsLoaded)
        {
            _stale = false;
            Walks++;
            _left--;
            // A page that keeps changing without drawing anything new is looked at less and less often.
            var sized = accessibility.ApplySavedToNew(page, HookList);
            _pause = sized > 0 ? FirstPause : TimeSpan.FromTicks(Math.Min(_pause.Ticks * 2, LongestPause.Ticks));
            _next = now + _pause;
        }
        if (now >= _until || _left <= 0) StopLooking();
    }

    private void StopLooking()
    {
        _timer?.Stop();
        if (_page != null) _page.LayoutUpdated -= OnLayout;
    }

    /// <summary>A virtualized list realizes rows as it scrolls, long after any look: each is sized when the list has prepared it.</summary>
    private void HookList(DependencyObject node)
    {
        if (node is ListViewBase list)
        {
            if (_lists.ContainsKey(list)) return;
            void Prepared(ListViewBase sender, ContainerContentChangingEventArgs args) => Row(args.ItemContainer);
            list.ContainerContentChanging += Prepared;
            _lists.Add(list, () => list.ContainerContentChanging -= Prepared);
        }
        else if (node is ItemsRepeater repeater)
        {
            if (_lists.ContainsKey(repeater)) return;
            void Prepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args) => Row(args.Element);
            repeater.ElementPrepared += Prepared;
            _lists.Add(repeater, () => repeater.ElementPrepared -= Prepared);
        }
    }

    private void Row(DependencyObject row)
    {
        // The row's own content is filled in after the list raises the event.
        queue.TryEnqueue(() =>
        {
            if (_page != null) _accessibility?.ApplySavedToNew(row, HookList);
        });
    }
}
