using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Services;

namespace SiloPlayer.Views;

/// <summary>Official #7062: the Live group at the foot of Settings &gt; Playback, and which TV rows a device's page has.</summary>
public sealed partial class SettingsPage
{
    /// <summary>What the group shows, and the identity it was read for. A null entry has not been read: its control cannot be used.</summary>
    private sealed record LiveTvShown(SettingsApi Api, ApiRequestContext Authority, int? ServerBuffer, bool Logos,
        ContractEffectiveSettingEntry? Buffer, ContractEffectiveSettingEntry? Logo);

    private const string LiveTvServerDefault = "server";
    private LiveTvShown? _liveTv;
    private CancellationTokenSource? _liveTvRead;
    private bool _liveTvRendering;

    private void CancelLiveTvSettingsRead()
    {
        _liveTvRead?.Cancel();
        _liveTvRead = null;
        // Never authorize a write from a retained source when reopening Playback.
        _liveTv = null;
        LiveTvBufferComboBox.IsEnabled = LiveTvLogosToggle.IsEnabled = false;
        LiveTvRetryButton.Visibility = Visibility.Collapsed;
    }

    private void LiveTvRetryButton_Click(object sender, RoutedEventArgs e) => _ = LoadLiveTvSettingsAsync();

    private void ShowLiveTvRetry()
    {
        LiveTvRetryButton.Content = L("common.retry", "Retry");
        LiveTvRetryButton.Visibility = Visibility.Visible;
    }

    /// <summary>The group appears once, with its values, and later reads change it in place.</summary>
    private async Task LoadLiveTvSettingsAsync()
    {
        var previous = _liveTv;
        CancelLiveTvSettingsRead();
        var gate = App.Services.GetService<TvPlaybackGate>();
        var api = App.Services.GetService<SettingsApi>();
        if (gate == null || api == null) return;
        var (context, authority) = api.CaptureLiveTvContext();
        if (previous?.Authority != authority)
            LiveTvSettingsCard.Visibility = Visibility.Collapsed;
        using var read = new CancellationTokenSource();
        _liveTvRead = read;
        var token = read.Token;
        void CheckCurrent()
        {
            token.ThrowIfCancellationRequested();
            if (!api.IsCurrentContext(context))
                throw new OperationCanceledException("The settings context changed.");
        }
        try
        {
            var tv = await gate.ReadDocumentAsync(token);
            CheckCurrent();
            if (!LiveTvSettings.Available(tv)) { LiveTvSettingsCard.Visibility = Visibility.Collapsed; return; }
            var serverBuffer = LiveTvSettings.ServerBuffer(tv);
            var logos = LiveTvSettings.LogosSupported(await api.GetContractCapabilitiesAsync(context, token));
            CheckCurrent();
            if (serverBuffer == null && !logos) { LiveTvSettingsCard.Visibility = Visibility.Collapsed; return; }

            var keys = new List<string>();
            if (serverBuffer != null) keys.Add(LiveTvSettings.BufferKey);
            if (logos) keys.Add(LiveTvSettings.LogosKey);
            var values = (await api.ReadPlaybackSettingsAsync(context, keys, ct: token)).Settings;
            CheckCurrent();
            // The group goes below what the page already holds, so its first showing waits for the page's own load.
            if (previous == null && ViewModel.LoadCommand.ExecutionTask is { IsCompleted: false } loading) await Task.WhenAny(loading);
            CheckCurrent();

            _liveTv = new(api, authority, serverBuffer, logos,
                values.FirstOrDefault(value => value.Key == LiveTvSettings.BufferKey),
                values.FirstOrDefault(value => value.Key == LiveTvSettings.LogosKey));
            RenderLiveTvSettings();
        }
        catch (Exception) when (token.IsCancellationRequested) { } // A retired request can also fault after cancellation.
        catch (Exception ex)
        {
            Debug.WriteLine($"Live TV settings could not be read: {ex}");
            _liveTv = null;
            LiveTvBufferComboBox.IsEnabled = LiveTvLogosToggle.IsEnabled = false;
            LiveTvBufferRow.Visibility = LiveTvLogosRow.Visibility = LiveTvSeparator.Visibility = Visibility.Collapsed;
            ShowLiveTvRetry();
            LiveTvSettingsCard.Visibility = Visibility.Visible;
        }
        finally
        {
            if (ReferenceEquals(_liveTvRead, read)) _liveTvRead = null;
        }
    }

    private void RenderLiveTvSettings()
    {
        if (_liveTv is not { } shown) return;
        _liveTvRendering = true;
        try
        {
            LiveTvBufferRow.Visibility = shown.ServerBuffer != null ? Visibility.Visible : Visibility.Collapsed;
            LiveTvLogosRow.Visibility = shown.Logos ? Visibility.Visible : Visibility.Collapsed;
            LiveTvSeparator.Visibility = shown.ServerBuffer != null && shown.Logos ? Visibility.Visible : Visibility.Collapsed;
            if (shown.ServerBuffer is { } serverSeconds) RenderLiveTvBuffer(serverSeconds, shown.Buffer);
            if (shown.Logo != null) LiveTvLogosToggle.IsOn = LiveTvSettings.LogosShown(shown.Logo);
            LiveTvLogosToggle.IsEnabled = shown.Logo != null;
            if (shown.ServerBuffer != null && shown.Buffer == null || shown.Logos && shown.Logo == null) ShowLiveTvRetry();
            LiveTvSettingsCard.Visibility = Visibility.Visible;
            ReflowSettingsRows(LiveTvSettingsCard, SettingsViewportWidth < 768);
        }
        finally { _liveTvRendering = false; }
    }

    private void RenderLiveTvBuffer(int serverSeconds, ContractEffectiveSettingEntry? entry)
    {
        var own = LiveTvSettings.OwnBuffer(entry);
        var choices = LiveTvSettings.BufferChoices(own)
            .Select(seconds => (Tag: seconds.ToString(CultureInfo.InvariantCulture), Label: LiveTvSettings.BufferLabel(seconds)))
            .Prepend((Tag: LiveTvServerDefault, Label: LiveTvSettings.ServerDefaultLabel(serverSeconds)))
            .ToList();
        var combo = LiveTvBufferComboBox;
        if (!combo.Items.OfType<ComboBoxItem>().Select(item => ((string)item.Tag, (string)item.Content)).SequenceEqual(choices))
        {
            combo.Items.Clear();
            foreach (var (tag, label) in choices) combo.Items.Add(new ComboBoxItem { Content = label, Tag = tag });
        }
        var selected = entry == null ? null : own?.ToString(CultureInfo.InvariantCulture) ?? LiveTvServerDefault;
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == selected);
        combo.IsEnabled = entry != null;
    }

    private async void LiveTvBufferComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (_liveTvRendering || _liveTv is not { Buffer: { } entry } shown
                || LiveTvBufferComboBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
            int? chosen = tag == LiveTvServerDefault ? null : int.Parse(tag, CultureInfo.InvariantCulture);
            if (chosen == LiveTvSettings.OwnBuffer(entry)) return;
            await SaveLiveTvSettingAsync(shown, context => LiveTvSettings.SaveBufferAsync(shown.Api, context, chosen, entry.Source == "profile_device"));
        }
        catch (Exception ex) { Debug.WriteLine($"Live TV buffer edit failed: {ex}"); }
    }

    private async void LiveTvLogosToggle_Toggled(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_liveTvRendering || _liveTv is not { Logo: { } entry } shown) return;
            var chosen = LiveTvLogosToggle.IsOn;
            if (chosen == LiveTvSettings.LogosShown(entry)) return;
            await SaveLiveTvSettingAsync(shown, context => LiveTvSettings.SaveLogosAsync(shown.Api, context, chosen, entry.Source == "profile_device"));
        }
        catch (Exception ex) { Debug.WriteLine($"Live TV logo edit failed: {ex}"); }
    }

    private async Task SaveLiveTvSettingAsync(LiveTvShown shown, Func<ApiRequestContext, Task> save)
    {
        var saving = shown with { Buffer = null, Logo = null };
        _liveTv = saving;
        try
        {
            LiveTvBufferComboBox.IsEnabled = LiveTvLogosToggle.IsEnabled = false;
            LiveTvRetryButton.Visibility = Visibility.Collapsed;
            // Transport catch-up retires requests, not the account, profile, device or permissions.
            var (context, authority) = shown.Api.CaptureLiveTvContext();
            if (authority != shown.Authority)
                throw new OperationCanceledException("The profile, device or permissions changed.");
            await save(context);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Live TV setting change failed: {ex}");
            App.Services.GetRequiredService<ToastService>().Error(ex is LiveTvOverrideClearException ? ex.Message
                : L("web.settings.playback.saveFailed", "Failed to save playback setting"));
        }
        finally
        {
            // Navigation or a newer load owns its own reconciliation. Never restore the old source.
            if (ReferenceEquals(_liveTv, saving)) await LoadLiveTvSettingsAsync();
        }
    }

    /// <summary>A server before the TV keys asks nothing more: its definitions hold none of them.</summary>
    private static async Task<IReadOnlyList<DeviceSettingDefinition>> OfferedDeviceSettingsAsync(IReadOnlyList<DeviceSettingDefinition> definitions)
    {
        if (!definitions.Any(definition => definition.Key is LiveTvSettings.BufferKey or LiveTvSettings.LogosKey)) return definitions;
        var gate = App.Services.GetService<TvPlaybackGate>();
        return LiveTvSettings.DeviceSettings(definitions, gate == null ? null : await gate.ReadDocumentAsync());
    }
}
