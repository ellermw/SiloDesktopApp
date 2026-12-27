using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Core.Services.HomeOnNow;
using U = SiloPlayer.Controls.AdminSettingsUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// The On Now rows of Home, listed among its sections and saved through their own route (official #7062, <c>AdminHomeRows.tsx</c> and
/// <c>useOnNowEditing.ts</c>). Home only; a server without the route leaves the page as it was.
/// </summary>
public sealed partial class AdminHomeSectionsPage
{
    private readonly AdminHomeOnNowApi _onNowApi;
    private AdminHomeOnNowRows? _onNow;
    /// <summary>The On Now row the editor is open on; a section being edited has its session instead.</summary>
    private string? _onNowEdit, _onNowEditETag;
    private AdminHomeOnNowLists? _onNowLists;
    private AdminHomeOnNowSourcePicker? _onNowPicker;
    /// <summary>The order a move left on screen, held until both saves of it have answered.</summary>
    private IReadOnlyList<string>? _moving;
    private IReadOnlyList<string> _dragIds = [];

    private static bool IsOnNow(string id) => HomeOnNowEditRow.IsEditorId(id);
    private static bool IsOnNow(AdminHomeSectionDraft draft) => draft.SectionType == HomeOnNowEditRow.Kind;
    private bool OnHome => _scope.Kind == "home";
    private bool OnNowSettled => !OnHome || _onNow?.Settled == true;
    private bool OnNowBusy => _onNow?.Busy == true;
    private bool CanWrite => _controller?.CanWrite == true && OnNowSettled && !OnNowBusy;
    private bool OnNowWritable => OnHome && _onNow?.Writable == true;
    private bool OnNowFormWritable => OnNowWritable && (_onNowEdit == null ? _onNow!.Offered : _onNowEditETag == _onNow!.ETag);
    private bool CanReorder => CanWrite && (!OnHome || _onNow?.Rows.Count == 0 || OnNowWritable);
    private bool EditingRow => _session != null || _onNowEdit != null;

    /// <summary>The rows the list draws: the sections, with Home's On Now rows among them.</summary>
    private IReadOnlyList<AdminHomeSection> MergedRows(AdminHomeSectionsSnapshot snapshot)
    {
        var rows = AdminHomeOnNowRows.Merge(snapshot.Rows, snapshot.Scope.Kind == "home" ? _onNow?.Rows ?? [] : []);
        if (_moving is not { } order || order.Count != rows.Count) return rows;
        var byId = rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
        return order.All(byId.ContainsKey) ? order.Select(id => byId[id]).ToArray() : rows;
    }

    /// <summary>Opens the page's sections and, on Home, reads the On Now rows beside them; the list shows once both have answered.</summary>
    private async Task OpenRowsAsync(AdminHomeSectionsController controller)
    {
        var sections = controller.OpenAsync(_scope);
        var onNow = LoadOnNowAsync();
        await sections;
        await onNow;
    }

    private Task LoadOnNowAsync() =>
        OnHome && _onNow != null && _controller?.State.Owner is { IsCurrent: true } owner ? _onNow.LoadAsync(owner) : Task.CompletedTask;

    /// <summary>Reads the On Now rows again, keeping the ones on screen while they are read.</summary>
    private Task ReloadOnNowAsync(bool review = false)
    {
        if (!OnHome || _onNow == null) return Task.CompletedTask;
        return _onNow.Settled ? _onNow.ReloadAsync(review) : LoadOnNowAsync();
    }

    private void OnNowFailed(Exception error) { if (_active) Toasts?.Error(AdminHomeOnNowRows.FailureText(error)); }

    private async Task SetOnNowShownAsync(string id, bool shown)
    {
        if (_onNow == null) return;
        try { await _onNow.SetShownAsync(id, shown); }
        catch (Exception error) { OnNowFailed(error); if (_active) Render(); }
    }

    /// <summary>
    /// Saves a new order of the merged list: the On Now rows first, so that when they cannot be placed the sections stay where they are too.
    /// </summary>
    private async Task ReorderRowsAsync(AdminHomeSectionsSnapshot snapshot, IReadOnlyList<string> ids)
    {
        var controller = _controller; var onNow = _onNow;
        if (controller == null || !CanReorder) return;
        var sections = ids.Where(id => !IsOnNow(id)).ToArray();
        var sectionsMoved = !snapshot.Rows.Select(row => row.Id).SequenceEqual(sections);
        if (onNow == null || sections.Length == ids.Count)
        {
            if (sectionsMoved) await controller.ReorderAsync(snapshot, sections);
            return;
        }
        _moving = ids;
        try
        {
            bool placed;
            try { placed = await onNow.PlaceAsync(ids); }
            catch (Exception error) { OnNowFailed(error); return; }
            if (!sectionsMoved || !ReferenceEquals(controller, _controller)) return;
            if (!await controller.ReorderAsync(snapshot, sections) && placed && ReferenceEquals(controller, _controller) && controller.State.Owner?.IsCurrent == true)
            {
                Toasts?.Warning(T("native.homeSections.partialMove"));
                // Never roll back an uncertain write or clear its review lock with an automatic reload.
                if (controller.State.Failure == AdminHomeSectionsFailure.Refused)
                    await Task.WhenAll(controller.ReloadAsync(), onNow.ReloadAsync(review: false));
            }
        }
        finally
        {
            _moving = null;
            if (_active) Render();
        }
    }

    /// <summary>The rows could not be read: said above the list, which stays usable, with Retry.</summary>
    private FrameworkElement OnNowWarning(AdminHomeOnNowRows rows)
    {
        var warning = AdminMonitorUi.Warning;
        var review = rows.Review != AdminHomeSectionsFailure.None;
        var settings = !review && !rows.Failed && rows.SettingsFailed;
        var retry = AdminHomeSectionsUi.IconAction(T(review ? "web.home.rows.reloadRows" : "common.retry"), "HomeSectionsOnNowRetry", null, height: 32, fontSize: 14);
        retry.IsEnabled = !OnNowBusy && !rows.ReadingSettings;
        retry.Click += async (_, _) =>
        {
            retry.IsEnabled = false;
            if (settings) await rows.RetrySettingsAsync();
            else await rows.ReloadAsync();
        };
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var message = rows.Review switch
        {
            AdminHomeSectionsFailure.Conflict => T("web.home.rows.notes.conflict"),
            AdminHomeSectionsFailure.Unknown => new AdminHomeSectionsUnknownException().Message,
            _ => T(settings ? "native.homeSections.tvSettingsFailed" : "web.admin.homeRows.page.loadRowsFailed")
        };
        var text = U.Text(message, 14); text.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);
        Grid.SetColumn(retry, 1); row.Children.Add(text); row.Children.Add(retry);
        var box = new Border
        {
            Child = row, CornerRadius = new(16), BorderThickness = new(1), Padding = new(16, 12, 16, 12),
            BorderBrush = AdminHomeSectionsUi.Solid(warning, .4), Background = AdminHomeSectionsUi.Solid(warning, .1),
        };
        AutomationProperties.SetAutomationId(box, "HomeSectionsOnNowWarning");
        return box;
    }

    // ── The editor ───────────────────────────────────────────

    /// <summary>The catalog of kinds for a new row: with the On Now card on Home while TV channels are on. A section never becomes one.</summary>
    private AdminHomeSectionCatalog? PickerCatalog(bool changing)
    {
        var catalog = Catalog;
        if (catalog == null || changing || !OnHome || _onNow?.Offered != true) return catalog;
        var recipe = new AdminHomeRecipe
        {
            Type = HomeOnNowEditRow.Kind, Category = "hand_picked",
            Presets = [new() { Key = HomeOnNowEditRow.Kind, DisplayName = AdminHomeSectionsKinds.Name(HomeOnNowEditRow.Kind), DefaultParams = new JsonObject { ["source"] = HomeOnNowSource.Favorites } }],
        };
        return new() { Categories = [.. catalog.Categories, new() { Category = "hand_picked", Recipes = [recipe] }] };
    }

    private void OpenOnNowEdit(string id)
    {
        var row = _onNow?.Rows.FirstOrDefault(entry => entry.EditorId == id);
        if (row == null || !CanWrite || !OnNowWritable || _editor != null || _dialog != null) return;
        _session = null;
        _draft = OnNowDraft(row);
        _original = CloneDraft(_draft);
        BeginEditor(id);
        RenderForm();
    }

    private static AdminHomeSectionDraft OnNowDraft(HomeOnNowEditRow row)
    {
        var config = new JsonObject { ["source"] = row.Source.Kind };
        if (row.Source.CollectionId != null) config["collection_id"] = row.Source.CollectionId;
        if (row.Source.Group != null) config["group"] = row.Source.Group;
        return new AdminHomeSectionDraft
        {
            SectionType = HomeOnNowEditRow.Kind, Title = row.Title, Enabled = row.Shown, Config = config,
            ItemLimit = Math.Clamp(row.ItemLimit, 1, HomeOnNowSource.MostShown),
        };
    }

    private static HomeOnNowSource OnNowSourceOf(AdminHomeSectionDraft draft) =>
        HomeOnNowSource.From(Value(draft.Config, "source"), Value(draft.Config, "collection_id"), Value(draft.Config, "group"));

    private void CloseOnNowForm()
    {
        _onNowEditETag = null;
        _onNowPicker?.Detach(); _onNowPicker = null;
        _onNowLists?.Dispose(); _onNowLists = null;
    }

    private void BuildOnNowSource(AdminHomeSectionDraft draft)
    {
        if (_editorOwner is not { IsCurrent: true } owner) return;
        _onNowPicker?.Detach();
        _onNowLists ??= new AdminHomeOnNowLists(_onNowApi, owner);
        _onNowPicker = new AdminHomeOnNowSourcePicker(_onNowLists, OnNowSourceOf(draft), _onNow?.LiveAvailable, source =>
        {
            draft.Config.Remove("collection_id"); draft.Config.Remove("group");
            draft.Config["source"] = source.Kind;
            if (source.CollectionId != null) draft.Config["collection_id"] = source.CollectionId;
            if (source.Group != null) draft.Config["group"] = source.Group;
            Dirty();
        });
        _editorFields.Children.Add(_onNowPicker);
        // Both lists are read as the form opens, so picking a source shows its list at once.
        _ = _onNowLists.LoadAsync();
    }

    /// <summary>The preview of an On Now row: its name and what it will show. The section preview does not read what is on now.</summary>
    private void BuildOnNowPreview(StackPanel host, AdminHomeSectionDraft draft)
    {
        var name = AdminHomeSectionsKinds.Name(HomeOnNowEditRow.Kind);
        var heading = U.Text("", 16); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        heading.TextWrapping = TextWrapping.NoWrap; heading.TextTrimming = TextTrimming.CharacterEllipsis; heading.TextReadingOrder = TextReadingOrder.DetectFromContent;
        heading.Text = draft.Title.Trim() is { Length: > 0 } typed ? typed : name;
        var line = new Grid { ColumnSpacing = 12 };
        line.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); line.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        var tile = AdminHomeSectionsUi.KindTile(HomeOnNowEditRow.Kind, AdminHomeSectionsKinds.Group(HomeOnNowEditRow.Kind));
        tile.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(tile);
        var text = U.Text(T("web.home.rows.draft.onNowPreview"), 13, true); text.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(text, 1); line.Children.Add(text);
        var box = new Border
        {
            Child = new StackPanel { Spacing = 12, Children = { heading, line } }, Padding = new(18, 16, 18, 16), CornerRadius = new(16),
            BorderThickness = new(1), BorderBrush = AdminMonitorUi.Solid(AdminMonitorUi.Border, .9),
        };
        AutomationProperties.SetName(box, T("web.home.addRow.preview.label", new { title = heading.Text }));
        AutomationProperties.SetAutomationId(box, "HomeSectionOnNowPreview");
        _onNowTitle = heading;
        host.Children.Add(box);
    }
    private TextBlock? _onNowTitle;

    /// <summary>More options of an On Now row: the number of channels alone. It is never the hero banner.</summary>
    private void BuildOnNowMore(AdminHomeSectionDraft draft)
    {
        var expander = new Expander { IsExpanded = _moreExpanded, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void RefreshHeader() => expander.Header = T("web.home.addRow.more.title") + " — " + AdminHomeSectionsDescription.ChannelCount(draft.ItemLimit);
        var limit = new NumberBox { Minimum = 1, Maximum = HomeOnNowSource.MostShown, SmallChange = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact, Value = draft.ItemLimit, MinWidth = 120 };
        AutomationProperties.SetAutomationId(limit, "HomeSectionItemLimit");
        var error = U.Text(T("native.homeSections.channelLimitError", new { most = AdminText.FormatNumber(HomeOnNowSource.MostShown) }), 13);
        error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Assertive);
        limit.ValueChanged += (_, args) =>
        {
            var valid = args.NewValue is >= 1 and <= HomeOnNowSource.MostShown && args.NewValue == Math.Truncate(args.NewValue);
            error.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
            if (!valid) _fieldErrors["channelLimit"] = error.Text;
            else { _fieldErrors.Remove("channelLimit"); draft.ItemLimit = (int)args.NewValue; RefreshHeader(); }
            Dirty();
        };
        var box = new StackPanel { Spacing = 6 };
        box.Children.Add(limit); box.Children.Add(error);
        box.Children.Add(U.Text(T("web.home.addRow.more.channelLimitHint", new { most = AdminText.FormatNumber(HomeOnNowSource.MostShown) }), 12, true));
        var more = new StackPanel { Spacing = 14 };
        Field(more, T("web.home.addRow.more.channelLimit"), box);
        expander.Content = more;
        RefreshHeader();
        expander.Expanding += (_, _) => _moreExpanded = true; expander.Collapsed += (_, _) => _moreExpanded = false;
        AutomationProperties.SetAutomationId(expander, "HomeSectionMoreOptions");
        _editorFields.Children.Add(expander);
    }

    private async Task SaveOnNowAsync(AdminHomeSectionDraft draft)
    {
        var onNow = _onNow; var controller = _controller;
        var source = OnNowSourceOf(draft);
        if (onNow == null || controller == null || !OnNowFormWritable || !source.Complete) return;
        var revision = _dialogRevision; var editing = _onNowEdit;
        var title = AdminHomeSectionsDraftFactory.SavedTitle(draft, Catalog);
        var last = controller.State.Snapshot?.Rows.LastOrDefault()?.Id;
        try
        {
            _editorScroll.IsEnabled = _editorBack.IsEnabled = _editorSave.IsEnabled = _editorDelete.IsEnabled = false;
            string? added = null;
            if (editing == null) added = await onNow.CreateAsync(title, source, draft.ItemLimit, last);
            else await onNow.EditAsync(editing, title, source, draft.ItemLimit, _onNowEditETag);
            if (!EditorCurrent(revision)) return;
            CloseEditor();
            if (added != null) { Render(); ScrollToRow(added); }
        }
        catch (Exception error)
        {
            if (EditorCurrent(revision)) ShowOnNowFailure(onNow, error, revision);
        }
    }

    private void ShowOnNowFailure(AdminHomeOnNowRows rows, Exception error, long revision)
    {
        Render();
        _editorNotice.Text = rows.Review == AdminHomeSectionsFailure.Conflict && _onNowEdit != null
            ? T("web.home.addRow.conflict") : AdminHomeOnNowRows.FailureText(error);
        if (OnNowFormWritable) return;
        var editing = _onNowEdit != null;
        var reload = Action(T(editing ? "web.home.addRow.reloadRow" : "web.home.rows.reloadRows"), editing ? "HomeSectionReloadRow" : "HomeSectionReviewUnknown");
        var uncertainCreate = !editing && rows.Review == AdminHomeSectionsFailure.Unknown;
        reload.Click += async (_, _) =>
        {
            if (!EditorCurrent(revision) || rows.Busy) return;
            if (editing) { await ReloadRowAsync(revision); return; }
            await rows.ReloadAsync();
            if (!EditorCurrent(revision)) return;
            if (rows.Failed) { _editorNotice.Text = T("web.home.addRow.reloadFailed"); return; }
            // No client id identifies an unconfirmed create. Review the list, never resubmit that form.
            if (uncertainCreate || !rows.Writable) { CloseEditor(); return; }
            if (!rows.Offered) { _editorNotice.Text = T(rows.SettingsFailed ? "native.homeSections.tvSettingsFailed" : "web.home.rows.onNow.tvOff"); return; }
            CloseOnNowForm(); RenderForm();
        };
        ShowRecovery(reload);
    }
}
