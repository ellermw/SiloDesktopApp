using SiloPlayer.Core.Services.Admin;
using Sheet = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsDialog;
using Kit = SiloPlayer.Views.Admin.Tv.AdminTvChannelsUi;
using Parts = SiloPlayer.Views.Admin.Tv.AdminTvSourceChannelsUi;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourceChannelsText;

namespace SiloPlayer.Views.Admin.Tv;

/// <summary>Makes a collection of one group of the source (WebUI <c>GroupCollectionDialog.tsx</c>): one that keeps the group in sync, or one that starts with its channels.</summary>
internal static class AdminTvGroupCollectionDialog
{
    internal static AdminTvSourceChannelsDialog Create(Page page, AdminTvGroupCollection draft, Action close)
    {
        var name = new AdminTvSourceChannelInput(Text.T("collections.field.name"), "TvGroupCollectionName", AdminTvGroupCollection.MaxNameLength, draft.SetName);
        Sheet.SendOnEnter(name, draft.SubmitAsync);
        var problem = Parts.Problem("TvGroupCollectionError");
        var follow = Parts.Choice(Text.T("live.groupCollection.link"), Text.T("live.groupCollection.linkHelp"), "TvGroupCollection", "TvGroupCollectionLink", () => draft.SetFollows(true)).Button;
        var copy = Parts.Choice(Text.T("live.groupCollection.copy"), Text.T("live.groupCollection.copyHelp"), "TvGroupCollection", "TvGroupCollectionCopy", () => draft.SetFollows(false)).Button;
        var cancel = Sheet.Cancel("TvGroupCollectionCancel", close);
        var submit = Sheet.Submit(Text.T("live.groupCollection.submit"), "TvGroupCollectionSubmit", draft.SubmitAsync);
        // Its other name, while it works, does not move what is beside it.
        submit.MinWidth = 144;
        var content = new StackPanel
        {
            Spacing = 16,
            Children =
            {
                Kit.Text(Text.T("live.groupCollection.newChannels"), muted: true), Parts.Field(Text.T("collections.field.name"), name.Box), problem,
                new StackPanel { Spacing = 8, Children = { Kit.Text(Text.T("live.groupCollection.how"), medium: true), follow, copy } }, Sheet.Footer(null, cancel, submit),
            },
        };
        var dialog = Sheet.New(page, draft.Title, content, 448, "TvGroupCollectionDialog");
        void AskName() => name.Box.Focus(FocusState.Programmatic);
        dialog.Opened += (_, _) => { AskName(); name.Box.Select(name.Box.Text.Length, 0); };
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

        void Follow()
        {
            name.Show(draft.Name);
            follow.IsChecked = draft.Follows;
            copy.IsChecked = !draft.Follows;
            Parts.Say(problem, draft.Error);
            name.Box.IsEnabled = follow.IsEnabled = copy.IsEnabled = cancel.IsEnabled = submit.IsEnabled = !draft.IsSaving;
            Kit.Relabel(submit, Text.T(draft.IsSaving ? "web.ui.saving" : "live.groupCollection.submit"));
        }
    }
}
