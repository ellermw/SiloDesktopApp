using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using SiloPlayer.Core.Services.Admin;
using Sheet = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsDialog;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>Adds the chosen channels to one collection, or to a new one made here (WebUI <c>AddToCollectionDialog.tsx</c>), so that what is chosen is not lost to go and make it.</summary>
internal static class AdminTvSourceAddToCollection
{
    internal static AdminTvSourceChannelsDialog Create(Page page, AdminTvSourceCollect draft, Action close)
    {
        var description = Kit.Text(Text.T("live.collect.description"), muted: true);
        var select = new AdminTvSelect("TvSourceCollectSelect", Text.T("live.collect.collection"), double.NaN);
        select.Box.HorizontalAlignment = HorizontalAlignment.Stretch;
        select.Box.PlaceholderText = Text.T("live.collect.pick");
        select.Chosen += draft.Pick;
        var pick = Parts.Field(Text.T("live.collect.collection"), select.Box);

        var retry = Kit.Action(Text.T("common.retry"), "TvSourceCollectRetry");
        retry.Click += (_, _) => _ = draft.ReadAsync();
        var failed = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Kit.Text(Text.T("collections.loadFailed")), retry } };
        AutomationProperties.SetLiveSetting(failed, AutomationLiveSetting.Assertive);

        // --- A new collection
        var name = new AdminTvSourceChannelInput(Text.T("collections.field.name"), "TvSourceCollectName", AdminTvGroupCollection.MaxNameLength, draft.SetName);
        Sheet.SendOnEnter(name, draft.SubmitAsync);
        var nameProblem = Parts.Problem("TvSourceCollectNameError");
        RadioButton Who(string key, bool everyone) => Parts.Choice(Text.T(everyone ? "collections.filter.show" : "collections.create.visibility.grantedOnly"),
            Text.T(everyone ? "collections.filter.showHelp" : "collections.filter.grantedHelp"),
            "TvSourceCollectVisibility", "TvSourceCollect_" + key, () => draft.SetEveryone(everyone)).Button;
        var everyone = Who("everyone", true);
        var granted = Who("grantedOnly", false);
        var fields = new StackPanel
        {
            Spacing = 16,
            Children =
            {
                Parts.Field(Text.T("collections.field.name"), name.Box, nameProblem),
                new StackPanel { Spacing = 8, Children = { Kit.Text(Text.T("collections.filter.title"), medium: true),
                    Kit.Text(Text.T("collections.filter.help"), 12, muted: true), everyone, granted } },
            },
        };

        var problem = Parts.Problem("TvSourceCollectError");
        var toNew = Kit.Action(Text.T("collections.new"), "TvSourceCollectNew", "plus", "GhostButtonStyle", 36);
        var back = Kit.Action(Text.T("common.back"), "TvSourceCollectBack", style: "GhostButtonStyle", height: 36);
        var swap = new Grid();
        foreach (var button in new[] { toNew, back })
        {
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Click += (_, _) =>
            {
                draft.ToggleNew();
                page.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Aim);
            };
            swap.Children.Add(button);
        }
        var cancel = Sheet.Cancel("TvSourceCollectCancel", close);
        var submit = Sheet.Submit(Text.T("live.collect.submit"), "TvSourceCollectSubmit", draft.SubmitAsync);
        var content = new StackPanel { Spacing = 16, Children = { description, failed, pick, fields, problem, Sheet.Footer(swap, cancel, submit) } };
        var dialog = Sheet.New(page, draft.Title, content, 448, "TvSourceCollectDialog");
        dialog.Opened += (_, _) => Aim();
        void AskName() => name.Box.Focus(FocusState.Programmatic);
        draft.Changed += Follow;
        draft.NameAsked += AskName;
        return new()
        {
            Dialog = dialog, Follow = Follow,
            Refuse = () =>
            {
                if (draft.IsSaving) return false;
                close();
                return true;
            },
            Leave = () =>
            {
                draft.Changed -= Follow;
                draft.NameAsked -= AskName;
            },
        };

        void Aim()
        {
            if (draft.IsCreating) name.Box.Focus(FocusState.Programmatic);
            else select.Box.Focus(FocusState.Programmatic);
        }

        void Follow()
        {
            var creating = draft.IsCreating;
            var ready = !draft.IsSaving;
            Parts.Show(description, !creating);
            Parts.Show(failed, !creating && draft.ReadFailed);
            Parts.Show(pick, !creating && !draft.ReadFailed);
            Parts.Show(fields, creating);
            select.Set([.. (draft.Offered ?? []).Select(row => (row.Id, row.Name))], draft.CollectionId);
            name.Show(draft.Name);
            select.Box.IsEnabled = name.Box.IsEnabled = everyone.IsEnabled = granted.IsEnabled = ready;
            everyone.IsChecked = draft.Everyone;
            granted.IsChecked = !draft.Everyone;
            Parts.Say(nameProblem, draft.NameError);
            Parts.Say(problem, draft.Error);
            Parts.Show(swap, !draft.HasNoneToChoose);
            Parts.Show(toNew, !creating);
            Parts.Show(back, creating);
            toNew.IsEnabled = back.IsEnabled = cancel.IsEnabled = ready;
            submit.IsEnabled = draft.CanSubmit;
            Kit.Relabel(submit, Text.T(draft.IsSaving ? "web.ui.saving" : creating ? "collections.create.submit" : "live.collect.submit"));
        }
    }
}
