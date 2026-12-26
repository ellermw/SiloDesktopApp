using SiloPlayer.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Downloads;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

public sealed partial class ItemDetailPage
{
    private CancellationTokenSource? _batchDownloadAttempt;

    private async Task ShowBatchDownloadDialogAsync(string seriesContentId, int? seasonNumber, string title)
    {
        // Acquire before discovery: More may be reopened while its HTTP read is held.
        if (_batchDownloadAttempt != null || !CanCurrentUserDownload() || ViewModel.Item is not { } item || XamlRoot == null) return;
        var client = App.Services.GetRequiredService<SiloApiClient>();
        // Viewer and title own the picker. Reconnect catch-up and access refreshes retire requests, not this dialog.
        var authority = client.CaptureIdentityContext();
        var navigation = _navigationCts;
        if (navigation == null || !IsCurrentDetail(item.ContentId)) return;
        var library = ViewModel.LibraryId;
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(navigation.Token);
        _batchDownloadAttempt = owner;
        var ct = owner.Token;
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(_batchDownloadAttempt, owner)
            && ReferenceEquals(_navigationCts, navigation) && IsCurrentDetail(item.ContentId)
            && ViewModel.LibraryId == library && client.IsCurrentIdentityContext(authority);
        // One width from the first frame, so a longer status or refusal never widens the open dialog.
        var content = new StackPanel { MaxWidth = 420, MinWidth = Math.Min(420, Math.Max(260, XamlRoot.Size.Width - 96)), Spacing = 12 };
        var status = new TextBlock { Text = "Preparing downloads…", TextWrapping = TextWrapping.Wrap };
        content.Children.Add(status);
        var dialog = SiloPlayer.Controls.MediaItemCardActions.Localize(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = seasonNumber.HasValue ? $"Download: {title} — {(seasonNumber == 0 ? "Specials" : $"Season {seasonNumber}")}" : $"Download: {title} — All Seasons",
            CloseButtonText = "Cancel", Content = content,
        }, closeButton: "common.cancel");
        void Retire() { if (!Current()) DispatcherQueue.TryEnqueue(() => { if (!owner.IsCancellationRequested) owner.Cancel(); dialog.Hide(); }); }
        var auth = App.Services.GetRequiredService<AuthService>();
        auth.UserChanged += Retire; auth.ProfileChanged += Retire; auth.LoggedOut += Retire;
        dialog.Closed += (_, _) => owner.Cancel();
        using var retirement = ct.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        try
        {
            var shown = dialog.ShowAsync();
            // Discovery runs separately so closing during a noncooperative response still retires immediately.
            async Task Populate()
            {
                try
                {
                    var api = new DownloadsApi(client);
                    var capability = await api.GetCapabilityAsync(ct);
                    if (!Current()) return;
                    if (!capability.CanCreateBatch) { status.Text = "Season/series downloads are not available."; return; }
                    // A season detail is the season item, whose episode route keeps Specials.
                    var seasonContentId = seasonNumber.HasValue && item.Type == "season" && item.SeriesId == seriesContentId
                        && item.SeasonNumber == seasonNumber ? item.ContentId : null;
                    var versions = capability.BatchVersion
                        ? await api.GetBatchTemplateVersionsAsync(seriesContentId, seasonNumber, library, seasonContentId, ct) : new List<FileVersion>();
                    if (!Current()) return;
                    status.Text = versions.Count > 0 ? "Choose an episode version as a template. Each episode uses its closest matching version." : "Each episode uses its best available version.";
                    ComboBox? versionPicker = null, qualityPicker = null;
                    if (versions.Count > 0)
                    {
                        versionPicker = new ComboBox { Header = "Version template", HorizontalAlignment = HorizontalAlignment.Stretch };
                        versionPicker.Items.Add("Best available for each episode");
                        foreach (var version in versions)
                            versionPicker.Items.Add(string.Join(" · ", new[] { version.EditionRaw, version.Resolution, version.CodecVideo, version.Hdr ? "HDR" : null }.Where(value => !string.IsNullOrWhiteSpace(value))));
                        versionPicker.SelectedIndex = 0;
                        content.Children.Add(versionPicker);
                    }
                    var qualities = capability.BulkQuality ? capability.QualityPresets.Distinct().ToList() : new List<string>();
                    if (qualities.Count > 0)
                    {
                        qualityPicker = new ComboBox { Header = "Quality", HorizontalAlignment = HorizontalAlignment.Stretch };
                        foreach (var quality in qualities) qualityPicker.Items.Add(quality == "original" ? "Original" : quality);
                        qualityPicker.SelectedIndex = Math.Max(0, qualities.IndexOf("original"));
                        content.Children.Add(qualityPicker);
                    }
                    var start = new Button { Content = "Start Download", HorizontalAlignment = HorizontalAlignment.Stretch };
                    var running = false;
                    const string reconcile = "Some downloads may already be registered. Check Downloads before starting another batch.";
                    // Server text is not always punctuated, so it is closed before another sentence follows it.
                    static string Sentence(string text) { text = text.Trim(); return text.Length == 0 || ".!?…".Contains(text[^1]) ? text : text + "."; }
                    // A closed or retired picker cannot show reconciliation, so the same viewer gets it as a toast.
                    void Abandon(string? failure = null)
                    {
                        dialog.Hide();
                        if (!client.IsCurrentIdentityContext(authority)) return;
                        var message = (failure ?? "Download registration was interrupted.") + " " + reconcile;
                        App.Services.GetRequiredService<ToastService>().Warning(message, "View Downloads", () =>
                        {
                            if (client.IsCurrentIdentityContext(authority)) App.Services.GetRequiredService<NavigationService>().Navigate<DownloadsPage>();
                            return Task.CompletedTask;
                        });
                    }
                    start.Click += async (_, _) =>
                    {
                        if (running) return;
                        // A retired owner closes the picker; it never leaves dead controls.
                        if (!Current()) { dialog.Hide(); return; }
                        running = true; start.IsEnabled = false;
                        if (versionPicker != null) versionPicker.IsEnabled = false;
                        if (qualityPicker != null) qualityPicker.IsEnabled = false;
                        var request = new DownloadRequest { ContentId = seriesContentId, Series = true, SeasonNumber = seasonNumber,
                            FileId = versionPicker is { SelectedIndex: > 0 } ? versions[versionPicker.SelectedIndex - 1].FileId : null,
                            Quality = qualityPicker is { SelectedIndex: >= 0 } ? qualities[qualityPicker.SelectedIndex] : "original" };
                        status.Text = "Registering downloads…";
                        var accepted = false;
                        try
                        {
                            var result = await api.CreateDownloadsAsync(request, ct, () => accepted = true);
                            var created = result.Downloads.Count; var skipped = result.Skipped.Count;
                            var registered = $"Registered {created} download{(created == 1 ? "" : "s")}." + (skipped > 0 ? $" {skipped} skipped: {string.Join(", ", result.Skipped.Select(s => s.Reason).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct())}" : "");
                            // Every page was accepted. A picker retired since then still reports the completed batch to the same viewer, never an interruption.
                            if (Current()) status.Text = registered;
                            if (client.IsCurrentIdentityContext(authority)) App.Services.GetRequiredService<ToastService>().Success(registered);
                            dialog.Hide();
                        }
                        // The dispatched page may be accepted although its owner was cancelled.
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Abandon(); }
                        // A client-error answer before any accepted page registered nothing, so there is nothing to reconcile.
                        // Server errors and transport failures stay uncertain and keep the reconciliation below.
                        catch (ApiException ex) when (!accepted && ex.StatusCode is >= 400 and < 500)
                        {
                            var refused = "No downloads were registered. "
                                + (ex.StatusCode == 429 ? DownloadFileTransfer.LimitMessage : Sentence(ex.Message));
                            if (!Current())
                            {
                                dialog.Hide();
                                if (client.IsCurrentIdentityContext(authority)) App.Services.GetRequiredService<ToastService>().Warning(refused);
                                return;
                            }
                            status.Text = refused;
                            // The same picker retries in place, with another template or quality when that was refused.
                            running = false; start.IsEnabled = true;
                            if (versionPicker != null) versionPicker.IsEnabled = true;
                            if (qualityPicker != null) qualityPicker.IsEnabled = true;
                        }
                        catch (Exception ex)
                        {
                            var limit = ex is ApiException { StatusCode: 429 } ? DownloadFileTransfer.LimitMessage : null;
                            if (!Current()) { Abandon(limit); return; }
                            // A previous page may be accepted, also when a retired request stops the cursor. A new attempt requires an explicit reconciliation.
                            var failure = limit ?? Sentence(ex is OperationCanceledException ? "The connection changed while registering downloads." : SiloPlayer.Controls.MediaItemCardActions.Problem(ex));
                            status.Text = (failure + " " + reconcile).TrimStart();
                            dialog.CloseButtonText = "Close";
                            var inspect = new Button { Content = "View Downloads" };
                            inspect.Click += (_, _) => { var current = Current(); dialog.Hide(); if (current) App.Services.GetRequiredService<NavigationService>().Navigate<DownloadsPage>(); };
                            content.Children.Add(inspect);
                        }
                    };
                    content.Children.Add(start);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { if (Current()) status.Text = ex is OperationCanceledException ? "The connection changed while preparing downloads. Close this dialog and try again." : SiloPlayer.Controls.MediaItemCardActions.Problem(ex); }
                finally { if (!Current()) dialog.Hide(); }
            }
            var population = Populate();
            await shown;
            owner.Cancel();
            // Populate catches failures itself; it can finish silently after a noncooperative wire settles.
            _ = population;
        }
        finally
        {
            auth.UserChanged -= Retire; auth.ProfileChanged -= Retire; auth.LoggedOut -= Retire;
            owner.Cancel();
            if (ReferenceEquals(_batchDownloadAttempt, owner)) _batchDownloadAttempt = null;
        }
    }
}
