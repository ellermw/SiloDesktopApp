using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;
using Text = SiloPlayer.Core.Services.Admin.AdminTvAccessText;
using U = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The "Live" card of an access group, an account or a profile (official <c>TvAllowancesCard</c> in its <c>SubjectCard</c>). A page makes it
/// once for a subject and places it again in each tree it builds, so a draft and what is picked stay across a redraw of the page. It changes
/// in place when its data arrives; until the first answer a box of 64 holds its place.
/// </summary>
internal sealed class AdminTvAllowancesCard : IDisposable
{
    private const string SettingsHref = "/admin/settings/live-tv";
    private static readonly TimeSpan ListsKept = TimeSpan.FromSeconds(30);

    private readonly AdminTvAccessSubjectRef _subject;
    private readonly string _id;
    private readonly StackPanel _body = new() { Spacing = 12 };
    private readonly TextBlock _streams = U.Text("", 14, true);
    private readonly TextBlock _description = U.Text("", 14, true);
    private readonly Border _skeleton = Skeleton(64);
    private readonly Border? _userBody;
    private readonly StackPanel _failed = new() { Spacing = 8 };
    private readonly TextBlock _failedText = U.Text("");
    private readonly StackPanel _loaded = new() { Spacing = 12 };
    private readonly Border _everyone;
    private readonly StackPanel _groupBlock = new() { Spacing = 8 };
    private readonly TextBlock _groupTitle = U.Text("", 12, medium: true);
    private readonly Button _editGroup;
    private readonly ContentControl _groupBody = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
    private readonly TextBlock _ownTitle = U.Text("", 12, medium: true);
    private readonly TextBlock _none = U.Text("", 14, true);
    private readonly Border _list;
    private readonly StackPanel _rows = new();
    private readonly TextBlock _redundant = U.Text("", 12, true);
    private readonly Controls.WrapPanel _adding = new() { HorizontalSpacing = 8, VerticalSpacing = 8 };
    private readonly StackPanel _kindField = new() { Spacing = 4 };
    private readonly ComboBox _kind;
    private readonly AdminTvAccessPicker _source, _collection;
    private readonly Border _groupPickerHost = new();
    private AdminTvAccessPicker? _group;
    private readonly Button _add;
    private readonly TextBlock _full = U.Text("", 12, true);
    private readonly Border _reloaded;
    private readonly StackPanel _reloadedText = new() { Spacing = 4 };
    private readonly StackPanel _reloadFailed = new() { Spacing = 8 };
    private readonly TextBlock _reloadFailedText = U.Text("");
    private readonly Button _reloadRetry;
    private readonly TextBlock _saveError = U.Text("");
    private readonly TextBlock _overCap = U.Text("");
    private readonly StackPanel _commands = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Button _save, _discard;
    private readonly Dictionary<string, (string Signature, Grid Row, Button Remove)> _rowElements = new(StringComparer.Ordinal);
    private (string? Group, IReadOnlyList<AdminTvAccessItem>? Items, string? Error) _groupSignature;
    private string? _groupName;
    private Func<Control?>? _focusAfter;
    private (IReadOnlyList<AdminTvAccessOption> Items, long At)? _sources, _collections;
    private string? _groupSource;
    private bool _disposed;

    internal AdminTvAllowancesCard(AdminTvAccessApi api, AdminMonitorAuthority authority, AdminTvAccessSubjectRef subject)
    {
        _subject = subject;
        _id = "LiveAccess_" + subject.Kind;
        Model = new AdminTvAllowances(api, authority, subject);
        var label = Text.Label;
        var error = Ui.Brush("ErrorBrush");

        _failedText.TextWrapping = TextWrapping.Wrap;
        var retry = U.Action(TryAgain(), _id + "_Retry");
        retry.Click += (_, _) => _ = Model.LoadAsync(force: true);
        retry.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetLiveSetting(_failedText, AutomationLiveSetting.Assertive);
        _failed.Children.Add(_failedText);
        _failed.Children.Add(retry);

        _everyone = new Border
        {
            Child = Linked(Text.Rich(subject.Kind == "profile" ? "access.everyone.profile" : "access.everyone.card", ("label", label)), SettingsHref, _id + "_EveryoneLink"),
            Background = Tint(0.05), CornerRadius = new(U.RadiusMd), Padding = new(12, 8, 12, 8),
        };
        AutomationProperties.SetAutomationId(_everyone, _id + "_Everyone");

        var groupHead = new Grid { ColumnSpacing = 12 };
        groupHead.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        groupHead.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        groupHead.Children.Add(_groupTitle);
        _editGroup = U.Named(Ui.LinkButton(new TextBlock { Text = Text.T("access.card.editGroup"), FontSize = 12, TextDecorations = Windows.UI.Text.TextDecorations.Underline },
            Text.T("access.card.editGroup"), Ui.Muted), _id + "_EditGroup", Text.T("access.card.editGroup"));
        _editGroup.Click += (_, _) =>
        {
            if (Model.GroupId is { } group) AdminShellPage.Open(AdminRouteRequest.AccessGroup(group));
        };
        Grid.SetColumn(_editGroup, 1);
        groupHead.Children.Add(_editGroup);
        _groupBlock.Children.Add(groupHead);
        _groupBlock.Children.Add(_groupBody);
        _ownTitle.Text = Text.T("access.card.own");
        _ownTitle.Margin = new(0, 4, 0, 0);

        _none.Text = Text.T("access.card.none");
        _list = new Border { Child = _rows, BorderBrush = U.Line, BorderThickness = new(1), CornerRadius = new(U.RadiusMd) };
        AutomationProperties.SetAutomationId(_rows, _id + "_List");
        _redundant.Text = Text.T("access.card.redundant");

        var kindCaption = U.Text(Text.T("access.card.kind"), 12, medium: true);
        _kind = U.Named(new ComboBox { Width = 224, Height = 36, MinHeight = 36, FontSize = 14, CornerRadius = new(U.RadiusMd),
            Background = LogsNativeUi.Brush("AppBackgroundBrush"), BorderBrush = LogsNativeUi.Brush("InputBorderBrush") }, _id + "_Kind", Text.T("access.card.kind"));
        foreach (var kind in new[] { "all", "source", "source_group", "collection" })
            _kind.Items.Add(new ComboBoxItem { Content = Text.T("access.kind." + kind), Tag = kind });
        _kind.SelectedIndex = 1;
        _kind.SelectionChanged += (_, _) => Render();
        _kindField.Children.Add(kindCaption);
        _kindField.Children.Add(_kind);

        _source = new AdminTvAccessPicker(Text.T("access.card.source"), Text.T("access.card.pickSource"), _id + "_Source", Sources, debounce: false);
        _source.Picked += Render;
        _collection = new AdminTvAccessPicker(Text.T("access.card.collection"), Text.T("access.card.pickCollection"), _id + "_Collection", Collections, debounce: false);
        _collection.Picked += Render;

        _add = U.Action(Text.T("access.card.add"), _id + "_Add", height: 36);
        _add.VerticalAlignment = VerticalAlignment.Bottom;
        _add.Click += (_, _) => Add();
        foreach (var part in new FrameworkElement[] { _kindField, _source.Root, _groupPickerHost, _collection.Root, _add }) _adding.Children.Add(part);
        _full.Text = Text.Counted("access.card.full", AdminTvAllowances.Limit);

        _reloaded = new Border { Child = _reloadedText, Background = Tint(0.05), BorderBrush = U.Line, BorderThickness = new(1), CornerRadius = new(U.RadiusLg), Padding = new(12) };
        AutomationProperties.SetLiveSetting(_reloaded, AutomationLiveSetting.Polite);
        _reloadFailedText.Foreground = error;
        _reloadRetry = U.Action(TryAgain(), _id + "_ReloadRetry");
        _reloadRetry.HorizontalAlignment = HorizontalAlignment.Left;
        _reloadRetry.Click += (_, _) =>
        {
            _focusAfter = () => _save!.Visibility == Visibility.Visible ? _save : _kind;
            _ = Model.RetryReloadAsync();
        };
        _reloadFailed.Children.Add(_reloadFailedText);
        _reloadFailed.Children.Add(_reloadRetry);
        _saveError.Foreground = error;
        _saveError.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetAutomationId(_saveError, _id + "_Error");
        AutomationProperties.SetLiveSetting(_saveError, AutomationLiveSetting.Assertive);
        _overCap.Foreground = error;

        _save = U.Action(Text.T("access.card.save"), _id + "_Save", style: "AccentButtonStyle", height: 36);
        _save.Click += (_, _) =>
        {
            _focusAfter = () => _kind;
            _ = Model.SaveAsync();
        };
        _discard = U.Action(Text.T("access.card.discard"), _id + "_Discard", height: 36);
        _discard.Click += (_, _) =>
        {
            _focusAfter = () => _kind;
            Model.Discard();
        };
        _commands.Children.Add(_save);
        _commands.Children.Add(_discard);

        foreach (var part in new FrameworkElement[]
                 { _everyone, _groupBlock, _ownTitle, _none, _list, _redundant, _adding, _full, _reloaded, _reloadFailed, _saveError, _overCap, _commands })
            _loaded.Children.Add(part);

        var title = Text.T("access.card.title", ("label", label));
        _description.Text = Text.T("access.card.description." + subject.Kind, ("label", label));
        AutomationProperties.SetAutomationId(_description, _id + "_Description");

        FrameworkElement shell;
        if (subject.Kind == "user")
        {
            // One of the account's Access & limits cards, and looks it.
            _body.Children.Add(_skeleton);
            _body.Children.Add(_failed);
            _body.Children.Add(_loaded);
            _userBody = new Border { Child = _body, Padding = new(AdminUsersUi.Gutter, 14, AdminUsersUi.Gutter, 14) };
            shell = AdminUsersUi.DetailCard(title, _description.Text, null, _userBody, id: _id);
        }
        else
        {
            if (subject.Kind == "group")
            {
                var head = new StackPanel { Spacing = 4 };
                var heading = U.Text(title, 16);
                AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
                head.Children.Add(heading);
                head.Children.Add(_description);
                _body.Children.Add(head);
            }
            else _body.Children.Add(_description);
            _body.Children.Add(_skeleton);
            _body.Children.Add(_failed);
            _body.Children.Add(_loaded);
            shell = subject.Kind == "group" ? LogsNativeUi.Panel(_body, 16, 20) : _body;
            AutomationProperties.SetAutomationId(shell, _id);
        }

        _streams.Text = Text.T(subject.Kind == "group" ? "access.card.noLiveStreamsGroup" : "access.card.noLiveStreams");
        _streams.Visibility = Visibility.Collapsed;
        AutomationProperties.SetAutomationId(_streams, _id + "_NoStreams");
        Root = new StackPanel { Spacing = 8 };
        Root.Children.Add(_streams);
        Root.Children.Add(shell);

        var queue = Root.DispatcherQueue;
        Model.Changed += () =>
        {
            if (queue.HasThreadAccess) Render();
            else queue.TryEnqueue(Render);
        };
        Model.Saved += () => App.Services.GetService<ToastService>()?.Success(Text.T("access.card.saved"));
        Render();
    }

    internal StackPanel Root { get; }
    internal AdminTvAllowances Model { get; }
    /// <summary>After the card has drawn a change of its model.</summary>
    internal event Action? Changed;

    /// <summary>The card is about to be placed: reads what it has not read in the last 30 seconds.</summary>
    internal void Show()
    {
        if (_userBody != null) _userBody.Padding = new(AdminUsersUi.Gutter, 14, AdminUsersUi.Gutter, 14);
        _ = Model.LoadAsync();
    }

    /// <summary>No live streams are allowed here, so what is given from a source stays hidden.</summary>
    internal void SetNoLiveStreams(bool none) => U.Show(_streams, none);

    /// <summary>The access group of the account, or none.</summary>
    internal void SetGroup(string? groupId, string? name)
    {
        _groupName = name;
        _ = Model.SetGroupAsync(groupId);
        Render();
    }

    internal void Render()
    {
        if (_disposed) return;
        var loaded = Model.Loaded;
        var focused = Focused();
        U.Show(_skeleton, !loaded && Model.LoadError == null);
        U.Show(_failed, Model.LoadError != null);
        U.SetText(_failedText, Model.LoadError ?? "");
        U.Show(_loaded, loaded);
        if (!loaded)
        {
            Changed?.Invoke();
            return;
        }

        var child = Model.Child;
        var profile = _subject.Kind == "profile";
        if (profile) U.SetText(_description, child ? Text.T("access.card.childOnly") : Text.T("access.card.description.profile", ("label", Text.Label)));
        U.Show(_everyone, !child && Model.Everyone);
        RenderGroup();

        var items = Model.Items;
        var locked = !Model.CanWrite;
        U.Show(_none, items.Count == 0);
        U.Show(_list, items.Count > 0);
        RenderRows(items, locked);
        U.Show(_redundant, Model.ReachesAll && items.Count > 1 && !profile);

        var kind = child ? "collection" : (string)((ComboBoxItem)_kind.SelectedItem).Tag;
        U.Show(_kindField, !child);
        _kind.IsEnabled = !locked;
        var sourced = kind is "source" or "source_group";
        U.Show(_source.Root, sourced);
        U.Show(_collection.Root, kind == "collection");
        _source.IsEnabled = !locked;
        _collection.IsEnabled = !locked;
        if (_groupSource != _source.Value?.Id)
        {
            _group?.Dispose();
            _group = null;
            _groupPickerHost.Child = null;
            _groupSource = _source.Value?.Id;
        }
        if (kind == "source_group" && _groupSource is { } sourceId)
        {
            if (_group == null)
            {
                _group = new AdminTvAccessPicker(Text.T("access.card.group"), Text.T("access.card.pickGroup"), _id + "_Group",
                    (search, cursor, ct) => Model.ReadAsync((api, lease, token) => api.SourceGroupsAsync(lease, sourceId, search, cursor, token), ct), debounce: true);
                _group.Picked += Render;
                _groupPickerHost.Child = _group.Root;
            }
            _group.IsEnabled = !locked;
        }
        U.Show(_groupPickerHost, kind == "source_group" && _group != null);

        var target = Target(kind);
        var already = target != null && items.Any(item => item.Key == target.Key);
        U.Relabel(_add, already ? Text.T("access.card.already") : Text.T("access.card.add"));
        _add.IsEnabled = !locked && !Model.Full && target != null && !already;
        U.Show(_full, Model.Full);

        RenderReload();
        U.Show(_reloadFailed, Model.ReloadError != null && Model.Dirty);
        U.SetText(_reloadFailedText, Model.ReloadError ?? "");
        _reloadRetry.IsEnabled = !Model.Saving;
        var warning = Model.OutcomeUnknown ? Text.T("access.card.unknown") : Model.SaveError ??
            (Model.ReviewRequired && !Model.NeedsReadback ? Text.T("access.card.review") : null);
        U.Show(_saveError, warning != null);
        U.SetText(_saveError, warning ?? "");
        U.Show(_overCap, Model.OverCap);
        if (Model.OverCap)
            U.SetText(_overCap, Text.Counted("access.card.overCap", items.Count - AdminTvAllowances.Limit, ("max_text", AdminText.FormatNumber(AdminTvAllowances.Limit))));
        U.Show(_commands, Model.Dirty && Model.Unsaved && !Model.Saving);
        _save.IsEnabled = !locked && Model.ReloadError == null && !Model.OverCap;
        _discard.IsEnabled = !Model.Saving && !Model.NeedsReadback;

        if (_focusAfter != null && Model.ReloadError != null) _focusAfter = () => _reloadRetry;
        RestoreFocus(focused, Model.Saving);
        Changed?.Invoke();
    }

    /// <summary>The control of the card that has the keyboard, so a redraw can give it back.</summary>
    private Control? Focused()
    {
        if (Root.XamlRoot == null || FocusManager.GetFocusedElement(Root.XamlRoot) is not Control control) return null;
        for (DependencyObject? node = control; node != null; node = VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(node, Root)) return control;
        return null;
    }

    /// <summary>A control that was off or gone for a save gets the keyboard back, or the one that stands in its place.</summary>
    private void RestoreFocus(Control? before, bool locked)
    {
        if (locked)
        {
            if (before != null && _focusAfter == null) _focusAfter = () => before;
            return;
        }
        if (_focusAfter is not { } wanted) return;
        _focusAfter = null;
        var target = wanted();
        if (target is not { IsEnabled: true } || !target.IsLoaded) target = _kind.Visibility == Visibility.Visible && !Model.Child ? _kind : null;
        // Adding the row and drawing its button takes a layout pass.
        if (target != null) Root.DispatcherQueue.TryEnqueue(() => target.Focus(FocusState.Programmatic));
    }

    private void RenderRows(IReadOnlyList<AdminTvAccessItem> items, bool locked)
    {
        var rows = new List<Grid>(items.Count);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var signature = item.Describe() + "\n" + item.Channels;
            if (!_rowElements.TryGetValue(item.Key, out var element) || element.Signature != signature)
            {
                var name = item.Describe();
                var row = Held(name, item.Channels, out var held);
                var remove = U.IconAction("x", Text.T("access.card.remove", ("target", name)), _id + "_Remove_" + item.Key.Replace('\0', '_'), size: 36);
                var key = item.Key;
                remove.Click += (_, _) => Remove(key);
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                Grid.SetColumn(remove, held + 1);
                row.Children.Add(remove);
                element = (signature, row, remove);
                _rowElements[item.Key] = element;
            }
            element.Remove.IsEnabled = !locked;
            element.Row.BorderThickness = new(0, rows.Count == 0 ? 0 : 1, 0, 0);
            rows.Add(element.Row);
            kept.Add(item.Key);
        }
        foreach (var gone in _rowElements.Keys.Where(key => !kept.Contains(key)).ToArray()) _rowElements.Remove(gone);
        if (_rows.Children.SequenceEqual(rows.Cast<UIElement>())) return;
        _rows.Children.Clear();
        foreach (var row in rows) _rows.Children.Add(row);
    }

    /// <summary>A target and how many enabled channels it holds now; nothing for one not read yet.</summary>
    private static Grid Held(string name, long? channels, out int lastColumn)
    {
        var row = new Grid { ColumnSpacing = 12, MinHeight = 44, Padding = new(12, 4, 8, 4), BorderBrush = U.Line };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var target = U.Text(name);
        target.TextReadingOrder = TextReadingOrder.DetectFromContent;
        row.Children.Add(target);
        if (channels is { } count)
        {
            var held = U.Text(count == 0 ? Text.T("access.card.noChannels") : Text.Counted("access.card.channels", count), 12, true);
            held.MaxWidth = 180;
            held.TextAlignment = TextAlignment.End;
            Grid.SetColumn(held, 1);
            row.Children.Add(held);
        }
        lastColumn = 1;
        return row;
    }

    /// <summary>What an account has through its access group: read here, changed on the group's page.</summary>
    private void RenderGroup()
    {
        var groupId = Model.GroupId;
        var shown = _subject.Kind == "user" && groupId != null;
        U.Show(_groupBlock, shown);
        U.Show(_ownTitle, shown);
        if (!shown) return;
        U.SetText(_groupTitle, Text.T("access.card.fromGroup", ("group", _groupName ?? groupId)));
        U.Show(_editGroup, AdminShellPage.CanOpen(AdminRouteRequest.AccessGroup(groupId!)));
        var items = Model.GroupItems;
        var error = Model.GroupError;
        var signature = (groupId, items, error);
        if (signature == _groupSignature) return;
        _groupSignature = signature;
        if (items == null && error == null) _groupBody.Content = Skeleton(44);
        else if (items == null)
        {
            var failed = new StackPanel { Spacing = 8 };
            failed.Children.Add(U.Text(error!));
            var retry = U.Action(TryAgain(), _id + "_GroupRetry");
            retry.HorizontalAlignment = HorizontalAlignment.Left;
            retry.Click += (_, _) => _ = Model.LoadAsync();
            failed.Children.Add(retry);
            _groupBody.Content = failed;
        }
        else if (items.Count == 0) _groupBody.Content = U.Text(Text.T("access.card.none"), 14, true);
        else
        {
            var list = new StackPanel();
            foreach (var item in items)
            {
                var row = Held(item.Describe(), item.Channels, out _);
                row.Padding = new(12, 4, 12, 4);
                row.BorderThickness = new(0, list.Children.Count == 0 ? 0 : 1, 0, 0);
                list.Children.Add(row);
            }
            var box = new Border { Child = list, Background = Tint(0.03), BorderBrush = U.Line, BorderThickness = new(1), CornerRadius = new(U.RadiusMd) };
            AutomationProperties.SetAutomationId(box, _id + "_GroupList");
            _groupBody.Content = box;
        }
    }

    private void RenderReload()
    {
        var outcome = Model.Reloaded;
        U.Show(_reloaded, outcome != null);
        _reloadedText.Children.Clear();
        if (outcome == null) return;
        _reloadedText.Children.Add(U.Text(outcome.Updated.Count > 0
            ? Text.T("conflict.reloaded.updated", ("fields", Join(outcome.Updated)))
            : Text.T("conflict.reloaded.nothingUpdated")));
        if (outcome.Kept.Count > 0) _reloadedText.Children.Add(U.Text(Text.T("conflict.reloaded.kept", ("fields", Join(outcome.Kept)))));
        if (outcome.Overwrites.Count > 0)
        {
            var warning = U.Text(Text.T("conflict.reloaded.overwrites", ("fields", Join(outcome.Overwrites))));
            warning.Foreground = Ui.Brush("WarningBrush");
            _reloadedText.Children.Add(warning);
        }
    }

    private static string Join(IReadOnlyList<string> items) => AppStrings.JoinList([.. items]);

    private AdminTvAccessTarget? Target(string kind) => kind switch
    {
        "all" => new() { Kind = kind },
        "source" when _source.Value is { } source => new() { Kind = kind, SourceId = source.Id },
        "source_group" when _source.Value is { } source && _group?.Value is { } group => new() { Kind = kind, SourceId = source.Id, Group = group.Id },
        "collection" when _collection.Value is { } collection => new() { Kind = kind, CollectionId = collection.Id },
        _ => null,
    };

    private void Add()
    {
        if (!Model.CanWrite) return;
        var kind = Model.Child ? "collection" : (string)((ComboBoxItem)_kind.SelectedItem).Tag;
        if (Target(kind) is not { } target) return;
        var item = new AdminTvAccessItem(target, target.SourceId == null ? null : _source.Value?.Label,
            target.CollectionId == null ? null : _collection.Value?.Label);
        _group?.Clear();
        _collection.Clear();
        _focusAfter = () => _kind;
        _ = Model.AddAsync(item);
        Render();
    }

    private void Remove(string key)
    {
        // The next row's button takes the place of the one that goes.
        var at = Model.Items.ToList().FindIndex(item => item.Key == key);
        _focusAfter = () =>
        {
            var items = Model.Items;
            return items.Count > 0 && _rowElements.TryGetValue(items[Math.Clamp(at, 0, items.Count - 1)].Key, out var next) ? next.Remove : _kind;
        };
        _ = Model.RemoveAsync(key);
    }

    private Task<AdminTvAccessOptionPage> Sources(string search, string? cursor, CancellationToken ct) =>
        Local(search, cursor, _sources, value => _sources = value, (api, lease, token) => api.SourcesAsync(lease, token), ct);

    private Task<AdminTvAccessOptionPage> Collections(string search, string? cursor, CancellationToken ct) =>
        Local(search, cursor, _collections, value => _collections = value, (api, lease, token) => api.CollectionsAsync(lease, token), ct);

    /// <summary>A page over a list read whole: the options whose name holds the search, fifty at a time.</summary>
    private async Task<AdminTvAccessOptionPage> Local(string search, string? cursor,
        (IReadOnlyList<AdminTvAccessOption> Items, long At)? kept, Action<(IReadOnlyList<AdminTvAccessOption>, long)> keep,
        Func<AdminTvAccessApi, MonitorAuthorityLease, CancellationToken, Task<IReadOnlyList<AdminTvAccessOption>>> read, CancellationToken ct)
    {
        var whole = kept is { } held && System.Diagnostics.Stopwatch.GetElapsedTime(held.At) < ListsKept ? held.Items : null;
        if (whole == null)
        {
            whole = await Model.ReadAsync(read, ct);
            keep((whole, System.Diagnostics.Stopwatch.GetTimestamp()));
        }
        return LocalPage(whole, search, cursor);
    }

    internal static AdminTvAccessOptionPage LocalPage(IReadOnlyList<AdminTvAccessOption> whole, string search, string? cursor)
    {
        const int size = 50;
        var matching = search.Length == 0 ? whole : whole.Where(option => option.Label.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        var from = int.TryParse(cursor, out var at) ? at : 0;
        return new(matching.Skip(from).Take(size).ToArray(), from + size < matching.Count ? (from + size).ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    /// <summary>A notice with one linked part; plain text where this build has no page for the link.</summary>
    internal static TextBlock Linked(IReadOnlyList<(string Text, string? Tag)> parts, string href, string id)
    {
        var block = U.Text("", 14, true);
        block.VerticalAlignment = VerticalAlignment.Top;
        var opens = AdminShellPage.CanOpenHref(href);
        foreach (var (part, tag) in parts)
        {
            if (tag == null || !opens)
            {
                block.Inlines.Add(new Run { Text = part });
                continue;
            }
            var link = new Hyperlink { Foreground = U.Ink, UnderlineStyle = UnderlineStyle.Single };
            link.Inlines.Add(new Run { Text = part });
            link.Click += (_, _) => AdminShellPage.TryOpenHref(href);
            AutomationProperties.SetAutomationId(link, id);
            block.Inlines.Add(link);
        }
        return block;
    }

    private static string TryAgain() => AppStrings.Get("common.tryAgain", fallback: "Try again");

    internal static Brush Tint(double alpha) => LogsNativeUi.Tint("PrimaryTextBrush", alpha);

    internal static Border Skeleton(double height) => new() { Height = height, CornerRadius = new(U.RadiusMd), Background = Tint(0.08), HorizontalAlignment = HorizontalAlignment.Stretch };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _source.Dispose();
        _collection.Dispose();
        _group?.Dispose();
        Model.Dispose();
        Changed = null;
    }
}
