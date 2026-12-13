using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Models.Collections;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Localization;
using SiloPlayer.Services;

namespace SiloPlayer.Controls;

/// <summary>
/// What the Allow for… dialog is about: a personal collection (kept live when it is a manual one the acting primary profile made,
/// otherwise copied) or a visible server collection, which is always allowed live (official #5951).
/// </summary>
public sealed record AllowCollectionTarget(string Id, string Name, AllowedCollectionScope Scope, bool Live, string? CreatorProfileId = null)
{
    public static AllowCollectionTarget Personal(Collection collection)
        => new(collection.Id, collection.Name, AllowedCollectionScope.Personal, collection.CollectionType == "manual", collection.CreatorProfileId);
    public static AllowCollectionTarget Server(string id, string name) => new(id, name, AllowedCollectionScope.Server, true);
    public bool IsServer => Scope == AllowedCollectionScope.Server;
}

public sealed class AllowCollectionDialog : ContentDialog
{
    private readonly TitleAllowanceSession _owner;
    private readonly AllowCollectionTarget _collection;
    private readonly StackPanel _rows = new() { Spacing = 12 };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _retry = new() { Content = AppStrings.Get("common.retry", fallback: "Retry"), Visibility = Visibility.Collapsed };
    private readonly HashSet<string> _uncertainCopies = [];
    private readonly Dictionary<string, int> _added = [];
    private bool _open, _busy, _loaded;

    public AllowCollectionDialog(TitleAllowanceSession owner, Collection collection) : this(owner, AllowCollectionTarget.Personal(collection)) { }

    public AllowCollectionDialog(TitleAllowanceSession owner, AllowCollectionTarget collection)
    {
        _owner = owner; _collection = collection;
        void RefreshTitle()
        {
            Title = AppStrings.Get("web.profiles.allow.title", new Dictionary<string, object?> { ["name"] = collection.Name });
            CloseButtonText = AppStrings.Get("common.done", fallback: "Done");
        }
        RefreshTitle(); AppLocalization.Register(this, RefreshTitle);
        var content = new StackPanel { Spacing = 12, MinWidth = 280, MaxWidth = 440 };
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap };
        if (collection.IsServer)
        {
            void RefreshDescription() => description.Text = AppStrings.Get("web.profiles.allow.serverCollectionLive", fallback: ServerDescription);
            RefreshDescription(); AppLocalization.Register(this, RefreshDescription);
        }
        else description.Text = collection.Live
            ? "Allow every movie and series in this collection, including titles added later. Library access still applies."
            : "Allow the movies and series this collection holds now. Titles added later are not allowed. Library access still applies.";
        content.Children.Add(description);
        content.Children.Add(_rows); content.Children.Add(_error); content.Children.Add(_retry);
        Content = new ScrollViewer { Content = content, MaxHeight = 520, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Opened += async (_, _) => { _open = true; await RefreshAsync(); };
        Closed += (_, _) => _open = false;
        _retry.Click += async (_, _) => await RefreshAsync();
    }
    /// <summary>Official #5951 text (en.json at 82d2a3b42) until the catalog carries it.</summary>
    internal const string ServerDescription = "Ticked profiles can watch every title in this collection even if it is above their limit. Titles added as the collection updates are allowed too.";
    // A server collection has no creator: the acting primary profile and the server's own visibility decide, not ownership.
    private bool Current => _open && _owner.IsCurrent && (_collection.IsServer || _collection.CreatorProfileId == _owner.Owner.ProfileId);
    private async Task RefreshAsync()
    {
        if (!Current || _busy) return;
        _busy = true; _loaded = false; _rows.IsHitTestVisible = false; _retry.Visibility = Visibility.Collapsed;
        try
        {
            // An uncertain copy is never repeated automatically. Read the resulting title list first.
            foreach (var profile in _uncertainCopies.ToArray())
            {
                await _owner.RunAsync((api, owner, ct) => api.GetAllowedTitlesAsync(owner, profile, ct: ct));
                _uncertainCopies.Remove(profile);
            }
            var standing = new Dictionary<string, bool>();
            if (_collection.Live)
                foreach (var profile in _owner.LimitedProfiles)
                {
                    var collections = await _owner.RunAsync((api, owner, ct) => _collection.IsServer
                        ? api.GetAllowedServerCollectionsAsync(owner, profile.Id, ct)
                        : api.GetAllowedCollectionsAsync(owner, profile.Id, ct));
                    standing[profile.Id] = collections.Items.Any(collection => collection.CollectionId == _collection.Id);
                }
            if (!Current) return;
            _rows.Children.Clear(); _rows.IsHitTestVisible = true; _error.Text = "";
            foreach (var profile in _owner.LimitedProfiles)
            {
                var label = new StackPanel { Spacing = 2 };
                label.Children.Add(new TextBlock { Text = profile.Name, TextWrapping = TextWrapping.Wrap });
                label.Children.Add(new TextBlock { Text = TitleAllowanceSession.DescribeLimit(profile.MaxContentRating, profile.MaxAdvisoryAge), FontSize = 12, TextWrapping = TextWrapping.Wrap });
                if (_added.TryGetValue(profile.Id, out var added)) label.Children.Add(new TextBlock { Text = $"{added} titles newly allowed", FontSize = 12, TextWrapping = TextWrapping.Wrap });
                var row = ProfilePicture.AllowanceRow(profile.Name, profile.AvatarUrl, label);
                if (_collection.Live)
                {
                    var check = new CheckBox
                    {
                        Content = row, IsChecked = standing[profile.Id], Tag = profile.Id,
                        HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(check, profile.Name);
                    check.Click += async (_, _) => { var desired = check.IsChecked == true; check.IsChecked = standing[profile.Id]; await ChangeAsync(profile.Id, desired); };
                    _rows.Children.Add(check);
                }
                else
                {
                    var button = new Button { Content = AppStrings.Get("web.profiles.allow.allowCurrent", fallback: "Allow current titles"), Tag = profile.Id };
                    button.Click += async (_, _) => await ChangeAsync(profile.Id, true);
                    // The button stands under the text, so the picture keeps to the name rather than the row's middle.
                    ((FrameworkElement)row.Children[0]).VerticalAlignment = VerticalAlignment.Top;
                    label.Children.Add(button); _rows.Children.Add(row);
                }
            }
            _loaded = true;
        }
        catch (OperationCanceledException) { if (_open) _error.Text = "The profile or access changed. Reopen this dialog."; }
        catch { if (Current) { _error.Text = "Couldn’t load collection allowances. Retry before changing them."; _retry.Visibility = Visibility.Visible; } }
        finally { _busy = false; }
    }
    private async Task ChangeAsync(string profile, bool allowed)
    {
        if (!Current || _busy || !_loaded) return;
        _busy = true; _rows.IsHitTestVisible = false; string? failure = null;
        try
        {
            if (_collection.Live)
                await _owner.RunAsync((api, owner, ct) => _collection.IsServer
                    ? api.SetServerCollectionAsync(owner, profile, _collection.Id, allowed, ct)
                    : api.SetCollectionAsync(owner, profile, _collection.Id, allowed, ct));
            else
            {
                _uncertainCopies.Add(profile);
                var result = await _owner.RunAsync((api, owner, ct) => api.CopyCollectionAsync(owner, profile, _collection.Id, ct));
                _uncertainCopies.Remove(profile); _added[profile] = result.Added;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            // A refusal the server explains (official #5885) is a known outcome: nothing was allowed or copied.
            if (TitleAllowanceSession.RefusalText(error) is { } refusal) { failure = refusal; _uncertainCopies.Remove(profile); }
            else failure = "Couldn’t confirm the change. Retry refreshes the state; it does not copy again.";
        }
        finally { _busy = false; }
        if (!Current) return;
        await RefreshAsync();
        if (Current && failure != null) { _error.Text = failure; _retry.Visibility = Visibility.Visible; }
    }
}
