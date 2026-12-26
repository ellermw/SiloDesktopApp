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
    private sealed record LiveTvShown(SettingsApi Api, ApiRequestContext Context, ApiIdentityContext Owner, int? ServerBuffer, bool Logos,
        ContractEffectiveSettingEntry? Buffer, ContractEffectiveSettingEntry? Logo);

    private const string LiveTvServerDefault = "server";
    private LiveTvShown? _liveTv;
    private CancellationTokenSource? _liveTvRead;
    private bool _liveTvRendering;
    private bool _liveTvSavingBuffer;
    private bool _liveTvSavingLogos;

    private void CancelLiveTvSettingsRead()
    {
        _liveTvRead?.Cancel();
        _liveTvRead = null;
    }

    private void HideLiveTvSettings()
    {
        _liveTv = null;
        LiveTvSettingsCard.Visibility = Visibility.Collapsed;
    }

    /// <summary>The group appears once, with its values, and later reads change it in place.</summary>
    private async Task LoadLiveTvSettingsAsync()
    {
        CancelLiveTvSettingsRead();
        var gate = App.Services.GetService<TvPlaybackGate>();
        var api = App.Services.GetService<SettingsApi>();
        if (gate == null || api == null) return;
        var context = api.CaptureContext();
        var owner = api.CaptureIdentityContext();
        // What another profile was shown never stands in for this one.
        if (_liveTv != null && _liveTv.Owner != owner) HideLiveTvSettings();
        using var read = new CancellationTokenSource();
        _liveTvRead = read;
        var token = read.Token;
        bool Current() => !token.IsCancellationRequested && api.IsCurrentContext(context);
        try
        {
            var tv = await gate.ReadDocumentAsync(token);
            if (!Current()) return;
            if (!LiveTvSettings.Available(tv)) { HideLiveTvSettings(); return; }
            var serverBuffer = LiveTvSettings.ServerBuffer(tv);
            var logos = _liveTv?.Logos == true;
            try { logos = LiveTvSettings.LogosSupported(await api.GetContractCapabilitiesAsync(context, token)); }
            catch (Exception ex) when (!token.IsCancellationRequested) { Debug.WriteLine($"Live TV settings capability check failed: {ex}"); }
            if (!Current()) return;
            if (serverBuffer == null && !logos) { HideLiveTvSettings(); return; }

            var keys = new List<string>();
            if (serverBuffer != null) keys.Add(LiveTvSettings.BufferKey);
            if (logos) keys.Add(LiveTvSettings.LogosKey);
            List<ContractEffectiveSettingEntry>? values = null;
            try { values = (await api.GetContractEffectiveSettingsAsync(context, keys, ct: token)).Settings; }
            catch (Exception ex) when (!token.IsCancellationRequested) { Debug.WriteLine($"Live TV settings could not be read: {ex}"); }
            // The group goes below what the page already holds, so its first showing waits for the page's own load.
            if (_liveTv == null && ViewModel.LoadCommand.ExecutionTask is { IsCompleted: false } loading) await Task.WhenAny(loading);
            if (!Current()) return;

            _liveTv = new(api, context, owner, serverBuffer, logos,
                values == null ? _liveTv?.Buffer : values.FirstOrDefault(value => value.Key == LiveTvSettings.BufferKey),
                values == null ? _liveTv?.Logo : values.FirstOrDefault(value => value.Key == LiveTvSettings.LogosKey));
            RenderLiveTvSettings();
        }
        catch (OperationCanceledException) { }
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
            if (shown.ServerBuffer is { } serverSeconds && !_liveTvSavingBuffer) RenderLiveTvBuffer(serverSeconds, shown.Buffer);
            if (!_liveTvSavingLogos)
            {
                LiveTvLogosToggle.IsOn = LiveTvSettings.LogosShown(shown.Logo);
                LiveTvLogosToggle.IsEnabled = shown.Logo != null;
            }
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
        if (_liveTvRendering || _liveTvSavingBuffer || _liveTv is not { Buffer: { } entry } shown
            || LiveTvBufferComboBox.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        int? chosen = tag == LiveTvServerDefault ? null : int.Parse(tag, CultureInfo.InvariantCulture);
        if (chosen == LiveTvSettings.OwnBuffer(entry)) return;
        _liveTvSavingBuffer = true;
        LiveTvBufferComboBox.IsEnabled = false;
        await SaveLiveTvSettingAsync(shown, () => LiveTvSettings.SaveBufferAsync(shown.Api, shown.Context, chosen, entry.Source == "profile_device"));
        _liveTvSavingBuffer = false;
        await RefreshLiveTvSettingsAsync();
    }

    private async void LiveTvLogosToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_liveTvRendering || _liveTvSavingLogos || _liveTv is not { Logo: { } entry } shown) return;
        var chosen = LiveTvLogosToggle.IsOn;
        if (chosen == LiveTvSettings.LogosShown(entry)) return;
        _liveTvSavingLogos = true;
        LiveTvLogosToggle.IsEnabled = false;
        await SaveLiveTvSettingAsync(shown, () => LiveTvSettings.SaveLogosAsync(shown.Api, shown.Context, chosen, entry.Source == "profile_device"));
        _liveTvSavingLogos = false;
        await RefreshLiveTvSettingsAsync();
    }

    private static async Task SaveLiveTvSettingAsync(LiveTvShown shown, Func<Task> save)
    {
        if (!shown.Api.IsCurrentContext(shown.Context)) return;
        try { await save(); }
        catch (Exception ex)
        {
            Debug.WriteLine($"Live TV setting was not saved: {ex}");
            if (shown.Api.IsCurrentContext(shown.Context))
                App.Services.GetRequiredService<ToastService>().Error(L("web.settings.playback.saveFailed", "Failed to save playback setting"));
        }
    }

    /// <summary>After a save, kept or refused, the server's value is what the controls show.</summary>
    private async Task RefreshLiveTvSettingsAsync()
    {
        if (ActiveSettingsSection == "Playback") await LoadLiveTvSettingsAsync();
        else RenderLiveTvSettings();
    }

    /// <summary>A server before the TV keys asks nothing more: its definitions hold none of them.</summary>
    private static async Task<IReadOnlyList<DeviceSettingDefinition>> OfferedDeviceSettingsAsync(IReadOnlyList<DeviceSettingDefinition> definitions)
    {
        if (!definitions.Any(definition => definition.Key is LiveTvSettings.BufferKey or LiveTvSettings.LogosKey)) return definitions;
        var gate = App.Services.GetService<TvPlaybackGate>();
        return LiveTvSettings.DeviceSettings(definitions, gate == null ? null : await gate.ReadDocumentAsync());
    }
}
