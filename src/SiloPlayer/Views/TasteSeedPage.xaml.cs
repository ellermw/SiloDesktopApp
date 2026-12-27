using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SiloPlayer.Controls;
using SiloPlayer.Converters;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.ViewModels;
using Windows.Foundation;
using Shapes = Microsoft.UI.Xaml.Shapes;

namespace SiloPlayer.Views;

/// <summary>"Pick what you love", as the WebUI's <c>pages/TasteSeed.tsx</c> draws it (official #6451).</summary>
public sealed partial class TasteSeedPage : Page
{
    public TasteSeedViewModel ViewModel { get; } = App.Services.GetRequiredService<TasteSeedViewModel>();
    public IReadOnlyList<int> SkeletonItems { get; } = Enumerable.Range(0, 24).ToArray();
    private bool _returningFromSettings;
    private long _visit;
    private bool _active;
    private int _roundNumber;
    private double _width;
    private bool _roundLayout;
    private double _cardWidth = 147;
    private bool Narrow => _width < 640;
    private string? _panelKey, _roundKey, _noticeKey, _roundNoticeKey, _nextKey;
    private readonly HashSet<string> _openGroups = new(StringComparer.Ordinal);
    private TasteSeedSaveException? _panelError;

    public TasteSeedPage()
    {
        InitializeComponent();
        AppLocalization.Register(this, () =>
        {
            _panelKey = _roundKey = _noticeKey = _roundNoticeKey = _nextKey = null;
            DoneButton.Tag = FooterDoneButton.Tag = TasteBackButton.Tag = null;
            TastePickSlots.Children.Clear();
            ViewModel.RefreshLocalization();
        });
        TasteItemsGrid.ItemsSource = ViewModel.Items;
        TasteRoundGrid.ItemsSource = ViewModel.RoundItems;
        TasteTitleRow.Children.Insert(0, WebUiIcon.Create("sparkles", 20, Res("AccentTextBrush")));
        SizeChanged += (_, _) => { UpdateHeights(); RenderPicks(); };
        TasteHeaderBorder.SizeChanged += (_, _) => UpdateHeights();
        TasteSavePanel.SizeChanged += (_, _) => UpdateHeights();
        TasteFooter.SizeChanged += (_, _) => UpdateHeights();
    }

    // Columns are settled before the first measure, so no card is drawn at one size and moved to another.
    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width) && availableSize.Width > 0 && availableSize.Width != _width)
        {
            _width = availableSize.Width;
            Reflow();
        }
        return base.MeasureOverride(availableSize);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ++_visit;
        _active = true;
        _returningFromSettings = e.Parameter is true;
        _roundNumber = 0;
        _openGroups.Clear();
        ViewModel.Changed -= Render;
        ViewModel.Changed += Render;
        await ViewModel.LoadAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ++_visit;
        _active = false;
        ViewModel.Changed -= Render;
        ViewModel.Cancel();
        base.OnNavigatedFrom(e);
    }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    private static string Text(string key, string fallback, params (string Name, object? Value)[] arguments)
        => AppStrings.Get(key, arguments.ToDictionary(argument => argument.Name, argument => argument.Value), fallback);

    private void Render()
    {
        if (ViewModel.Session is not { } session) return;
        var round = session.CurrentRound;
        var roundChanged = session.RoundNumber != _roundNumber;
        _roundNumber = session.RoundNumber;
        if (roundChanged) Reflow();

        TasteStatusText.Text = ViewModel.SelectionSummary;
        RenderPicks();
        SkipButton.Content = _returningFromSettings || session.NeedsRefresh
            ? Text("common.cancel", "Cancel") : Text("web.home.tasteSeed.skip", "Skip");
        SkipButton.IsEnabled = !session.IsSaving;
        var lastRound = session.LastRound;
        DoneButton.Visibility = Show(!lastRound);
        RenderDone(DoneButton, session);
        RenderDone(FooterDoneButton, session);
        RenderSavePanel(session);

        TasteRoundHeader.Visibility = Show(round != null);
        if (round != null) RenderRoundHeader(session, round);
        var failed = session.LoadError != null && !session.RoundFailed;
        var loading = round == null && !failed && session.IsLoading && !session.HasItems;
        TasteItemsGrid.Visibility = Show(round == null && ViewModel.Items.Count > 0);
        TasteRoundGrid.Visibility = Show(round != null);
        TasteSkeletonGrid.Visibility = Show(loading);
        RenderLoadNotice(session, failed);
        TasteEmpty.Visibility = Show(round == null && session.IsEmpty);
        var end = round == null && !failed && session.HasItems && !session.IsLoading;
        var loadingMore = end && session.IsFetchingNextPage;
        TasteBrowseEnd.Visibility = Show(end);
        TasteLoadingMore.Visibility = Show(loadingMore);
        TasteLoadingRing.IsActive = loadingMore;
        TasteEndText.Visibility = Show(end && !session.MoreToBrowse && !session.IsFetching);

        RenderFooter(session, round, lastRound);
        UpdateHeights();
        if (roundChanged) MoveToRound(round != null);
    }

    private static Visibility Show(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    // The WebUI focuses the heading when the round changes, which brings it into view.
    private void MoveToRound(bool round)
    {
        ItemsScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        var number = _roundNumber;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_active || number != _roundNumber) return;
            if (round)
            {
                TasteRoundHeading.IsTabStop = true;
                TasteRoundHeading.Focus(FocusState.Programmatic);
            }
            else
            {
                TasteRoundHeading.IsTabStop = false;
                ItemsScrollViewer.IsTabStop = true;
                ItemsScrollViewer.Focus(FocusState.Programmatic);
            }
        });
    }

    private void RenderDone(Button button, TasteSeedSession session)
    {
        button.IsEnabled = ViewModel.CanSubmit;
        var state = session.IsSaving ? "saving" : session.Ready ? "ready" : "idle";
        if (!Equals(button.Tag, state))
        {
            button.Tag = state;
            var label = session.IsSaving ? Text("web.home.tasteSeed.saving", "Saving...") : Text("web.home.tasteSeed.done", "Done");
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
            if (session.IsSaving) content.Children.Add(Spinner());
            else if (session.Ready) content.Children.Add(WebUiIcon.Create("check", 16, Res("AccentForegroundBrush")));
            content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            button.Content = content;
            AutomationProperties.SetName(button, label);
        }
    }

    private static ProgressRing Spinner() => new()
    {
        Width = 16, Height = 16, MinWidth = 16, MinHeight = 16, IsActive = true, Foreground = Res("AccentForegroundBrush"),
    };

    // The last three picks. Slots that keep their title keep their element, so no picture is read again.
    private void RenderPicks()
    {
        if (ViewModel.Session is not { } session) return;
        var picks = ViewModel.Picks;
        var slots = TastePickSlots.Children;
        var wide = _width >= 768;
        for (var index = slots.Count - 1; index >= 0; index--)
            if (slots[index] is not Button { Tag: string id } || picks.All(pick => pick.ContentId != id))
                slots.RemoveAt(index);
        for (var index = 0; index < picks.Count; index++)
        {
            var pick = picks[index];
            var held = slots.OfType<Button>().FirstOrDefault(slot => Equals(slot.Tag, pick.ContentId));
            var at = held == null ? -1 : slots.IndexOf(held);
            if (at != index)
            {
                if (at >= 0) slots.RemoveAt(at);
                slots.Insert(index, held ?? PickSlot(pick));
            }
            var button = (Button)slots[index];
            button.Width = wide ? 32 : 28;
            button.Height = wide ? 48 : 40;
            button.IsEnabled = !session.LockPicks && !pick.IsLocked;
            AutomationProperties.SetName(button, Text("web.home.tasteSeed.deselectTitle", "Deselect {title}", ("title", pick.Title)));
            var overlay = (Border)((Grid)button.Content).Children[^1];
            var locked = pick.IsLocked;
            if (!Equals(overlay.Tag, locked))
            {
                overlay.Tag = locked;
                overlay.Child = WebUiIcon.Create(locked ? "lock" : "x-mark", locked ? 14 : 16, new SolidColorBrush(Colors.White));
                overlay.Opacity = locked ? 1 : 0;
            }
        }
        for (var index = picks.Count; index < TasteSeedSession.MinimumPicks; index++)
        {
            var empty = EmptySlot();
            empty.Width = wide ? 32 : 28;
            empty.Height = wide ? 48 : 40;
            slots.Add(empty);
        }
    }

    private Button PickSlot(TasteSeedItemViewModel pick)
    {
        var heart = WebUiIcon.Create("heart", 14, new SolidColorBrush(TasteSeedCard.PickedFill));
        if (heart.Child is Canvas canvas)
            foreach (var path in canvas.Children.OfType<Shapes.Path>()) path.Fill = new SolidColorBrush(TasteSeedCard.PickedFill);
        var art = new Grid { Background = Res("SurfaceRaisedBrush") };
        art.Children.Add(heart);
        if (!string.IsNullOrWhiteSpace(pick.Item.PosterUrl))
        {
            var image = new Image { Stretch = Stretch.UniformToFill, FlowDirection = FlowDirection.LeftToRight };
            image.Source = new UrlToImageSourceConverter().Convert(pick.Item.PosterUrl, typeof(ImageSource), 32d, "") as ImageSource;
            image.ImageFailed += (_, _) => image.Source = null;
            art.Children.Add(image);
        }
        var overlay = new Border { Background = new SolidColorBrush(Windows.UI.Color.FromArgb(153, 0, 0, 0)), Opacity = 0 };
        art.Children.Add(overlay);
        art.SizeChanged += (_, args) => TasteSeedCard.RoundCorners(art, args.NewSize.Width, args.NewSize.Height, 6);
        var button = new Button
        {
            Tag = pick.ContentId, Content = art, Padding = new(0), MinWidth = 0, MinHeight = 0, BorderThickness = new(0),
            CornerRadius = new(6), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch, UseSystemFocusVisuals = true,
        };
        var hovered = false;
        void Reveal() => overlay.Opacity = pick.IsLocked || hovered || button.FocusState == FocusState.Keyboard ? 1 : 0;
        button.PointerEntered += (_, _) => { hovered = true; Reveal(); };
        button.PointerExited += (_, _) => { hovered = false; Reveal(); };
        button.GotFocus += (_, _) => Reveal();
        button.LostFocus += (_, _) => Reveal();
        button.Click += (_, _) => ViewModel.Session?.Toggle(pick.ContentId, false);
        return button;
    }

    private static Grid EmptySlot()
    {
        var muted = Res("SecondaryTextBrush");
        var slot = new Grid();
        slot.Children.Add(new Shapes.Rectangle { Fill = Res("SurfaceBrush"), RadiusX = 6, RadiusY = 6 });
        slot.Children.Add(new Shapes.Rectangle
        {
            Stroke = muted, StrokeThickness = 1, StrokeDashArray = [3, 3], RadiusX = 6, RadiusY = 6, Opacity = .4,
        });
        var heart = WebUiIcon.Create("heart", 14, muted);
        heart.HorizontalAlignment = HorizontalAlignment.Center;
        heart.VerticalAlignment = VerticalAlignment.Center;
        slot.Children.Add(heart);
        AutomationProperties.SetAccessibilityView(slot, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return slot;
    }

    private void RenderRoundHeader(TasteSeedSession session, TasteSeedRound round)
    {
        var total = session.TotalRounds;
        var narrow = Narrow;
        var key = $"{session.RoundNumber}|{total}|{narrow}|{string.Join('\u001f', round.Genres)}";
        if (_roundKey == key) return;
        _roundKey = key;
        Grid.SetRow(TasteRoundGenres, narrow ? 1 : 0);
        Grid.SetColumn(TasteRoundGenres, narrow ? 0 : 1);
        Grid.SetColumnSpan(TasteRoundGenres, narrow ? 3 : 1);
        TasteRoundHeader.RowSpacing = narrow && round.Genres.Count > 0 ? 8 : 0;
        TasteRoundGenres.Children.Clear();
        foreach (var genre in round.Genres)
        {
            TasteRoundGenres.Children.Add(new Border
            {
                Background = Res("SurfaceRaisedBrush"), CornerRadius = new(12), Padding = new(12, 4, 12, 4),
                Child = new TextBlock
                {
                    Text = genre, FontSize = 12, FontWeight = FontWeights.Medium, Foreground = Res("SecondaryTextBrush"),
                    TextReadingOrder = TextReadingOrder.DetectFromContent,
                },
            });
        }
        var segments = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        for (var step = 0; step < total; step++)
            segments.Children.Add(new Border
            {
                Width = narrow ? 16 : 24, Height = 4, CornerRadius = new(2),
                Background = Res(step < session.RoundNumber ? "AccentBrush" : "BorderBrush"),
            });
        AutomationProperties.SetAccessibilityView(segments, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        TasteRoundSteps.Children.Clear();
        TasteRoundSteps.Children.Add(segments);
        TasteRoundSteps.Children.Add(new TextBlock
        {
            Text = Text("web.ui.stepDialog.stepCount", "Step {step} of {total}", ("step", session.RoundNumber), ("total", total)),
            FontSize = 12, FontWeight = FontWeights.Medium, Foreground = Res("SecondaryTextBrush"), VerticalAlignment = VerticalAlignment.Center,
        });
    }

    private void RenderFooter(TasteSeedSession session, TasteSeedRound? round, bool lastRound)
    {
        var shown = round != null || session.CanRefine;
        TasteFooter.Visibility = Show(shown);
        if (!shown) return;
        TasteFooter.BorderThickness = new(0, round == null ? 1 : 0, 0, 0);
        TasteBackButton.Visibility = Show(round != null);
        TasteBackButton.IsEnabled = !session.IsSaving && !session.IsFetchingNextPage;
        if (TasteBackButton.Tag == null)
        {
            var back = Text("common.back", "Back");
            TasteBackButton.Tag = back;
            TasteBackButton.Content = Labelled(back, ArrowBack(), null);
            AutomationProperties.SetName(TasteBackButton, back);
        }
        FooterDoneButton.Visibility = Show(lastRound);
        var failed = !lastRound && session.RoundFailed;
        var next = !lastRound && !failed && session.CanRefine;
        TasteNextButton.Visibility = Show(next);
        TasteNextButton.IsEnabled = !session.IsFetching && !session.IsSaving;
        if (next)
        {
            var busy = session.RequestingRound && session.IsFetchingNextPage;
            var key = $"{round != null}|{busy}";
            if (_nextKey != key)
            {
                _nextKey = key;
                var label = round != null ? Text("web.onboarding.tour.next", "Next")
                    : Text("web.settings.personalize.refineTitle", "Refine your taste profile");
                var ink = Res("AccentForegroundBrush");
                UIElement? lead = busy ? Spinner() : round == null ? WebUiIcon.Create("sparkles", 16, ink) : null;
                TasteNextButton.Content = Labelled(label, lead, WebUiIcon.Create("arrow-right", 16, ink));
                AutomationProperties.SetName(TasteNextButton, label);
            }
        }
        TasteRoundNotice.Visibility = Show(failed);
        if (!failed) { _roundNoticeKey = null; TasteRoundNotice.Child = null; return; }
        var retrying = session.IsFetching || session.IsSaving;
        var notice = $"{RuntimeHelpers.GetHashCode(session.LoadError)}|{retrying}";
        if (_roundNoticeKey == notice) return;
        _roundNoticeKey = notice;
        TasteRoundNotice.Child = RefreshFailedNotice(session.LoadError, retrying, () => _ = ViewModel.RefineAsync(), compact: true);
    }

    private static StackPanel Labelled(string label, UIElement? lead, UIElement? trail)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (lead != null) content.Children.Add(lead);
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        if (trail != null) content.Children.Add(trail);
        return content;
    }

    // A path, unlike the shared SVG arrow, mirrors with a right-to-left page as the forward arrow does.
    private static Viewbox ArrowBack()
    {
        var canvas = new Canvas { Width = 24, Height = 24 };
        var path = WebUiIcon.CreatePath("M19 12H5 M12 19l-7-7 7-7");
        path.Stroke = Res("PrimaryTextBrush");
        canvas.Children.Add(path);
        return new Viewbox { Width = 16, Height = 16, Child = canvas, IsHitTestVisible = false };
    }

    private void RenderLoadNotice(TasteSeedSession session, bool failed)
    {
        TasteLoadNotice.Visibility = Show(failed);
        if (!failed) { _noticeKey = null; TasteLoadNotice.Child = null; return; }
        var key = $"{RuntimeHelpers.GetHashCode(session.LoadError)}|{session.IsFetching}";
        if (_noticeKey == key) return;
        _noticeKey = key;
        TasteLoadNotice.Child = RefreshFailedNotice(session.LoadError, session.IsFetching, () => _ = ViewModel.RetryLoadAsync(), compact: false);
    }

    private static Border RefreshFailedNotice(Exception? error, bool retrying, Action retry, bool compact)
    {
        var message = Text("web.recommendations.loadFailed", "Failed to load recommendations.");
        if (error is OperationCanceledException or TimeoutException)
            message = Text("web.common.ui.refreshFailed.timeout", "{message}", ("message", message));
        var text = new TextBlock
        {
            Text = message, FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
            Foreground = Res("SecondaryTextBrush"), MaxWidth = compact ? 260 : double.PositiveInfinity,
        };
        AutomationProperties.SetLiveSetting(text, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        var button = new Button
        {
            Content = Text("common.tryAgain", "Try again"), Style = (Style)Application.Current.Resources["OutlineButtonStyle"],
            Padding = new(12, 4, 12, 4), MinHeight = 32, IsEnabled = !retrying, VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => retry();
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(button, 1);
        row.Children.Add(text);
        row.Children.Add(button);
        return new Border
        {
            Child = row, Background = Res("CardBackgroundBrush"), CornerRadius = new(22),
            Padding = compact ? new Thickness(20, 4, 20, 4) : new Thickness(20, 16, 20, 16),
        };
    }

    // The recovery panel of an unfinished save (TasteSeedSaveProgress.tsx).
    private void RenderSavePanel(TasteSeedSession session)
    {
        var error = session.SaveError;
        TasteSavePanel.Visibility = Show(error != null);
        if (error == null)
        {
            _panelKey = null;
            _panelError = null;
            _openGroups.Clear();
            TasteSaveContent.Children.Clear();
            return;
        }
        var key = $"{RuntimeHelpers.GetHashCode(error)}|{session.IsRecovering}|{session.PendingUnavailable}|{session.CanSkipPending}|{session.MissingIds.Count}";
        if (_panelKey == key) return;
        var fresh = !ReferenceEquals(_panelError, error);
        _panelKey = key;
        _panelError = error;
        if (fresh) _openGroups.Clear();
        TasteSaveContent.Children.Clear();
        if (session.NeedsRefresh)
        {
            var removal = session.PendingIsRemoval;
            var unavailable = session.PendingUnavailable;
            var missing = session.MissingIds;
            if (unavailable)
                TasteSaveContent.Children.Add(PanelText(Text("error.not_found", "That couldn’t be found. It may have been removed.")));
            var label = Text("web.catalog.page.favorites", "Favorites") + " · " + Text("web.watchTogether.hub.recentUnknown", "Status unavailable");
            if (unavailable || fresh && removal) _openGroups.Add("pending");
            var buttons = new WrapPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
            buttons.Children.Add(PanelButton(Text("web.settings.sessions.refresh", "Refresh"), !session.IsRecovering, RefreshPending_Click));
            if (!unavailable)
                buttons.Children.Add(PanelButton(removal ? Text("web.item.menu.removeFromFavorites", "Remove from Favorites")
                    : Text("web.item.menu.addToFavorites", "Add to Favorites"), !session.IsRecovering, RetryPending_Click));
            if (session.CanSkipPending)
                buttons.Children.Add(PanelButton(Text("web.home.tasteSeed.skip", "Skip"), !session.IsRecovering, SkipPending_Click));
            // The unconfirmed titles with their choices at the far side, or under them on a narrow page.
            var choice = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            choice.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            choice.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            choice.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            choice.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (Group(session, "pending", label, missing, missing.Count) is { } pending) choice.Children.Add(pending);
            buttons.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetRow(buttons, Narrow ? 1 : 0);
            Grid.SetColumn(buttons, Narrow ? 0 : 1);
            choice.Children.Add(buttons);
            TasteSaveContent.Children.Add(choice);
        }
        else
        {
            var cause = PanelText(TasteSeedViewModel.SaveFailureText(error.InnerException));
            cause.FontWeight = FontWeights.Medium;
            TasteSaveContent.Children.Add(cause);
        }
        if (Group(session, "added", Text("web.common.toast.favorites.added", "Added to favorites"),
                error.Confirmed.Where(entry => entry.Value).Select(entry => entry.Key).ToList(), error.Added) is { } added)
            TasteSaveContent.Children.Add(added);
        if (Group(session, "removed", Text("web.common.toast.favorites.removed", "Removed from favorites"),
                error.Confirmed.Where(entry => !entry.Value).Select(entry => entry.Key).ToList(), error.Removed) is { } removed)
            TasteSaveContent.Children.Add(removed);
    }

    private static TextBlock PanelText(string text) => new()
    {
        Text = text, FontSize = 14, TextWrapping = TextWrapping.Wrap, TextReadingOrder = TextReadingOrder.DetectFromContent,
    };

    private static Button PanelButton(string label, bool enabled, RoutedEventHandler click)
    {
        var button = new Button
        {
            Content = label, Style = (Style)Application.Current.Resources["OutlineButtonStyle"],
            Padding = new(12, 4, 12, 4), MinHeight = 32, IsEnabled = enabled,
        };
        button.Click += click;
        return button;
    }

    // "Label · count", which opens to the titles when all of them are known.
    private FrameworkElement? Group(TasteSeedSession session, string name, string label, IReadOnlyList<string> ids, int count)
    {
        if (count == 0) return null;
        var summary = $"{label} · {count}";
        var titles = ids.Select(session.Find).Where(item => item != null).Select(item => item!.Title).ToList();
        if (titles.Count != count) return PanelText(summary);
        var list = new StackPanel { Margin = new(20, 4, 0, 0), Visibility = Show(_openGroups.Contains(name)) };
        foreach (var title in titles) list.Children.Add(PanelText(title));
        var marker = new FontIcon { Glyph = _openGroups.Contains(name) ? "\uE70D" : "\uE76C", FontSize = 10 };
        var head = new Button
        {
            Style = (Style)Application.Current.Resources["GhostButtonStyle"], Padding = new(0), MinHeight = 24,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { marker, PanelText(summary) } },
        };
        AutomationProperties.SetName(head, summary);
        head.Click += (_, _) =>
        {
            if (!_openGroups.Remove(name)) _openGroups.Add(name);
            list.Visibility = Show(_openGroups.Contains(name));
            marker.Glyph = _openGroups.Contains(name) ? "\uE70D" : "\uE76C";
        };
        return new StackPanel { Children = { head, list } };
    }

    private async void RefreshPending_Click(object sender, RoutedEventArgs e)
    {
        var visit = _visit;
        var notice = await ViewModel.RefreshPendingAsync();
        if (visit == _visit && notice == TasteSeedRecoveryNotice.RefreshFailed)
            Toast?.Error(Text("web.item.toast.refreshFailed", "Refresh failed"));
    }

    private async void RetryPending_Click(object sender, RoutedEventArgs e)
    {
        var visit = _visit;
        var (notice, added) = await ViewModel.RetryPendingAsync();
        if (visit != _visit) return;
        switch (notice)
        {
            case TasteSeedRecoveryNotice.Added:
                Toast?.Success(Text("web.common.toast.favorites.added", "Added to favorites"));
                break;
            case TasteSeedRecoveryNotice.Removed:
                Toast?.Success(Text("web.common.toast.favorites.removed", "Removed from favorites"));
                break;
            case TasteSeedRecoveryNotice.Unknown:
                if (added > 0) Toast?.Success(Text("web.home.tasteSeed.added", "Added {count} favorites", ("count", added)));
                Toast?.Error(Text("web.watchTogether.hub.recentUnknown", "Status unavailable"));
                break;
            case TasteSeedRecoveryNotice.UpdateFailed:
                Toast?.Error(Text("web.common.toast.favorites.updateFailed", "Failed to update favorites"));
                break;
        }
    }

    private void SkipPending_Click(object sender, RoutedEventArgs e) => ViewModel.SkipPending();

    private static ToastService? Toast => App.Services.GetService<ToastService>();

    private void Back_Click(object sender, RoutedEventArgs e) => ViewModel.Back();

    private void Next_Click(object sender, RoutedEventArgs e) => _ = ViewModel.RefineAsync();

    private void Cancel_Click(object sender, RoutedEventArgs e)
        => ReturnFromPicker(completed: false);

    private async void Done_Click(object sender, RoutedEventArgs e) => await SubmitAndReturnAsync();

    private async Task SubmitAndReturnAsync()
    {
        if (Frame is not { } frame || !ReferenceEquals(frame.Content, this)) return;
        var visit = _visit;
        var auth = App.Services.GetRequiredService<AuthService>();
        var profileId = auth.SelectedProfileId;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        var owner = client.CaptureIdentityContext();
        var saved = await ViewModel.SubmitAsync();
        var outcome = ViewModel.LastOutcome;
        if (!client.IsCurrentIdentityContext(owner) || auth.SelectedProfileId != profileId) return;
        if (saved && outcome is { Sent: true })
        {
            if (outcome.Added > 0 || outcome.Removed == 0) Toast?.Success(ViewModel.StatusMessage ?? "");
            if (outcome.Removed > 0) Toast?.Success(Text("web.common.toast.favorites.removed", "Removed from favorites"));
        }
        var stillHere = visit == _visit && ReferenceEquals(frame.Content, this);
        // An unfinished save only has a recovery panel while its visit is still mounted.
        if (!saved && outcome is { Sent: true } && (outcome.Failure != null || !stillHere))
            Toast?.Error(TasteSeedViewModel.SaveFailureText(outcome.Failure ?? ViewModel.Session?.SaveError?.InnerException));
        if (!stillHere) return;
        if (saved && ReferenceEquals(App.Services.GetRequiredService<NavigationService>().Frame, frame))
            ReturnFromPicker(completed: true);
    }

    private void ReturnFromPicker(bool completed)
    {
        if (_returningFromSettings)
        {
            App.Services.GetRequiredService<NavigationService>().NavigateImmediately(typeof(SettingsPage), "Personalize");
        }
        else if (completed)
        {
            App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<RecommendationsPage>();
        }
        else
        {
            App.Services.GetRequiredService<NavigationService>().NavigateReplacingCurrentEntry<HomePage>();
        }
    }

    private void ItemsScrollViewer_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e) => CheckScroll();
    private void ItemsScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e) => CheckScroll();
    private void TasteBody_SizeChanged(object sender, SizeChangedEventArgs e) => CheckScroll();

    // The WebUI reads on while its end marker is within 400px of the screen.
    private void CheckScroll()
    {
        if (!_active || ItemsScrollViewer.ViewportHeight <= 0) return;
        if (ItemsScrollViewer.ScrollableHeight - ItemsScrollViewer.VerticalOffset <= 400 + TasteBrowseEnd.ActualHeight)
            _ = ViewModel.LoadMoreAsync();
    }

    // Browsing fills the page. In a round the footer follows the cards, and they scroll when they do not fit.
    private void UpdateHeights()
    {
        var round = ViewModel.Session?.CurrentRound != null;
        TasteSaveScroller.MaxHeight = Math.Max(64, ActualHeight * .25 - 24);
        TasteMainRow.Height = round ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        TasteFillerRow.Height = round ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        var taken = TasteHeaderBorder.ActualHeight + TasteSavePanel.ActualHeight + TasteFooter.ActualHeight;
        ItemsScrollViewer.MaxHeight = round && ActualHeight > 0 ? Math.Max(128, ActualHeight - taken) : double.PositiveInfinity;
    }

    private void Reflow()
    {
        if (_width <= 0) return;
        var narrow = Narrow;
        var wide = _width >= 768;
        var side = narrow ? 16 : 24;
        _roundLayout = ViewModel.Session?.CurrentRound != null;

        TasteHeaderBorder.Padding = new(side, wide ? 20 : 16, side, wide ? 20 : 16);
        TasteTitleText.FontSize = narrow ? 20 : 24;
        TasteTitleText.LineHeight = narrow ? 28 : 32;
        TasteStatusText.FontSize = narrow ? 12 : 14;
        TasteStatusText.LineHeight = narrow ? 16 : 20;
        // Below 768px the title takes its own row, with the picks and the buttons under it.
        Grid.SetColumnSpan(TasteHeading, wide ? 1 : 3);
        Grid.SetRow(TastePickRow, wide ? 0 : 1);
        Grid.SetColumn(TastePickRow, wide ? 1 : 0);
        Grid.SetRow(TasteHeaderActions, wide ? 0 : 1);
        TasteHeaderGrid.RowSpacing = wide ? 0 : 12;
        TasteHeaderGrid.ColumnSpacing = wide ? 24 : 8;
        SkipButton.Padding = new(narrow ? 8 : 12, 8, narrow ? 8 : 12, 8);

        TasteBodyPanel.Padding = new(side, 20, side, _roundLayout ? 12 : 20);
        // A width of its own: inside the scroll viewer a stretched panel takes only what its children ask for.
        TasteBodyPanel.MaxWidth = _roundLayout ? 1024 : 1152;
        TasteBodyPanel.Width = Math.Min(TasteBodyPanel.MaxWidth, _width);
        TasteSaveContent.Width = Math.Max(0, Math.Min(1152, _width - 32));
        _panelKey = null;
        if (ViewModel.Session is { SaveError: not null } saving) RenderSavePanel(saving);

        var columns = _width < 640 ? 3 : _width < 768 ? 4 : _width < 1024 ? 5 : _width < 1280 ? 6 : 7;
        var roundColumns = _width < 640 ? 3 : _width < 1024 ? 4 : 6;
        var gap = narrow ? 12 : 16;
        double CardWidth(double maximum, int count) => Math.Max(40, Math.Floor((Math.Min(maximum, _width) - side * 2 - (count - 1) * gap) / count));
        _cardWidth = CardWidth(1152, columns);
        var roundWidth = CardWidth(1024, roundColumns);
        void Apply(ItemsRepeater repeater, int count, double width)
        {
            if (repeater.Layout is not UniformGridLayout layout) return;
            layout.MaximumRowsOrColumns = count;
            layout.MinColumnSpacing = gap;
            layout.MinItemWidth = width;
            layout.MinItemHeight = width * 1.5 + TasteSeedCard.CaptionHeight(narrow);
        }
        Apply(TasteItemsGrid, columns, _cardWidth);
        Apply(TasteRoundGrid, roundColumns, roundWidth);
        Apply(TasteSkeletonGrid, columns, _cardWidth);
        for (var index = 0; index < ViewModel.Items.Count; index++)
            if (TasteItemsGrid.TryGetElement(index) is TasteSeedCard card) card.Resize(_cardWidth, narrow);
        for (var index = 0; index < ViewModel.RoundItems.Count; index++)
            if (TasteRoundGrid.TryGetElement(index) is TasteSeedCard card) card.Resize(roundWidth, narrow);
        for (var index = 0; index < SkeletonItems.Count; index++)
            if (TasteSkeletonGrid.TryGetElement(index) is Grid skeleton) SizeSkeleton(skeleton);
        _roundKey = null;
        if (ViewModel.Session is { CurrentRound: { } round } session) RenderRoundHeader(session, round);
    }

    private void TasteCard_Prepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not TasteSeedCard card) return;
        var round = ReferenceEquals(sender, TasteRoundGrid);
        var source = round ? ViewModel.RoundItems : ViewModel.Items;
        if (args.Index < 0 || args.Index >= source.Count) return;
        var width = sender.Layout is UniformGridLayout { MinItemWidth: > 0 } layout ? layout.MinItemWidth : _cardWidth;
        card.Click -= Card_Click;
        card.Click += Card_Click;
        card.Bind(source[args.Index], width, Narrow);
    }

    private void TasteCard_Clearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not TasteSeedCard card) return;
        card.Click -= Card_Click;
        card.Unbind();
    }

    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if (sender is TasteSeedCard { Card: { } item }) ViewModel.Toggle(item);
    }

    private void TasteSkeleton_Prepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not Grid skeleton) return;
        if (skeleton.Children.Count == 0)
        {
            for (var row = 0; row < 3; row++)
            {
                skeleton.RowDefinitions.Add(new() { Height = GridLength.Auto });
                var box = new SkeletonBox { CornerRadius = new(row == 0 ? 12 : 4), HorizontalAlignment = HorizontalAlignment.Left };
                Grid.SetRow(box, row);
                skeleton.Children.Add(box);
            }
        }
        SizeSkeleton(skeleton);
    }

    // The placeholder takes exactly the space of a card.
    private void SizeSkeleton(Grid skeleton)
    {
        if (skeleton.Children.Count != 3) return;
        var title = Narrow ? 16d : 20d;
        skeleton.Width = _cardWidth;
        var poster = (FrameworkElement)skeleton.Children[0];
        poster.Width = _cardWidth;
        poster.Height = _cardWidth * 1.5;
        var first = (FrameworkElement)skeleton.Children[1];
        first.Width = _cardWidth * 2 / 3;
        first.Height = title;
        first.Margin = new(0, 8, 0, 0);
        var second = (FrameworkElement)skeleton.Children[2];
        second.Width = _cardWidth / 2;
        second.Height = 12;
        second.Margin = new(0, 4, 0, 2);
    }
}
