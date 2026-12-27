using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Helpers;
using SiloPlayer.Services;
using SiloPlayer.Views.Admin;
using A = SiloPlayer.Controls.AdminMonitorUi;
using P = SiloPlayer.Core.Services.Admin.AdminSubtitleJobsPresentation;

namespace SiloPlayer.Controls;

internal static class AdminSubtitleJobRow
{
    public static FrameworkElement Create(AdminSubtitleJob job, ServerActivityStore store, AdminSubtitleJobsSnapshot snapshot, bool compact)
    {
        var title = P.JobTitle(job);
        var details = new StackPanel { Spacing = 4 };
        details.Children.Add(A.Text(title, compact ? 12 : 14, A.Foreground, FontWeights.Medium, trim: false));
        var metadata = new LogsWrapPanel { Spacing = 12, RowSpacing = 2 };
        metadata.Children.Add(A.Text($"{P.Kind(job)} · {P.Language(job.Language)}", 12, A.Muted, trim: false));
        metadata.Children.Add(A.Text(P.Requester(job), 12, A.Muted, trim: false));
        if (!job.IsActive && DateTimeOffset.TryParse(job.UpdatedAt, CultureInfo.InvariantCulture, out var updated))
            metadata.Children.Add(A.Text(DateTimeDisplay.FormatInsightsTimestamp(updated), 12, A.Muted));
        details.Children.Add(metadata);
        var row = new Grid
        {
            ColumnSpacing = 12, Padding = compact ? new(0, 6, 0, 6) : new(16, 12, 16, 12),
            ColumnDefinitions = { new() { Width = new(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } },
            Children = { details },
        };
        AutomationProperties.SetAutomationId(row, "AdminSubtitleJob_" + job.Id);
        FrameworkElement action;
        if (job.IsActive)
        {
            var percent = AdminTasksText.ClampProgress(job.Progress * 100);
            var progress = new ProgressBar
            {
                Style = (Style)Application.Current.Resources["RequestDownloadProgressBarStyle"],
                Background = A.Solid(A.Primary, .20), Value = percent, Maximum = 100, Height = 4, MinHeight = 4,
                VerticalAlignment = VerticalAlignment.Center, Foreground = A.Solid(A.PrimaryText),
            };
            AutomationProperties.SetName(progress, title);
            var progressLine = new Grid
            {
                ColumnSpacing = 8, Margin = new(0, 4, 0, 0),
                ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = new(1, GridUnitType.Star) }, new() { Width = GridLength.Auto } },
            };
            progressLine.Children.Add(A.Text(P.Status(job), 12, A.Muted));
            Grid.SetColumn(progress, 1);
            progressLine.Children.Add(progress);
            var percentLabel = A.Text(AdminTasksText.Progress(percent), 12, A.Muted);
            Grid.SetColumn(percentLabel, 2);
            progressLine.Children.Add(percentLabel);
            // A maximum width on the stretched line centers it on wide pages.
            // Constrain the first grid column to keep the bar under its own title.
            details.Children.Add(new Grid
            {
                ColumnDefinitions = { new() { Width = new(1, GridUnitType.Star), MaxWidth = 512 } },
                Children = { progressLine },
            });

            var name = P.Text("cancel", "title", title);
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(new Border
            {
                Width = 9, Height = 9, CornerRadius = new(1.5), Background = A.Solid(A.Foreground),
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (!compact)
                content.Children.Add(A.Text(AppStrings.Get("common.cancel", fallback: "Cancel"), 12, A.Foreground, FontWeights.Medium));
            var cancel = Outline(content, name);
            AutomationProperties.SetAutomationId(cancel, "AdminSubtitleCancel_" + job.Id);
            ToolTipService.SetToolTip(cancel, name);
            cancel.IsEnabled = !snapshot.PendingCancellations.Contains(job.Id);
            cancel.Click += async (_, _) =>
            {
                // A denial revokes the subtitle grant, not the administrator's ownership of the error.
                var epoch = store.Current.Epoch;
                bool SameAuthority() => store.Current is { IsActingAdmin: true } current && current.Epoch == epoch;
                var result = await store.CancelSubtitleJobAsync(snapshot.Grant, job);
                if (result == AdminSubtitleCancelResult.Failed && SameAuthority())
                    App.Services.GetService<ToastService>()?.Error(P.Text("cancelError"), isCurrent: SameAuthority);
            };
            action = cancel;
        }
        else
        {
            var failed = job.Status == "failed";
            var badge = Badge(P.Status(job), failed);
            if (!failed && job.Status != "completed")
            {
                badge.Background = null;
                badge.BorderBrush = A.Solid(A.Border);
                badge.BorderThickness = new(1);
                badge.MaxWidth = 128;
            }
            action = badge;
        }
        Grid.SetColumn(action, 1);
        row.Children.Add(action);
        return row;
    }

    internal static Border Badge(string text, bool failed = false) => new()
    {
        CornerRadius = new(6), Padding = new(7, 3, 7, 3), VerticalAlignment = VerticalAlignment.Center,
        Background = failed ? A.Solid(A.DestructiveFill) : A.Solid(A.Foreground, 0.09),
        Child = A.Text(text, 11, failed ? Microsoft.UI.Colors.White : A.Foreground, FontWeights.SemiBold, trim: false),
    };

    internal static Button Outline(UIElement content, string name)
    {
        var button = new Button
        {
            Content = content, Padding = new(9, 4, 9, 4), MinHeight = 30, CornerRadius = new(7),
            VerticalAlignment = VerticalAlignment.Center,
            Background = A.Solid(A.Surface), BorderBrush = A.Solid(A.Border), BorderThickness = new(1),
        };
        AutomationProperties.SetName(button, name);
        return button;
    }
}
