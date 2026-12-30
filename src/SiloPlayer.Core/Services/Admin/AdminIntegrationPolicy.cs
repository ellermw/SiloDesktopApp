using SiloPlayer.Core.Api;

namespace SiloPlayer.Core.Services.Admin;

/// <summary>What the AI Services page shows for its settings read (official #5145).</summary>
public enum AdminAiPageView
{
    /// <summary>The first read has not finished (also while it waits): the skeleton, never a form over unloaded values.</summary>
    Loading,
    /// <summary>The first read failed: the page header, the load error and Retry, no form.</summary>
    LoadFailed,
    /// <summary>The settings loaded; a failed re-read after that keeps the form and its drafts.</summary>
    Form,
}

public sealed record AdminChatGptProviderRow(bool Show, bool InUse, AdminChatGptAccount? ListedAccount);

public static class AdminIntegrationPolicy
{
    /// <summary>
    /// Whether the "ChatGPT plan" provider row is listed on AI Services and which account it names (official #6032).
    /// Readiness and "In use" follow the active account; while the plan does not serve text, the row names the active
    /// account if it still holds its sign-in, else the first signed-in account.
    /// </summary>
    public static AdminChatGptProviderRow ChatGptProviderRow(string authMode, bool chatGptSupported, AdminChatGptStatus? connection)
    {
        var servingText = string.Equals(authMode, "chatgpt", StringComparison.Ordinal);
        AdminChatGptAccount? listed;
        if (servingText)
        {
            listed = connection?.Active is { Authenticated: true } active ? active : null;
        }
        else
        {
            var signedIn = (connection?.Accounts ?? []).Where(account => !account.NeedsLogin).ToArray();
            listed = signedIn.FirstOrDefault(account => account.ClientId == connection?.ActiveClientId) ?? signedIn.FirstOrDefault();
        }
        var show = servingText || (chatGptSupported && listed != null);
        return new(show, servingText, show ? listed : null);
    }
    /// <summary>
    /// Without loaded settings every field would show an empty or built-in value, so the page shows the error instead of a form;
    /// until the first read finishes it shows the skeleton. The provider list counts too (official #5905): without it every saved
    /// provider would read as removed and every feature as needing a model, so a provider list that has never been read holds the
    /// skeleton, and one whose first read failed shows the load error. A failed re-read after a successful one keeps the form.
    /// </summary>
    public static AdminAiPageView AiPageView(AdminIntegrationSettingsState state, bool providersRead = true, bool providersFailed = false)
    {
        var settingsFailed = !state.Loaded && state.Error != null && !state.Loading;
        if (settingsFailed || providersFailed && !providersRead) return AdminAiPageView.LoadFailed;
        return state.Loaded && providersRead ? AdminAiPageView.Form : AdminAiPageView.Loading;
    }

    public static bool IsProviderEndpoint(string? value) => value is { Length: > 0 and <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var url) &&
        url.Scheme is "http" or "https" && url.UserInfo == "" && url.Query == "" && url.Fragment == "";

    public static AdminJellyfinWebStatus ReconcileWebOperation(AdminJellyfinWebStatus observed, AdminJellyfinWebStatus? accepted) =>
        accepted is { OperationRunning: true } && (accepted.OperationId != observed.OperationId || accepted.Operation != observed.Operation ||
            (observed.OperationRunning ? observed.OperationState != "running" : observed.OperationState is not ("succeeded" or "failed"))) ? accepted : observed;

    public static bool CanToggleWeb(AdminJellyfinWebStatus? status, AdminIntegrationSettingsState state) =>
        state.Loaded && !state.Loading && !state.Saving && !state.Conflict && !state.OutcomeUnknown &&
        !state.ManagedByEnvironment.Contains("jellyfin_compat.web_enabled") && status is { ApiEnabled: true, Installed: true, OperationRunning: false };

    public static bool ProviderReady(IEnumerable<AdminAiProvider> providers, string id, string capability, string model) =>
        !string.IsNullOrWhiteSpace(model) && providers.Any(provider => provider.Id == id && provider.Capabilities.Contains(capability));

    public static bool ShowServiceTier(bool dirty, bool chatGpt, bool openAi, IReadOnlyCollection<string>? supported) =>
        dirty || !chatGpt && openAi && supported?.Count > 0;

    public static IEnumerable<string> ServiceTierChoices(IEnumerable<string>? supported, string saved, string draft) =>
        new[] { "" }.Concat((supported ?? []).Append(saved).Append(draft).Where(tier => tier != "default"))
            .Distinct(StringComparer.Ordinal);

    /// <summary>The text model check for Understory's own model: the text settings with its model, reasoning level and service tier in their place, sent as edits.</summary>
    public static (IReadOnlyDictionary<string, string> Values, string[] DirtyKeys) UnderstoryCheck(IReadOnlyDictionary<string, string> textValues, AdminIntegrationSettingsState state)
    {
        string Own(string key) => state.Values.GetValueOrDefault(key, "");
        var values = new Dictionary<string, string>(textValues, StringComparer.Ordinal)
        {
            ["ai.chat_model"] = Own(AdminIntegrationsSettings.UnderstoryModel).Trim(),
            ["ai.reasoning_effort"] = Own(AdminIntegrationsSettings.UnderstoryReasoning),
            ["ai.service_tier"] = Own(AdminIntegrationsSettings.UnderstoryTier),
        };
        return (values, [.. state.DirtyKeys.Where(textValues.ContainsKey).Union(["ai.chat_model", "ai.reasoning_effort", "ai.service_tier"])]);
    }

    public static bool CanReset(AdminRecommendationStatus? status) => status != null && !status.Embeddings.Running && !status.TasteProfiles.Running && !status.Recommendations.Running;
    public static bool CanInstall(AdminJellyfinWebStatus? status, AdminIntegrationSettingsState state) =>
        state.Loaded && !state.Loading && !state.Saving && !state.Conflict && !state.OutcomeUnknown &&
        status is { InstallerReady: true, OperationRunning: false } && !state.DirtyKeys.Any(key => key is "jellyfin_compat.web_version" or "jellyfin_compat.web_install_dir");

    public static bool IsAuthorizationUrl(Uri url) => url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps &&
        url.IdnHost.Equals("auth.openai.com", StringComparison.OrdinalIgnoreCase) && url.IsDefaultPort && url.UserInfo == "" && url.Fragment == "";

    public static bool IsCallbackEndpoint(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var url) &&
        url.Scheme == Uri.UriSchemeHttp && url.IsLoopback && url.UserInfo == "" && url.Fragment == "" && url.Query == "" && url.AbsolutePath == "/auth/callback";

    public static bool IsCallback(string value, string endpoint)
    {
        if (value.Length > 32768 || !IsCallbackEndpoint(endpoint) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url)) return false;
        var expected = new Uri(endpoint);
        if (url.Scheme != expected.Scheme || url.IdnHost != expected.IdnHost || url.Port != expected.Port || url.AbsolutePath != expected.AbsolutePath || url.UserInfo != "" || url.Fragment != "") return false;
        var query = url.Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2)).Where(part => part.Length == 2).ToArray();
        return query.Count(part => part[0] == "state" && part[1] != "") == 1 && query.Any(part => (part[0] == "code" || part[0] == "error") && part[1] != "");
    }

    /// <summary>The numeric AI tuning fields with their limits and the official page message for each (en.json web.admin.settings.ai.page.*Invalid).</summary>
    private static readonly (string Key, int Minimum, int Maximum, string Message)[] TuningChecks =
    [
        ("ai.max_concurrent_jobs", 1, int.MaxValue, "Max concurrent jobs must be a positive whole number."),
        ("subtitle_ai.batch_size", 1, int.MaxValue, "Subtitle batch size must be a positive whole number."),
        ("subtitle_ai.context_neighbors", 0, int.MaxValue, "Subtitle context lines must be zero or a positive whole number."),
        ("subtitle_ai.asr_chunk_seconds", 60, 600, "Transcription chunk length must be between 60 and 600 seconds."),
        ("subtitle_ai.transcribe_quota_jobs", 0, int.MaxValue, "Transcription limit must be zero or a positive whole number."),
    ];

    public static string? ValidateAi(AdminIntegrationSettingsState state, IEnumerable<AdminAiProvider> providers, AdminAiCapabilities? capabilities,
        AdminChatGptStatus? connection, IReadOnlyList<AdminChatGptModel> models, AdminAiCapabilities? understoryCapabilities = null)
    {
        string Value(string key, string fallback = "")
        {
            var value = state.Values.GetValueOrDefault(key, "");
            return value.Length > 0 || state.DirtyKeys.Contains(key) ? value : fallback;
        }
        bool Enabled(string key) => Value(key) == "true";
        var textDirty = state.DirtyKeys.Any(AdminIntegrationsSettings.TextKeys.Contains);
        var textFeatures = Enabled("subtitle_ai.enabled") || Enabled("metadata_ai.enabled");
        var chatGpt = Value("ai.auth_mode", "api_key") == "chatgpt";
        var cleared = !chatGpt && Value("ai.text_provider_id") == "";
        var textRequired = (textDirty && (!cleared || textFeatures)) || state.DirtyKeys.Any(key => (key is "subtitle_ai.enabled" or "metadata_ai.enabled") && Enabled(key));
        if (textRequired)
        {
            var ready = chatGpt ? connection?.Active is { Ready: true } && models.Any(model => model.Id == Value("ai.chat_model", "gpt-6-luna"))
                : ProviderReady(providers, Value("ai.text_provider_id"), "chat", Value("ai.chat_model", "gpt-6-luna"));
            if (!ready) return cleared ? "Turn off text features before removing their provider." : "Choose a connected text provider and available model.";
            if (capabilities != null && capabilities.Model == Value("ai.chat_model", "gpt-6-luna") && Value("ai.reasoning_effort") is { Length: > 0 } reasoning && !capabilities.ReasoningLevels.Contains(reasoning)) return "Choose a reasoning level supported by this model.";
        }
        // Only validate new overrides. Clearing one must also work after losing access to its provider or account.
        var ownModel = Value(AdminIntegrationsSettings.UnderstoryModel).Trim();
        var modelChanged = ownModel != "" && state.DirtyKeys.Contains(AdminIntegrationsSettings.UnderstoryModel);
        var supported = understoryCapabilities?.Model == ownModel ? understoryCapabilities : null;
        var checkReasoning = state.DirtyKeys.Contains(AdminIntegrationsSettings.UnderstoryReasoning) || (modelChanged && supported != null);
        var effort = checkReasoning ? Value(AdminIntegrationsSettings.UnderstoryReasoning) : "";
        var ownTier = state.DirtyKeys.Contains(AdminIntegrationsSettings.UnderstoryTier) ? Value(AdminIntegrationsSettings.UnderstoryTier) : "";
        if (modelChanged || effort != "" || ownTier != "")
        {
            if (ownModel == "") return "Choose an Understory model or reset the edited reasoning level and service tier to Default.";
            var ready = chatGpt ? connection?.Active is { Ready: true } && models.Any(model => model.Id == ownModel)
                : ProviderReady(providers, Value("ai.text_provider_id"), "chat", ownModel);
            if (!ready) return "Choose a connected text provider and an available Understory model.";
            if (effort != "" && supported?.ReasoningLevels.Contains(effort) != true) return "Choose a reasoning level supported by the Understory model.";
            if (ownTier != "" && (chatGpt || !providers.Any(provider => provider.Id == Value("ai.text_provider_id") && provider.Type == "openai") ||
                ownTier is not ("priority" or "ultrafast") || supported?.ServiceTiers.Contains(ownTier) != true)) return "Choose a service tier available for the Understory model.";
        }
        if (Enabled("subtitle_ai.transcribe_enabled") && (state.DirtyKeys.Contains("subtitle_ai.transcribe_enabled") || state.DirtyKeys.Any(AdminIntegrationsSettings.SpeechKeys.Contains)) &&
            !ProviderReady(providers, Value("ai.speech_provider_id"), "speech", Value("ai.asr_model", "whisper-1"))) return "Choose a speech-capable provider and model before enabling transcription.";
        // Only a value this save sends is checked: an untouched field holds what the server has (official #4816). A field that was typed into and
        // erased is still sent, as empty, and is refused here. The messages are the official AI Services page strings.
        foreach (var (key, minimum, maximum, message) in TuningChecks)
        {
            if (!state.DirtyKeys.Contains(key)) continue;
            if (!int.TryParse(Value(key), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) || number < minimum || number > maximum)
                return message;
        }
        // A saved choice may outlive the current model's capabilities or the client's list of choices.
        if (state.DirtyKeys.Contains("metadata_ai.on_view") && Value("metadata_ai.on_view", "off") is not ("off" or "button" or "auto")) return "Choose Off, Button, or Automatic for viewer translation.";
        if (state.DirtyKeys.Contains("ai.auth_mode") && Value("ai.auth_mode", "api_key") is not ("api_key" or "chatgpt")) return "Choose a supported authentication mode.";
        if (state.DirtyKeys.Contains("ai.service_tier") && Value("ai.service_tier") is { Length: > 0 } tier)
        {
            if (tier is not ("priority" or "ultrafast")) return "Choose a supported service tier.";
            if (textRequired && !chatGpt && providers.Any(provider => provider.Id == Value("ai.text_provider_id") && provider.Type == "openai") &&
                capabilities?.Model == Value("ai.chat_model", "gpt-6-luna") && !capabilities.ServiceTiers.Contains(tier)) return "Choose a service tier available for this model.";
        }
        return null;
    }
}
