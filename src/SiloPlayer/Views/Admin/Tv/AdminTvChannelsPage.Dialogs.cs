using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using SiloPlayer.Controls;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using GuideText = SiloPlayer.Core.Services.Admin.AdminTvCollectionsText;
using Presentation = SiloPlayer.Core.Services.Admin.AdminTvChannelsPresentation;
using Text = SiloPlayer.Core.Services.Admin.AdminTvChannelsText;
using Ui = SiloPlayer.Controls.AdminMonitorUi;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>
/// The questions of the page: before channels are turned off or deleted, what a move changes, and which collection channels are added to (WebUI
/// <c>ChannelsOffConfirm</c>, <c>ChannelsDeleteConfirm.tsx</c>, <c>ChannelNumbersDialog.tsx</c>, <c>AddToCollectionDialog.tsx</c>). The controller
/// holds them: a dialog is open exactly while its question is asked, and closing it answers no.
/// </summary>
public sealed partial class AdminTvChannelsPage
{
    /// <summary>The changes of a move are waited for this long, so that the dialog opens at the size it will have.</summary>
    private static readonly TimeSpan PlanWait = TimeSpan.FromMilliseconds(300);

    private enum Question { None, Numbers, Collect, Off, Delete, Setup, Preset, Create }

    /// <summary>The dialog on screen: which question it is, how it follows its state, and how it is answered with no.</summary>
    private sealed class OpenDialog
    {
        public required Question Question { get; init; }
        public required ContentDialog Dialog { get; init; }
        public required Action Follow { get; init; }
        /// <summary>Answers no. False when it cannot be closed now, while its write runs.</summary>
        public required Func<bool> Refuse { get; init; }
        /// <summary>The page closes it: it was answered, or its question is gone.</summary>
        public bool Leaving { get; set; }
    }

    private OpenDialog? _dialog;
    /// <summary>Ends once the dialog last opened is gone.</summary>
    private Task _dialogGone = Task.CompletedTask;
    private DispatcherQueueTimer? _planWait;
    private AdminTvNumberingQuestion? _planWaited;

    private Question Asked(AdminTvChannelsController controller) =>
        controller.Numbering != null ? Question.Numbers
        : controller.Collecting != null ? Question.Collect
        : controller.AskingOff != null ? Question.Off
        : controller.AskingDelete ? Question.Delete
        : _setup switch { SetupStep.Choose => Question.Setup, SetupStep.Preset => Question.Preset, SetupStep.Create => Question.Create, _ => Question.None };

    /// <summary>Opens the dialog of the question asked, lets the open one follow it, or closes one that is answered.</summary>
    private void SyncDialog()
    {
        if (!_active || _controller is not { } controller || XamlRoot == null) return;
        var asked = Asked(controller);
        if (_dialog is { } open)
        {
            if (open.Question == asked && !open.Leaving) { open.Follow(); return; }
            if (!open.Leaving) { open.Leaving = true; open.Dialog.Hide(); }
            return; // The next one opens once this one is gone.
        }
        if (asked == Question.None) return;
        if (asked == Question.Numbers && controller.Numbering is { Working: true } question && !WaitedForPlan(question)) return;
        var dialog = _dialog = asked switch
        {
            Question.Numbers => NumbersDialog(controller),
            Question.Collect => CollectDialog(controller),
            Question.Off => OffDialog(controller),
            Question.Delete => DeleteDialog(controller),
            Question.Setup => SetupDialog(),
            Question.Create => CreateDialog(controller),
            _ => PresetDialog(),
        };
        (_planWaited, _dialogGone) = (null, ShowAsync(dialog));
    }

    /// <summary>True once the changes were waited for long enough; the dialog then opens on "Working out the numbers…".</summary>
    private bool WaitedForPlan(AdminTvNumberingQuestion question)
    {
        if (_planWaited?.Request == question.Request && _planWait == null) return true;
        if (_planWait != null) return false;
        _planWaited = question;
        _planWait = DispatcherQueue.CreateTimer();
        _planWait.Interval = PlanWait;
        _planWait.IsRepeating = false;
        _planWait.Tick += (_, _) => { _planWait = null; SyncDialog(); };
        _planWait.Start();
        return false;
    }

    private async Task ShowAsync(OpenDialog open)
    {
        open.Dialog.Closing += (_, args) =>
        {
            if (open.Leaving) return;
            // Escape. What asked for the write stays until it is answered.
            if (!open.Refuse()) { args.Cancel = true; return; }
            open.Leaving = true;
        };
        open.Follow();
        HoldNews();
        try { await open.Dialog.ShowAsync(); }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            // Another dialog of the app is open: this question is not asked over it.
            if (!open.Leaving) open.Refuse();
        }
        if (ReferenceEquals(_dialog, open)) _dialog = null;
        HoldNews();
        if (_active) OnChanged(AdminTvListChange.Dialogs);
    }

    private void CloseDialog()
    {
        _planWait?.Stop();
        _planWait = null;
        _planWaited = null;
        if (_dialog is not { } open) return;
        open.Leaving = true;
        _dialog = null;
        open.Dialog.Hide();
    }

    /// <summary>A dialog of the WebUI's width, with its content filling it.</summary>
    private ContentDialog NewDialog(string title, FrameworkElement content, double width, string id)
    {
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = title, Content = content };
        // Never wider than the window leaves: a long title wraps then, over its content.
        width = Math.Max(290, Math.Min(width, (XamlRoot?.Size.Width ?? width) - 32));
        dialog.Resources["ContentDialogMaxWidth"] = width;
        // The template's own padding (24) and edge.
        content.Width = width - 50;
        return AdminTvChannelsUi.Named(dialog, id);
    }

    private static TextBlock Problem(string id)
    {
        var text = AdminTvChannelsUi.Named(AdminTvChannelsUi.Text(""), id);
        text.Foreground = Ui.Solid(Ui.Destructive);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);
        return text;
    }

    private static void SayProblem(TextBlock text, string? problem)
    {
        AdminTvChannelsUi.Show(text, !string.IsNullOrEmpty(problem));
        AdminSettingsUi.UpdateLiveText(text, problem ?? "");
    }

    /// <summary>The buttons of a dialog at its end, with something at its start when there is.</summary>
    private static Grid Footer(FrameworkElement? start, params Button[] buttons)
    {
        var footer = new Grid { ColumnSpacing = 8, Margin = new(0, 8, 0, 0) };
        footer.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        if (start != null) footer.Children.Add(start);
        var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var button in buttons) end.Children.Add(button);
        Grid.SetColumn(end, 1);
        footer.Children.Add(end);
        return footer;
    }

    private Button CancelButton(string id, Action press, string? label = null)
    {
        var button = AdminTvChannelsUi.Action(label ?? Text.T("common.cancel"), id, height: 36);
        button.Click += (_, _) => press();
        return button;
    }

    // --- Off ---------------------------------------------------------------------------------

    private OpenDialog OffDialog(AdminTvChannelsController controller)
    {
        var description = new AdminTvReservedText(AdminTvChannelsUi.Named(AdminTvChannelsUi.Text("", muted: true), "TvChannelsOffDescription"));
        var problem = Problem("TvChannelsOffError");
        var cancel = CancelButton("TvChannelsOffCancel", controller.CloseOff);
        var confirm = AdminTvChannelsUi.Action(Text.T("live.switch.offConfirm"), "TvChannelsOffConfirm", style: "DestructiveButtonStyle", height: 36);
        confirm.Click += (_, _) => _ = controller.ConfirmOffAsync();
        var dialog = NewDialog("", new StackPanel { Spacing = 16, Children = { description, problem, Footer(null, cancel, confirm) } }, 512, "TvChannelsOffDialog");
        dialog.Opened += (_, _) => cancel.Focus(FocusState.Programmatic);
        long? reserved = null;
        bool? harmless = null;
        return new()
        {
            Question = Question.Off, Dialog = dialog,
            Follow = () =>
            {
                if (controller.AskingOff is not { } question) return;
                var count = controller.AskingOffCount;
                dialog.Title = Text.Counted("live.switch.channelsOffTitle", count);
                if (reserved != count)
                {
                    reserved = count;
                    // Every answer to who is watching has its room: the dialog keeps its size when it comes.
                    description.Reserve([Presentation.OffDescription(count, AdminTvWatchingState.Checking, 0), Presentation.OffDescription(count, AdminTvWatchingState.Unknown, 0),
                        Presentation.OffDescription(count, AdminTvWatchingState.Known, 0), Presentation.OffDescription(count, AdminTvWatchingState.Known, 1000)]);
                }
                description.Say(Presentation.OffDescription(count, controller.WatchingState, controller.Watching));
                SayProblem(problem, question.Error);
                // Red, unless it is known that it cuts nobody off.
                var nobody = controller is { WatchingState: AdminTvWatchingState.Known, Watching: 0 };
                if (harmless != nobody)
                {
                    harmless = nobody;
                    confirm.Style = (Style)Application.Current.Resources[nobody ? "AccentButtonStyle" : "DestructiveButtonStyle"];
                }
                confirm.IsEnabled = controller.CanConfirmOff;
                cancel.IsEnabled = !controller.Acting;
            },
            Refuse = () =>
            {
                if (controller.Acting) return false;
                controller.CloseOff();
                return true;
            },
        };
    }

    // --- Delete --------------------------------------------------------------------------------

    private OpenDialog DeleteDialog(AdminTvChannelsController controller)
    {
        var description = AdminTvChannelsUi.Text("", muted: true);
        var elsewhere = AdminTvChannelsUi.Text("");
        var bullet = new Grid { ColumnSpacing = 8, Margin = new(8, 0, 0, 0) };
        bullet.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        bullet.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        bullet.Children.Add(AdminTvChannelsUi.Decorative(AdminTvChannelsUi.Text("\u2022")));
        Grid.SetColumn(elsewhere, 1);
        bullet.Children.Add(elsewhere);
        var problem = Problem("TvChannelsDeleteError");
        problem.FontWeight = FontWeights.Medium;
        var cancel = CancelButton("TvChannelsDeleteCancel", controller.CloseDelete);
        var confirm = AdminTvChannelsUi.Action(Text.T("channels.bulk.delete"), "TvChannelsDeleteConfirm", style: "DestructiveButtonStyle", height: 36);
        confirm.Click += (_, _) => _ = controller.ConfirmDeleteAsync();
        var footer = Footer(AdminTvChannelsUi.Text(Text.T("web.shell.confirmDialog.irreversible"), muted: true), cancel, confirm);
        var dialog = NewDialog("", new StackPanel { Spacing = 16, Children = { description, bullet, problem, footer } }, 512, "TvChannelsDeleteDialog");
        dialog.Opened += (_, _) => cancel.Focus(FocusState.Programmatic);
        return new()
        {
            Question = Question.Delete, Dialog = dialog,
            Follow = () =>
            {
                if (!controller.AskingDelete) return;
                var count = controller.ChosenCount;
                dialog.Title = Text.Counted("channels.bulk.deleteTitle", count);
                AdminTvChannelsUi.SetText(description, Text.Counted("channels.bulk.deleteDescription", count));
                AdminTvChannelsUi.Show(bullet, controller.ChosenElsewhere > 0);
                AdminTvChannelsUi.SetText(elsewhere, Text.Counted("channels.bulk.selectedElsewhere", controller.ChosenElsewhere));
                SayProblem(problem, controller.DeleteRefusal);
                confirm.IsEnabled = controller.CanConfirmDelete;
                cancel.IsEnabled = !controller.Acting;
            },
            Refuse = () =>
            {
                if (controller.Acting) return false;
                controller.CloseDelete();
                return true;
            },
        };
    }

    // --- New numbers ----------------------------------------------------------------------------

    private OpenDialog NumbersDialog(AdminTvChannelsController controller)
    {
        var sides = new Grid { ColumnSpacing = 2, RowSpacing = 2 };
        var before = AdminTvChannelsUi.Action("", "TvChannelsPlaceBefore", style: "GhostButtonStyle");
        var after = AdminTvChannelsUi.Action("", "TvChannelsPlaceAfterSide", style: "GhostButtonStyle");
        var stacked = (XamlRoot?.Size.Width ?? 1024) < 640;
        for (var at = 0; at < 2; at++)
        {
            var side = at == 0 ? before : after;
            var isAfter = at == 1;
            side.HorizontalAlignment = HorizontalAlignment.Stretch;
            side.Click += (_, _) => controller.SetNumberingSide(isAfter);
            if (stacked) { sides.RowDefinitions.Add(new() { Height = GridLength.Auto }); Grid.SetRow(side, at); }
            else { sides.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) }); Grid.SetColumn(side, at); }
            sides.Children.Add(side);
        }
        var where = new Border { Child = sides, Padding = new(2), CornerRadius = new(AdminTvChannelsUi.RadiusLg), BorderThickness = new(1), BorderBrush = AdminTvChannelsUi.Line };
        AutomationProperties.SetName(sides, Text.T("channels.arrange.where"));

        var state = AdminTvChannelsUi.Polite(AdminTvChannelsUi.Named(AdminTvChannelsUi.Text("", muted: true), "TvChannelsNumbersState"));
        var heading = AdminTvChannelsUi.Text(Text.T("channels.arrange.preview"), medium: true);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level3);
        var runs = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = runs, MaxHeight = 320, IsTabStop = true, UseSystemFocusVisuals = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        AdminTvChannelsUi.Named(scroll, "TvChannelsNumbersList", Text.T("channels.arrange.preview"));
        var frame = new Border { Child = scroll, CornerRadius = new(AdminTvChannelsUi.RadiusXl), BorderThickness = new(1), BorderBrush = AdminTvChannelsUi.Line };
        var others = AdminTvChannelsUi.Polite(AdminTvChannelsUi.Text("", 12, muted: true));
        var unfollowing = AdminTvChannelsUi.Polite(AdminTvChannelsUi.Text("", 12, muted: true));
        var preview = new StackPanel { Spacing = 8, Children = { heading, frame, new StackPanel { Spacing = 4, Children = { others, unfollowing } } } };
        var body = new Grid { Children = { state, preview } };
        var problem = Problem("TvChannelsNumbersError");
        var cancel = CancelButton("TvChannelsNumbersCancel", controller.CloseNumbering, Text.T(controller.Placing != null ? "channels.arrange.back" : "common.cancel"));
        var save = AdminTvChannelsUi.Action(Text.T("channels.arrange.save"), "TvChannelsNumbersSave", style: "AccentButtonStyle", height: 36);
        save.MinWidth = 124;
        save.Click += (_, _) => _ = controller.SaveNumbersAsync();
        var content = new StackPanel
        {
            Spacing = 16, Children = { AdminTvChannelsUi.Text(Text.T("channels.arrange.description"), muted: true), where, body, problem, Footer(null, cancel, save) },
        };
        var dialog = NewDialog(controller.Numbering!.Title, content, 512, "TvChannelsNumbersDialog");
        dialog.Opened += (_, _) => (save.IsEnabled ? save : cancel).Focus(FocusState.Programmatic);
        AdminTvNumbering? drawn = null;
        return new()
        {
            Question = Question.Numbers, Dialog = dialog,
            Follow = () =>
            {
                if (controller.Numbering is not { } question) return;
                var beside = question.Place as AdminTvNumberPlace.Beside;
                AdminTvChannelsUi.Show(where, beside != null);
                if (beside != null)
                {
                    SetSide(before, Text.T("channels.arrange.beforeOf", ("name", beside.Anchor.Name)), !beside.After, question.Saving);
                    SetSide(after, Text.T("channels.arrange.afterOf", ("name", beside.Anchor.Name)), beside.After, question.Saving);
                }
                if (question.Working)
                {
                    // The list before keeps its room, and shows, until the new one is there.
                    body.MinHeight = body.ActualHeight;
                    preview.Opacity = .5;
                    if (drawn == null) AdminSettingsUi.UpdateLiveText(state, Text.T("channels.arrange.working"));
                    AdminTvChannelsUi.Show(state, drawn == null);
                    AdminTvChannelsUi.Show(preview, drawn != null);
                }
                else
                {
                    body.MinHeight = 0;
                    preview.Opacity = 1;
                    var list = question.Plan is { Changes.Count: > 0 };
                    AdminTvChannelsUi.Show(preview, list);
                    AdminTvChannelsUi.Show(state, question.NothingToDo);
                    if (question.NothingToDo) AdminSettingsUi.UpdateLiveText(state, Text.T("channels.arrange.nothing"));
                    if (list && !ReferenceEquals(drawn, question.Plan))
                    {
                        runs.Children.Clear();
                        for (var at = 0; at < question.Runs.Count; at++) runs.Children.Add(new AdminTvNumberRunView(question.Runs[at], first: at == 0));
                        scroll.ChangeView(null, 0, null, disableAnimation: true);
                    }
                    drawn = list ? question.Plan : null;
                    AdminTvChannelsUi.Show(others, question.Others > 0);
                    AdminTvChannelsUi.SetText(others, Text.Counted("channels.arrange.others", question.Others));
                    AdminTvChannelsUi.Show(unfollowing, question.Unfollowing > 0);
                    AdminTvChannelsUi.SetText(unfollowing, Text.Counted("channels.arrange.unfollow", question.Unfollowing));
                }
                SayProblem(problem, question.Error);
                cancel.IsEnabled = !question.Saving;
                save.IsEnabled = question.CanSave;
                AdminTvChannelsUi.Relabel(save, Text.T(question.Saving ? "web.ui.saving" : "channels.arrange.save"));
            },
            Refuse = () =>
            {
                if (controller.Numbering is { Saving: true }) return false;
                controller.CloseNumbering();
                return true;
            },
        };

        static void SetSide(Button button, string label, bool on, bool saving)
        {
            if (AutomationProperties.GetName(button) != label)
            {
                button.Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis };
                AutomationProperties.SetName(button, label);
            }
            AdminTvChannelsUi.SetPressed(button, on);
            button.IsEnabled = !saving;
        }
    }

    // --- Add to a collection -------------------------------------------------------------------

    private OpenDialog CollectDialog(AdminTvChannelsController controller)
    {
        var description = AdminTvChannelsUi.Text(Text.T("live.collect.description"), muted: true);
        var select = new AdminTvSelect("TvChannelsCollectSelect", Text.T("live.collect.collection"), double.NaN);
        select.Box.HorizontalAlignment = HorizontalAlignment.Stretch;
        select.Box.PlaceholderText = Text.T("live.collect.pick");
        select.Chosen += controller.PickCollection;
        var pick = Field(Text.T("live.collect.collection"), select.Box);

        var retry = AdminTvChannelsUi.Action(Text.T("common.retry"), "TvChannelsCollectRetry");
        retry.Click += (_, _) => _ = controller.RetryCollectionsAsync();
        var failed = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { AdminTvChannelsUi.Text(Text.T("collections.loadFailed")), retry } };

        var name = LogsNativeUi.Input("", "TvChannelsNewCollectionName", double.NaN);
        name.MaxLength = 200;
        name.BorderBrush = Ui.Brush("InputBorderBrush");
        AutomationProperties.SetName(name, Text.T("collections.field.name"));
        name.TextChanged += (_, _) => { if (controller.Collecting is { } draft && name.Text != draft.Name) controller.SetNewCollectionName(name.Text); };
        name.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            _ = controller.SubmitCollectAsync();
        };
        var nameProblem = Problem("TvChannelsNewCollectionNameError");
        var everyone = Choice("collections.filter.show", "collections.filter.showHelp", "everyone", true);
        var granted = Choice("collections.create.visibility.grantedOnly", "collections.filter.grantedHelp", "grantedOnly", false);
        var legend = GuideText.T("collections.filter.title");
        var visibility = AdminTvChannelsUi.Named(new StackPanel
        {
            Spacing = 8, Children = { AdminTvChannelsUi.Text(legend, medium: true), AdminTvChannelsUi.Text(GuideText.T("collections.filter.help"), 12, muted: true), everyone, granted },
        }, "TvChannelsVisibility", legend);
        var fields = new StackPanel { Spacing = 16, Children = { Field(Text.T("collections.field.name"), name), nameProblem, visibility } };

        var problem = Problem("TvChannelsCollectError");
        var swap = new Grid();
        var toNew = AdminTvChannelsUi.Action(Text.T("collections.new"), "TvChannelsNewCollection", "plus", "GhostButtonStyle", 36);
        var back = AdminTvChannelsUi.Action(Text.T("common.back"), "TvChannelsCollectBack", style: "GhostButtonStyle", height: 36);
        foreach (var button in new[] { toNew, back })
        {
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Click += (_, _) =>
            {
                controller.ToggleNewCollection();
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => { if (controller.IsCreatingCollection) name.Focus(FocusState.Programmatic); else select.Box.Focus(FocusState.Programmatic); });
            };
            swap.Children.Add(button);
        }
        var cancel = CancelButton("TvChannelsCollectCancel", controller.CloseCollect);
        var submit = AdminTvChannelsUi.Action(Text.T("live.collect.submit"), "TvChannelsCollectSubmit", style: "AccentButtonStyle", height: 36);
        submit.Click += (_, _) => _ = controller.SubmitCollectAsync();
        var content = new StackPanel { Spacing = 16, Children = { description, failed, pick, fields, problem, Footer(swap, cancel, submit) } };
        var dialog = NewDialog(Text.Counted("live.collect.title", controller.Collecting!.Ids.Count), content, 448, "TvChannelsCollectDialog");
        dialog.Opened += (_, _) => { if (controller.IsCreatingCollection) name.Focus(FocusState.Programmatic); else select.Box.Focus(FocusState.Programmatic); };
        return new()
        {
            Question = Question.Collect, Dialog = dialog,
            Follow = () =>
            {
                if (controller.Collecting is not { } draft) return;
                var creating = controller.IsCreatingCollection;
                AdminTvChannelsUi.Show(description, !creating);
                AdminTvChannelsUi.Show(failed, !creating && controller.CollectionsFailed);
                AdminTvChannelsUi.Show(pick, !creating && !controller.CollectionsFailed);
                AdminTvChannelsUi.Show(fields, creating);
                select.Set([.. (controller.OfferedCollections ?? []).Select(row => (row.Id, row.Name))], draft.CollectionId);
                select.Box.IsEnabled = !draft.Busy;
                name.IsEnabled = everyone.IsEnabled = granted.IsEnabled = !draft.Busy;
                everyone.IsChecked = draft.Everyone;
                granted.IsChecked = !draft.Everyone;
                SayProblem(nameProblem, draft.NameError);
                SayProblem(problem, draft.Error);
                AdminTvChannelsUi.Show(swap, !controller.HasNoneToChoose);
                AdminTvChannelsUi.Show(toNew, !creating);
                AdminTvChannelsUi.Show(back, creating);
                toNew.IsEnabled = back.IsEnabled = cancel.IsEnabled = !draft.Busy;
                submit.IsEnabled = controller.CanSubmitCollect;
                AdminTvChannelsUi.Relabel(submit, Text.T(draft.Busy ? "web.ui.saving" : creating ? "collections.create.submit" : "live.collect.submit"));
            },
            Refuse = () =>
            {
                if (controller.Collecting is { Busy: true }) return false;
                controller.CloseCollect();
                return true;
            },
        };

        // The guide filter's wording is the collections pages' own (WebUI GuideFilterField.tsx).
        RadioButton Choice(string labelKey, string helpKey, string id, bool value)
        {
            var label = AdminTvChannelsUi.Text(GuideText.T(labelKey), medium: true);
            var help = AdminTvChannelsUi.Text(GuideText.T(helpKey), 12, muted: true);
            var choice = new RadioButton { Content = new StackPanel { Children = { label, help } }, GroupName = "TvChannelsVisibility", MinWidth = 0, Padding = new(8, 6, 0, 0), VerticalContentAlignment = VerticalAlignment.Top };
            AutomationProperties.SetHelpText(choice, help.Text);
            choice.Click += (_, _) => controller.SetNewCollectionVisibility(value);
            return AdminTvChannelsUi.Named(choice, "TvChannelsVisibility_" + id, label.Text);
        }
    }
}

/// <summary>
/// Changes that are alike, one after another: what is moved marked, what makes room as such, and the channel others go beside in its place. A long
/// run shows its start and its end; the rest is added between them when it is asked for.
/// </summary>
internal sealed class AdminTvNumberRunView : StackPanel
{
    private readonly AdminTvNumberRun _run;
    private readonly StackPanel _first = new();
    private readonly StackPanel _last = new();
    private readonly Button _more;
    private readonly bool _isFirst;
    private int _opened, _drawn;

    internal AdminTvNumberRunView(AdminTvNumberRun run, bool first)
    {
        (_run, _isFirst) = (run, first);
        _more = AdminTvChannelsUi.Action("", "TvChannelsNumbersMore", style: "GhostButtonStyle");
        _more.HorizontalAlignment = HorizontalAlignment.Left;
        _more.Margin = new(4, 2, 4, 2);
        _more.Click += (_, _) => { _opened += AdminTvNumberRun.More; Draw(); };
        Children.Add(_first);
        Children.Add(_more);
        Children.Add(_last);
        Draw();
    }

    private void Draw()
    {
        var (first, hidden, last) = _run.Shown(_opened);
        // Those at the end are part of the start once nothing is left out.
        if (hidden == 0) _last.Children.Clear();
        for (; _drawn < first.Count; _drawn++) _first.Children.Add(Line(first[_drawn], divided: _drawn > 0 || !_isFirst));
        if (hidden > 0 && _last.Children.Count == 0) foreach (var line in last) _last.Children.Add(Line(line, divided: true));
        AdminTvChannelsUi.Show(_more, hidden > 0);
        if (hidden > 0) AdminTvChannelsUi.Relabel(_more, Text.Counted("channels.arrange.showMore", hidden));
    }

    private static Border Line(AdminTvNumberLine line, bool divided)
    {
        var row = new Grid { ColumnSpacing = 12, Padding = new(12, 6, 12, 6), MinHeight = 32 };
        foreach (var width in new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }) row.ColumnDefinitions.Add(new() { Width = width });
        var name = AdminTvChannelsUi.Text(line.Change?.Name ?? line.Stays!.Name, muted: !line.Placed, wrap: false, medium: line.Placed);
        name.TextReadingOrder = TextReadingOrder.DetectFromContent;
        AdminTvChannelsUi.SetTip(name, name.Text);
        row.Children.Add(name);
        if (line.Change is { } change)
        {
            if (!line.Placed)
            {
                var tag = AdminTvChannelsUi.Badge(AdminTvChannelsUi.Text(Text.T("channels.arrange.madeRoom"), 12));
                Grid.SetColumn(tag, 1);
                row.Children.Add(tag);
            }
            var numbers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Number(change.From, true), AdminTvChannelsUi.Icon("arrow-right", 14, AdminTvChannelsUi.Muted), Number(change.To, false) } };
            Grid.SetColumn(numbers, 2);
            row.Children.Add(numbers);
        }
        else
        {
            var stays = Number(line.Stays!.Number, true);
            Grid.SetColumn(stays, 2);
            row.Children.Add(stays);
        }
        // Moved ones have an edge at their start and a ground of their own.
        var edge = new Border { Child = row, BorderThickness = new(2, 0, 0, 0), BorderBrush = line.Placed ? Ui.Brush("AccentBrush") : AdminTvChannelsUi.Clear };
        if (line.Placed) edge.Background = Ui.Tint("AccentBackgroundBrush", .6, Ui.Surface);
        return new Border { Child = edge, BorderThickness = new(0, divided ? 1 : 0, 0, 0), BorderBrush = Ui.Solid(Ui.Border, .6) };
    }

    private static TextBlock Number(string? number, bool muted)
    {
        var text = AdminTvChannelsUi.Text(string.IsNullOrEmpty(number) ? Text.None : number, muted: muted, wrap: false);
        Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        return text;
    }
}
