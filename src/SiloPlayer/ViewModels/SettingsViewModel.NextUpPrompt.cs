using CommunityToolkit.Mvvm.ComponentModel;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Helpers;

namespace SiloPlayer.ViewModels;

public partial class SettingsViewModel
{
    public sealed record PromptChoice(SettingsRequestContext Owner, bool SupportsOff, bool Enabled, int Seconds,
        IReadOnlySet<string> Overrides);
    private int _promptRead;
    [ObservableProperty] private PromptChoice? _nextUpPrompt;

    private void ApplyNextUpPrompt(int read, SettingsRequestContext owner, bool supportsOff, ContractEffectiveSettingsResponse response)
    {
        if (read != _promptRead || !_settingsApi.IsCurrentSettingsContext(owner) ||
            NextUpPromptTiming.Enabled(response, supportsOff) is not bool enabled) return;
        NextUpPrompt = new(owner, supportsOff, enabled, NextUpPromptTiming.Read(response),
            response.Settings.Where(NextUpPromptTiming.OverridesDevice).Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal));
    }

    public async Task SaveNextUpPromptAsync(string choice)
    {
        if (NextUpPrompt is not { } selected || !_settingsApi.IsCurrentSettingsContext(selected.Owner)) return;
        var read = ++_promptRead;
        NextUpPrompt = null;
        bool Current() => read == _promptRead && _settingsApi.IsCurrentSettingsContext(selected.Owner);
        try
        {
            await _settingsApi.SaveNextUpChoiceAsync(selected.Owner, selected.SupportsOff, choice, selected.Overrides);
            if (Current()) ShowStatus("Setting saved");
        }
        catch (Exception ex)
        {
            if (Current()) ShowError($"Could not save Show Next Up: {ex.DisplayMessage()}");
        }
        if (!Current()) return;
        try
        {
            // Resolve the actual value even after a partially successful two-key change.
            var response = await _settingsApi.GetContractEffectiveSettingsAsync(selected.Owner.Request,
                NextUpPromptTiming.Keys(selected.SupportsOff));
            ApplyNextUpPrompt(read, selected.Owner, selected.SupportsOff, response);
        }
        catch (Exception ex)
        {
            if (Current()) ShowError($"Could not reload Show Next Up: {ex.DisplayMessage()}");
        }
    }
}
