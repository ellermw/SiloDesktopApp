using Microsoft.UI.Xaml.Automation;
using SiloPlayer.Core.Models.Catalog;
using SiloPlayer.Core.Services;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;

namespace SiloPlayer.Views.Dialogs;

internal sealed partial class EpisodeOrderDialog
{
    internal Func<Task<ArtworkUploadFile?>> SeasonPosterPicker { get; set; } = PickSeasonPosterAsync;

    private static async Task<ArtworkUploadFile?> PickSeasonPosterAsync()
    {
        if (App.MainWindowInstance is not { } window) return null;
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
        foreach (var extension in ItemArtworkUpload.PickerExtensions) picker.FileTypeFilter.Add(extension);
        if (await picker.PickSingleFileAsync() is not { } file) return null;
        var length = (long)(await file.GetBasicPropertiesAsync()).Size;
        var type = file.FileType.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            _ => ItemArtworkUpload.UnnamedType,
        };
        return new(file.Name, type, length, async token => await file.OpenStreamForReadAsync().WaitAsync(token));
    }

    private sealed partial class SeasonArranger
    {
        private readonly HashSet<string> _posterUploads = new(StringComparer.Ordinal);
        private SeasonDetails? _details;
        private TextBlock? _episodeHeading;
        internal bool HasPendingPosterUploads => _posterUploads.Count > 0;

        private void UpdateSeasonDetails(string id, bool artworkChanged = false)
        {
            if (_model.Season(id) is not { } season) return;
            var name = _model.Label(id);
            if (_model.Active == id && _episodeHeading != null) _episodeHeading.Text = name;
            if (_focusTargets.GetValueOrDefault(GripId(id, true)) is Button grip)
            {
                var dragName = A("drag", ("name", name));
                AutomationProperties.SetName(grip, dragName);
                ToolTipService.SetToolTip(grip, dragName);
            }
            if (_focusTargets.GetValueOrDefault(SeasonId(id)) is RadioButton radio)
            {
                var meta = A("episodeCount", ("count", season.EpisodeKeys.Count));
                if (artworkChanged)
                {
                    var poster = season.Poster?.PosterUrl ?? _model.ProviderSeason(_model.Number(id))?.ProviderPosterUrl;
                    SetSeasonChoiceContent(radio, name, meta, SeasonArtwork(poster));
                }
                else if (radio.Content is Grid row && row.Children.OfType<StackPanel>().FirstOrDefault() is { } labels
                    && labels.Children.FirstOrDefault() is TextBlock label)
                {
                    label.Text = name;
                    AutomationProperties.SetName(radio, name + " · " + meta);
                }
            }
            _owner.RenderArrangementCommands();
        }

        private async Task UploadSeasonPosterAsync(string id)
        {
            if (_busy || !_posterUploads.Add(id)) return;
            var uploadView = _details?.Id == id ? _details : null;
            var heldFocus = uploadView?.HoldUploadFocus() == true;
            Refresh();
            try
            {
                if (await _owner.SeasonPosterPicker() is not { } file || !IsCurrent()) return;
                var ct = _owner._lifetime.Token;
                if (ItemArtworkUpload.Check(file.ContentType, file.Length) != ArtworkUploadRefusal.None ||
                    await ItemArtworkUpload.ReadAsync(file, ct) is not { Length: > 0 } bytes)
                {
                    _owner._toast.Error(A("posterFailed"));
                    return;
                }
                if (!IsCurrent()) return;
                var uploaded = await _owner._api.UploadCustomSeasonPosterAsync(_owner._client.CaptureContext(),
                    _owner._seriesId, file.Name, bytes, file.ContentType, ct);
                if (!IsCurrent()) return;
                if (uploaded == null) _owner._toast.Error(A("posterFailed"));
                else if (_model.SetPoster(id, uploaded)) UpdateSeasonDetails(id, artworkChanged: true);
            }
            catch (OperationCanceledException) when (!IsCurrent()) { }
            catch (Exception)
            {
                if (IsCurrent()) _owner._toast.Error(A("posterFailed"));
            }
            finally
            {
                _posterUploads.Remove(id);
                Refresh();
                if (heldFocus && ReferenceEquals(_details, uploadView))
                    uploadView!.RestoreUploadFocus();
            }

            bool IsCurrentView() => _owner.Open && _owner.Current && ReferenceEquals(_owner._arrangeView, this);
            bool IsCurrent() => IsCurrentView() && _model.Season(id) != null;
            void Refresh()
            {
                if (!IsCurrentView()) return;
                if (_details?.Id == id) _details.RefreshPoster();
                _owner.RenderArrangementCommands();
            }
        }

        private sealed class SeasonDetails
        {
            private readonly SeasonArranger _arranger;
            private readonly EpisodeOrderDialog _dialog;
            private readonly CustomSeason? _inherited;
            private readonly string _from;
            private readonly Grid _panel = new() { ColumnSpacing = 16, RowSpacing = 16 };
            private readonly StackPanel _posterColumn = new() { Spacing = 6, Width = 128, HorizontalAlignment = HorizontalAlignment.Left };
            private readonly StackPanel _fields = new() { Spacing = 12 };
            private readonly Grid _poster = new() { Width = 128, Height = 192 };
            private readonly TextBlock _posterCaption;
            private readonly TextBlock _titleCaption;
            private readonly TextBlock _overviewCaption;
            private readonly Button _upload;
            private readonly Button _remove;
            private readonly Button _resetOverview;
            private readonly TextBox _title;
            private readonly TextBox _overview;
            private readonly Border _posterProgress;
            private readonly ProgressRing _spinner = new() { Width = 20, Height = 20 };
            private FrameworkElement? _posterArt;
            private string? _shownPoster;
            private bool? _wideColumns;
            internal string Id { get; }
            internal Border View { get; }

            internal SeasonDetails(SeasonArranger arranger, ArrangedSeason season)
            {
                _arranger = arranger;
                _dialog = arranger._owner;
                Id = season.Id;
                var number = arranger._model.Number(Id);
                _inherited = arranger._model.ProviderSeason(number);
                _from = A("fromProvider", ("provider", arranger.Provider), ("number", number));
                var useProvider = A("useProvider", ("provider", arranger.Provider));
                View = new Border
                {
                    BorderThickness = new Thickness(1), BorderBrush = Brush("BorderBrush"),
                    Background = Brush("SurfaceBrush"), CornerRadius = new CornerRadius(16),
                    Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 8), Child = _panel,
                };
                AutomationProperties.SetAutomationId(View, "arranger-details");

                _posterCaption = Caption("arranger-details-poster-caption", 10);
                _posterCaption.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White);
                _poster.Children.Add(new Border { Child = _posterCaption, CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 2, 6, 2), Margin = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(180, 0, 0, 0)) });
                _posterProgress = new Border { Child = _spinner, CornerRadius = new CornerRadius(6),
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(128, 0, 0, 0)),
                    Visibility = Visibility.Collapsed, IsHitTestVisible = false };
                AutomationProperties.SetAutomationId(_spinner, "arranger-details-poster-progress");
                _poster.Children.Add(_posterProgress);
                _upload = _dialog.Command(A("posterUpload"), "arranger-details-poster-upload", "SecondaryButtonStyle");
                _upload.HorizontalAlignment = HorizontalAlignment.Stretch;
                _upload.Click += async (_, _) => await _arranger.UploadSeasonPosterAsync(Id);
                _remove = _dialog.Command(_inherited?.ProviderPosterUrl is { Length: > 0 } ? useProvider : A("posterRemove"),
                    "arranger-details-poster-reset");
                _remove.HorizontalAlignment = HorizontalAlignment.Stretch;
                _remove.Click += (_, _) =>
                {
                    if (_arranger._busy || !_arranger._model.SetPoster(Id, null)) return;
                    _upload.Focus(FocusState.Keyboard);
                    RefreshPoster();
                    _arranger.UpdateSeasonDetails(Id, artworkChanged: true);
                };
                _posterColumn.Children.Add(_poster);
                _posterColumn.Children.Add(_upload);
                _posterColumn.Children.Add(_remove);

                _titleCaption = Caption("arranger-details-title-caption");
                _title = Input(A("titleLabel"), "arranger-details-title");
                _title.PlaceholderText = _inherited?.ProviderTitle is { Length: > 0 } title ? title : ArrangeSeasons.SeasonLabel(number);
                _title.Text = season.Title;
                _titleCaption.Text = TitleCaption(season.Title);
                // Update the draft synchronously; a close can precede TextChanged.
                _title.TextChanging += (input, _) =>
                {
                    if (CanEdit()) _arranger._model.Rename(Id, input.Text);
                };
                _title.TextChanged += (_, _) =>
                {
                    if (!IsCurrent()) return;
                    _titleCaption.Text = TitleCaption(_title.Text.Trim());
                    if (_shownPoster == null) RefreshPoster();
                    _arranger.UpdateSeasonDetails(Id);
                };
                _title.LostFocus += (_, _) =>
                {
                    if (CanEdit()) _title.Text = _title.Text.Trim();
                };
                _title.KeyDown += (_, args) =>
                {
                    if (args.Key != VirtualKey.Enter) return;
                    args.Handled = true;
                    FocusOverviewAfterInput();
                };
                _fields.Children.Add(Field(A("titleLabel"), _titleCaption, _title));

                _overviewCaption = Caption("arranger-details-overview-caption");
                _overview = Input(A("descriptionLabel"), "arranger-details-overview");
                _overview.PlaceholderText = A("descriptionPlaceholder");
                _overview.AcceptsReturn = true;
                _overview.TextWrapping = TextWrapping.Wrap;
                _overview.MinHeight = 96;
                _overview.MaxHeight = 256;
                ScrollViewer.SetVerticalScrollBarVisibility(_overview, ScrollBarVisibility.Auto);
                _overview.Text = season.Overview.Length > 0 ? season.Overview : _inherited?.ProviderOverview ?? "";
                _resetOverview = _dialog.Command(_inherited?.ProviderOverview is { Length: > 0 } ? useProvider : A("clear"),
                    "arranger-details-overview-reset");
                _resetOverview.Click += (_, _) =>
                {
                    if (!CanEdit()) return;
                    FocusOverviewAfterInput();
                    _overview.Text = _inherited?.ProviderOverview ?? "";
                    _arranger._model.SetOverview(Id, "");
                };
                _overview.TextChanging += (input, _) =>
                {
                    if (CanEdit()) _arranger._model.SetOverview(Id, input.Text);
                };
                _overview.TextChanged += (_, _) =>
                {
                    if (!IsCurrent()) return;
                    DescribeOverview();
                    _dialog.RenderArrangementCommands();
                };
                DescribeOverview();
                _fields.Children.Add(Field(A("descriptionLabel"), _overviewCaption, _overview, _resetOverview));
                var note = _dialog.Text(_inherited != null ? A("metaNoteSeasons", ("provider", arranger.Provider))
                    : A("metaNoteNoProvider", ("provider", arranger.Provider), ("number", number)), 12, muted: true);
                AutomationProperties.SetAutomationId(note, "arranger-details-note");
                _fields.Children.Add(IconText("info", note));

                _panel.Children.Add(_posterColumn);
                _panel.Children.Add(_fields);
                SetColumns(!_dialog._narrow && (_dialog.XamlRoot?.Size.Width ?? 1240) >= 1024);
                View.SizeChanged += (_, args) => SetColumns(args.NewSize.Width >= 510);
                RefreshPoster();
            }

            private bool IsCurrent() => _dialog.Open && _dialog.Current && ReferenceEquals(_dialog._arrangeView, _arranger)
                && ReferenceEquals(_arranger._details, this);

            private bool CanEdit() => !_arranger._busy && IsCurrent();

            internal bool HoldUploadFocus()
            {
                var anchor = _arranger._panes;
                if (_upload.XamlRoot is not { } root || !ReferenceEquals(
                        Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root), _upload)) return false;
                // Disabling the focused button can otherwise send its
                // activating character to the next editor text box.
                anchor.IsTabStop = true;
                if (anchor.Focus(FocusState.Keyboard)) return true;
                anchor.IsTabStop = false;
                return false;
            }

            internal void RestoreUploadFocus()
            {
                var anchor = _arranger._panes;
                if (anchor.XamlRoot is { } root && _upload.IsEnabled && CanEdit() && ReferenceEquals(
                        Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root), anchor))
                    _upload.Focus(FocusState.Keyboard);
                anchor.IsTabStop = false;
            }

            private void FocusOverviewAfterInput()
            {
                // Keep the activating key's character out of the text field
                // while the reset button disappears or Enter moves focus from the title.
                var focusAnchor = _arranger._panes;
                focusAnchor.IsTabStop = true;
                focusAnchor.Focus(FocusState.Keyboard);
                _dialog.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (!ReferenceEquals(_arranger._details, this)) return;
                    if (CanEdit() && _overview.IsLoaded) _overview.Focus(FocusState.Keyboard);
                    focusAnchor.IsTabStop = false;
                });
            }

            private string TitleCaption(string title) => title.Length > 0 ? A("custom")
                : _inherited?.ProviderTitle is { Length: > 0 } ? _from : A("titleDefault");

            private void DescribeOverview()
            {
                var text = _overview.Text.Trim().ReplaceLineEndings("\n");
                var inherited = _inherited?.ProviderOverview.Trim().ReplaceLineEndings("\n") ?? "";
                var own = text.Length > 0 && text != inherited;
                _overviewCaption.Text = own ? A("custom") : text.Length > 0 ? _from : A("none");
                _resetOverview.Visibility = own ? Visibility.Visible : Visibility.Collapsed;
            }

            internal void RefreshPoster()
            {
                if (_arranger._model.Season(Id) is not { } season) return;
                var url = season.Poster?.PosterUrl ?? _inherited?.ProviderPosterUrl;
                if (_posterArt == null || _shownPoster != url || url == null)
                {
                    if (_posterArt != null) _poster.Children.Remove(_posterArt);
                    _shownPoster = url;
                    _posterArt = url != null ? _dialog.FrameArtwork(url, 128, 192)
                        : new Border { Background = Brush("SurfaceRaisedBrush"), CornerRadius = new CornerRadius(6),
                            Padding = new Thickness(12), Child = _dialog.Text(
                                _arranger._model.DisplayTitle(Id) is { Length: > 0 } title ? title
                                    : ArrangeSeasons.SeasonLabel(_arranger._model.Number(Id)), 12, muted: true) };
                    if (_posterArt is Border { Child: TextBlock placeholder })
                    {
                        placeholder.HorizontalAlignment = HorizontalAlignment.Center;
                        placeholder.VerticalAlignment = VerticalAlignment.Center;
                        placeholder.TextAlignment = TextAlignment.Center;
                    }
                    else if (_posterArt is Border { Child: Image image })
                        AutomationProperties.SetAutomationId(image, "arranger-details-poster-image");
                    _poster.Children.Insert(0, _posterArt);
                }
                var custom = season.Poster != null;
                _posterCaption.Text = custom ? A("custom") : url != null ? _from : A("posterNone");
                var action = A(custom ? "posterReplace" : "posterUpload");
                ((TextBlock)_upload.Content).Text = action;
                AutomationProperties.SetName(_upload, action);
                _remove.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
                UpdateUploadState();
            }

            internal void UpdateUploadState()
            {
                var pending = _arranger._posterUploads.Contains(Id);
                _upload.IsEnabled = !pending && !_arranger._busy;
                _spinner.IsActive = pending;
                _posterProgress.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
            }

            private void SetColumns(bool wide)
            {
                if (_wideColumns == wide) return;
                _wideColumns = wide;
                _panel.ColumnDefinitions.Clear();
                _panel.RowDefinitions.Clear();
                _panel.ColumnDefinitions.Add(new() { Width = new GridLength(wide ? 128 : 1, wide ? GridUnitType.Pixel : GridUnitType.Star) });
                if (wide) _panel.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                else
                {
                    _panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
                    _panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
                }
                Grid.SetRow(_fields, wide ? 0 : 1);
                Grid.SetColumn(_fields, wide ? 1 : 0);
            }

            private TextBlock Caption(string id, double size = 11)
            {
                var text = _dialog.Text("", size, muted: true);
                AutomationProperties.SetAutomationId(text, id);
                return text;
            }

            private TextBox Input(string label, string id)
            {
                var input = new TextBox { FontSize = 14 * _dialog._textScale, IsTextScaleFactorEnabled = false };
                AutomationProperties.SetName(input, label);
                AutomationProperties.SetAutomationId(input, id);
                return input;
            }

            private FrameworkElement Field(string label, TextBlock caption, TextBox input, Button? reset = null)
            {
                var header = new Grid { ColumnSpacing = 6 };
                header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                var name = _dialog.Text(label, 12, muted: true);
                name.VerticalAlignment = VerticalAlignment.Center;
                AutomationProperties.SetLabeledBy(input, name);
                header.Children.Add(name);
                caption.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(caption, 1);
                header.Children.Add(caption);
                if (reset != null)
                {
                    header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
                    Grid.SetColumn(reset, 2);
                    header.Children.Add(reset);
                }
                return new StackPanel { Spacing = 6, Children = { header, input } };
            }
        }
    }
}
