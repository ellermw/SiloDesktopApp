using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace SiloPlayer.Services;

/// <summary>
/// The app's text size for what a page draws after it was shown. The page is walked once. From then on each container in it reports its own
/// changes: when one changes size only its direct children are looked at, and only one that is new is walked, so a section, row or list
/// item is sized where it is built and the page is never walked again. A list also reports each row it prepares. Nothing is walked or
/// watched while the text is at its default.
/// </summary>
internal sealed class TextSizeWatch(DispatcherQueue queue)
{
    /// <summary>On an element this watch has walked: the visit it was walked for.</summary>
    private static readonly DependencyProperty SeenProperty = DependencyProperty.RegisterAttached(
        "TextSizeSeen", typeof(object), typeof(TextSizeWatch), new PropertyMetadata(null));

    private readonly HashSet<DependencyObject> _changed = [];
    private AccessibilityService? _accessibility;
    private FrameworkElement? _page;
    private WeakReference<TextSizeWatch>? _visit;
    private bool _layoutPending;
    private bool _newOnly;
    private bool _queued;

    /// <summary>Whole pages walked since this watch was made.</summary>
    internal int Walks { get; private set; }

    /// <summary>Elements visited since this watch was made, the first walks and everything after them.</summary>
    internal long Visits { get; private set; }

    /// <summary>A page is being watched for what it draws.</summary>
    internal bool Watching => _visit != null;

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
        if (page.IsLoaded) WalkWhenSettled();
        else page.Loaded += OnLoaded;
    }

    /// <summary>
    /// Watches the viewer page the shell's frame shows, after its navigation has walked it: rows, cards and episodes that load later take
    /// the app's text size too. The Admin shell and Settings watch what they draw themselves, and two watches on one page would take each
    /// other's marks.
    /// </summary>
    internal void WatchViewerPage(AccessibilityService? accessibility, object? content)
    {
        if (content is not FrameworkElement page || content is Views.Admin.AdminShellPage or Views.SettingsPage) { Stop(); return; }
        Start(accessibility, page, newOnly: true);
    }

    /// <summary>Forgets the page: what it reports from now on is ignored.</summary>
    internal void Stop()
    {
        if (_page != null) _page.Loaded -= OnLoaded;
        _page = null;
        _visit = null;
        _layoutPending = false;
        _changed.Clear();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (_page == null || !ReferenceEquals(sender, _page)) return;
        _page.Loaded -= OnLoaded;
        WalkWhenSettled();
    }

    /// <summary>After the page's own first layout, so a size its layout code assigns on arrival is the one that is enlarged.</summary>
    private void WalkWhenSettled()
    {
        var page = _page;
        if (!queue.TryEnqueue(DispatcherQueuePriority.Low, () => { if (ReferenceEquals(page, _page) && _visit == null) Walk(); })) Walk();
    }

    private void Walk()
    {
        if (_page is not { } page || _accessibility is not { } accessibility) return;
        var enlarges = accessibility.ChangesText;
        // Templates are applied first, so a control's text is sized from its own value and not from an already scaled parent.
        if (enlarges) page.UpdateLayout();
        Walks++;
        // Back at the default, the walk puts kept text back, what is drawn from now on is already right and nothing is watched.
        if (enlarges) _visit = new(this);
        if (_newOnly) accessibility.ApplySavedToNew(page, Seen);
        else accessibility.ApplySaved(page, Seen);
    }

    /// <summary>Marks a walked element and, where it can be given new content, listens to it.</summary>
    private void Seen(DependencyObject node)
    {
        Visits++;
        if (_visit == null || node is not FrameworkElement element) return;
        element.SetValue(SeenProperty, _visit);
        // A loading page can reveal a ScrollViewer's first template without resizing its parent.
        if (element is Panel or Border or ContentPresenter or UserControl or ScrollViewer)
        {
            element.SizeChanged -= OnSizeChanged;
            element.SizeChanged += OnSizeChanged;
        }
        if (element is ListViewBase list)
        {
            list.ContainerContentChanging -= OnRow;
            list.ContainerContentChanging += OnRow;
        }
        else if (element is ItemsRepeater repeater)
        {
            repeater.ElementPrepared -= OnElement;
            repeater.ElementPrepared += OnElement;
        }
    }

    private bool Watches(DependencyObject node) => _visit != null && ReferenceEquals(node.GetValue(SeenProperty), _visit);

    /// <summary>A panel replaced its children without necessarily resizing, or a host mounted a new subtree inside its template.</summary>
    internal static void Rebuilt(FrameworkElement host, DependencyObject? content = null)
    {
        if (host.GetValue(SeenProperty) is not WeakReference<TextSizeWatch> visit ||
            !visit.TryGetTarget(out var watch) || visit != watch._visit) return;
        // Unlike SizeChanged, a rebuild can be reported before the new controls have templates.
        watch._layoutPending = true;
        watch.Changed(content ?? host);
    }

    // An element left from an earlier visit stops reporting the first time it does.
    private void OnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var element = (FrameworkElement)sender;
        if (Watches(element)) Changed(element);
        else element.SizeChanged -= OnSizeChanged;
    }

    private void OnRow(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!Watches(sender)) { sender.ContainerContentChanging -= OnRow; return; }
        // A recycled row can be handed new content without changing size.
        Changed(args.ItemContainer);
    }

    private void OnElement(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (!Watches(sender)) { sender.ElementPrepared -= OnElement; return; }
        Changed(args.Element);
    }

    /// <summary>Collects what changed and looks at it once, after the layout or list pass that reported it.</summary>
    private void Changed(DependencyObject node)
    {
        _changed.Add(node);
        if (_queued) return;
        _queued = true;
        if (!queue.TryEnqueue(SizeNew)) _queued = false;
    }

    private void SizeNew()
    {
        if (_layoutPending)
        {
            _layoutPending = false;
            _page?.UpdateLayout();
        }
        _queued = false;
        var changed = _changed.ToArray();
        _changed.Clear();
        if (_visit == null || _accessibility is not { } accessibility) return;
        foreach (var node in changed)
        {
            // A list row not walked yet is new as a whole; otherwise only a child not walked yet is.
            if (!Watches(node)) { accessibility.ApplySavedToNew(node, Seen); continue; }
            SizeNewBelow(accessibility, node, node is SelectorItem ? int.MaxValue : 1);
        }
    }

    /// <summary>Walks each child that is new, looking below a walked one only as far as <paramref name="depth"/> allows.</summary>
    private void SizeNewBelow(AccessibilityService accessibility, DependencyObject node, int depth)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
        {
            var child = VisualTreeHelper.GetChild(node, index);
            Visits++;
            // A control walked while it was collapsed had no template yet: what its template built since is new.
            if (!Watches(child) || child is Control && VisualTreeHelper.GetChildrenCount(child) > 0 && !Watches(VisualTreeHelper.GetChild(child, 0)))
                accessibility.ApplySavedToNew(child, Seen);
            else if (depth > 1) SizeNewBelow(accessibility, child, depth - 1);
        }
    }
}
