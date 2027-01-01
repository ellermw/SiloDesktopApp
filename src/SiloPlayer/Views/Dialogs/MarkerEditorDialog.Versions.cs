using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Localization;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Dialogs;

public sealed partial class MarkerEditorDialog
{
    private ComboBox? _versionPicker;
    private Grid? _versionRow;
    private int? _selectedFileId;

    private void ConfigureVersionPicker(IReadOnlyList<FileVersion> versions, IReadOnlyList<PlaybackVariant>? variants, int? defaultFileId)
    {
        var editions = DetailVersionRanking.Editions(versions, variants)
            .Where(edition => edition.Versions.Any(version => version.FileId > 0)).ToList();
        var seen = new HashSet<int>();
        var choices = new List<(DetailVersionRanking.Edition Edition, FileVersion File)>();
        foreach (var edition in editions)
        {
            // As on the title page, show the main versions by resolution first.
            // Markers are per file, so add later split parts in presentation order.
            foreach (var version in ItemDetailPage.OrderVersionsForMenu(edition.Versions).Concat(edition.AllVersions))
                if (version.FileId > 0 && seen.Add(version.FileId)) choices.Add((edition, version));
        }
        if (choices.Count == 0) return;
        var selected = choices.FindIndex(choice => choice.File.FileId == defaultFileId);
        if (selected < 0) selected = 0;
        _selectedFileId = choices[selected].File.FileId;
        if (choices.Count == 1) return;

        var label = Text(AppStrings.Get("web.detail.versions.versionButton", fallback: "Version"));
        label.FontWeight = FontWeights.Medium;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.Keyed("web.detail.versions.versionButton");
        var picker = _versionPicker = new ComboBox { FontSize = 14, MinWidth = 0, MinHeight = 36, HorizontalAlignment = HorizontalAlignment.Stretch };
        // The dialog's popup can realize the selector after the initial
        // typography walk. Give it a design baseline before first layout so
        // the selected value and the separate dropdown use the same scale.
        App.Services.GetService<AccessibilityService>()?.SetLayoutTextSize(picker, 14);
        AutomationProperties.SetAutomationId(picker, "MarkerVersionPicker");
        AutomationProperties.SetName(picker, label.Text);
        picker.KeyedName("web.detail.versions.versionButton");
        var fileName = Text("", 12, muted: true);
        fileName.TextWrapping = TextWrapping.NoWrap;
        fileName.TextTrimming = TextTrimming.CharacterEllipsis;
        var row = _versionRow = new Grid { ColumnSpacing = 8, RowSpacing = 4 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(88) });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.Children.Add(label);
        Grid.SetColumn(picker, 1); row.Children.Add(picker);
        Grid.SetColumn(fileName, 1); Grid.SetRow(fileName, 1); row.Children.Add(fileName);
        Body.Children.Insert(Body.Children.IndexOf(Status), row);

        foreach (var choice in choices)
            picker.Items.Add(new ComboBoxItem { Tag = choice.File, MinWidth = 0 });
        void SetOptionLabels()
        {
            var hasNamedEditions = editions.Any(edition => edition.Key.Length != 0);
            var options = choices.Select(choice => VersionLabel(choice.Edition, choice.File, editions.Count > 1, hasNamedEditions)).ToArray();
            var labels = options.GroupBy(option => option.Label).ToDictionary(group => group.Key, group => group.Count());
            var detailed = options.Select(option => (option.Label, Detail: labels[option.Label] > 1 ? option.Detail : "")).ToArray();
            var descriptions = detailed.GroupBy(option => option).ToDictionary(group => group.Key, group => group.Count());
            for (var index = 0; index < options.Length; index++)
            {
                var (title, detail) = detailed[index];
                var name = choices[index].File.FileName;
                var text = detail.Length == 0 ? title : title + " · " + detail;
                if (descriptions[detailed[index]] > 1 && !string.IsNullOrEmpty(name)) text += " · \u2068" + name + "\u2069";
                ((ComboBoxItem)picker.Items[index]).Content = text;
            }
        }
        void SetFileName(FileVersion version)
        {
            fileName.Text = version.FileName ?? "";
            fileName.Visibility = fileName.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        SetOptionLabels();
        AppLocalization.Register(picker, SetOptionLabels);
        picker.SelectedIndex = selected;
        SetFileName(choices[selected].File);
        picker.SelectionChanged += async (_, _) =>
        {
            if (!_selectedFileId.HasValue || Busy || !CanAct || picker.SelectedItem is not ComboBoxItem { Tag: FileVersion file } || file.FileId == _selectedFileId) return;
            _selectedFileId = file.FileId;
            SetFileName(file);
            await LoadSafelyAsync();
        };
        Opened += (_, _) => App.Services.GetService<AccessibilityService>()?.ApplySaved(this);
        picker.DropDownOpened += (_, _) =>
        {
            foreach (var item in picker.Items.OfType<ComboBoxItem>()) item.FontSize = picker.FontSize;
        };
    }

    private static (string Label, string Detail) VersionLabel(DetailVersionRanking.Edition edition, FileVersion file, bool showEdition, bool hasNamedEditions)
    {
        var quality = ItemDetailPage.BuildQualitySummary(file);
        var detail = ItemDetailPage.BuildVersionDetailLine(file);
        var label = quality.Length > 0 ? quality : detail;
        if (label.Length == 0)
            label = AppStrings.Get("web.detail.versions.fileIdFallback", new Dictionary<string, object?> { ["id"] = file.FileId }, $"File {file.FileId}");
        if (showEdition)
            label = ItemDetailPage.BuildEditionLabel(new PlaybackVariant { EditionKey = edition.Key, EditionRaw = edition.Raw }, hasNamedEditions) + " · " + label;
        if (file.PresentationPartTotal > 1 && file.PresentationPartIndex is int part)
            label = AppStrings.Get("web.issues.version.part", new Dictionary<string, object?> { ["label"] = label, ["part"] = part }, $"{label} · Part {part}");
        return (label, quality.Length == 0 ? "" : detail);
    }
}
