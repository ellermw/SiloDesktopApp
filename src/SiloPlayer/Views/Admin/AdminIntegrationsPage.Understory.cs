using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Services;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Understory's own text model, asked at the shared text provider (official UnderstoryModel.tsx). Left empty, recaps and answers use the text model with
/// its reasoning level and service tier, so the other two rows and the test show only once a model is set.
/// </summary>
public sealed partial class AdminIntegrationsPage
{
    private Expander? _understoryModel;
    private AdminSettingsRow? _understoryModelRow, _understoryReasoningRow, _understoryTierRow;
    private Button? _understoryTest;
    private AdminAiCapabilities? _understoryCapabilities;
    private AdminAiCapabilities? CurrentUnderstoryCapabilities =>
        _understoryCapabilities?.Model == Value(AdminIntegrationsSettings.UnderstoryModel) ? _understoryCapabilities : null;
    private bool _understoryOpened, _understoryTesting;

    private Expander BuildUnderstoryModel()
    {
        AdminSettingsRow Row(string key, string label, string description, FrameworkElement editor, bool nameEditor = true)
        {
            var row = new AdminSettingsRow(label, description, editor, nameEditor: nameEditor) { WideAt = nameEditor ? 520 : 720 };
            _environmentNotes[key] = row.EnvironmentNote;
            return row;
        }
        const string reasoning = AdminIntegrationsSettings.UnderstoryReasoning, tier = AdminIntegrationsSettings.UnderstoryTier, model = AdminIntegrationsSettings.UnderstoryModel;
        var label = AdminText.T("web.admin.settings.ai.model.label");
        _understoryModelRow = Row(model, label, AdminText.T("web.admin.settings.ai.companionModel.description"), ModelInputs(model, label), nameEditor: false);
        _understoryReasoningRow = Row(reasoning, "Reasoning level", "", SelectControl(reasoning, "Reasoning level", []));
        _understoryTierRow = Row(tier, "Service tier", ServiceTierDescription, SelectControl(tier, "Service tier", []));
        AutomationProperties.SetAutomationId(_understoryTierRow, "AdminIntegrationUnderstoryTierRow");
        _understoryTest = AdminSettingsUi.Action(AdminText.T("web.admin.settings.ai.companionModel.test"), "AdminIntegrationUnderstoryTest", secondary: true);
        _understoryTest.HorizontalAlignment = HorizontalAlignment.Right; _understoryTest.Margin = new(0, 14, 0, 14);
        _understoryTest.Click += (_, _) => _interactionTask = InvokeInteractionAsync(TestUnderstoryModelAsync);
        _understoryOpened = _understoryTesting = false;
        _understoryModel = new Expander
        {
            Header = AdminText.T("web.admin.settings.ai.companionModel.title"),
            Margin = new Thickness(0, 14, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Children = { _understoryModelRow, _understoryReasoningRow, _understoryTierRow, _understoryTest } },
        };
        AutomationProperties.SetAutomationId(_understoryModel, "AdminIntegrationUnderstoryModel");
        return _understoryModel;
    }

    /// <summary>What Understory's own model takes; null without one, or when the read failed (its rows then keep what is stored).</summary>
    private async Task<AdminAiCapabilities?> ReadUnderstoryCapabilitiesAsync(MonitorAuthorityLease lease)
    {
        var model = Value(AdminIntegrationsSettings.UnderstoryModel);
        if (model == "" || _controller?.State is not { } state || !AdminIntegrationsSettings.UnderstoryShown(state.PersistedValues)) return null;
        try { return await _api.GetCapabilitiesAsync(lease, model); }
        catch (Exception) { return null; }
    }

    /// <summary>Staged edits stay in view when the model is cleared, so Save never writes one unseen.</summary>
    private bool UnderstoryRowsShown(AdminIntegrationSettingsState state) => Value(AdminIntegrationsSettings.UnderstoryModel) != ""
        || state.DirtyKeys.Contains(AdminIntegrationsSettings.UnderstoryReasoning) || state.DirtyKeys.Contains(AdminIntegrationsSettings.UnderstoryTier);

    private string SharedModelLabel => AdminText.T("web.admin.settings.ai.companionModel.shared", new { model = Value("ai.chat_model") });

    /// <summary>With the ChatGPT plan the model is one of the account's; a stored one the account no longer has stays shown but cannot be chosen.</summary>
    private void SetUnderstoryPlanChoices(ComboBox combo)
    {
        var model = Value(AdminIntegrationsSettings.UnderstoryModel);
        var unavailable = model != "" && _accountModels.All(candidate => candidate.Id != model);
        SetChoices(combo, _accountModels.Select(candidate => (candidate.Id, candidate.Name == "" ? candidate.Id : candidate.Name))
            .Prepend(("", SharedModelLabel)).Concat(unavailable ? [(model, model)] : []));
        foreach (var item in combo.Items.OfType<ComboBoxItem>()) item.IsEnabled = !unavailable || item.Tag?.ToString() != model;
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag?.ToString() == model);
    }

    private void RenderUnderstoryModel(AdminIntegrationSettingsState state)
    {
        if (_understoryModel == null || _understoryModelRow == null || _understoryReasoningRow == null || _understoryTierRow == null || _understoryTest == null) return;
        var shown = state.Loaded && AdminIntegrationsSettings.UnderstoryShown(state.PersistedValues) ? Visibility.Visible : Visibility.Collapsed;
        _understoryModel.Visibility = shown;
        if (_fields.GetValueOrDefault(AdminIntegrationsSettings.Understory)?.Parent is FrameworkElement toggle) toggle.Visibility = shown;
        ShowTextModelDescription();
        if (shown == Visibility.Collapsed) return;

        var chatGpt = Value("ai.auth_mode") == "chatgpt";
        var model = Value(AdminIntegrationsSettings.UnderstoryModel);
        bool Dirty(string key) => state.DirtyKeys.Contains(key);
        if (_fields.GetValueOrDefault(AdminIntegrationsSettings.UnderstoryModel) is TextBox input && _modelPickers.TryGetValue(AdminIntegrationsSettings.UnderstoryModel, out var picker))
        {
            input.PlaceholderText = SharedModelLabel;
            input.Visibility = chatGpt ? Visibility.Collapsed : Visibility.Visible;
            picker.Width = chatGpt ? 280 : 160;
        }
        var rows = UnderstoryRowsShown(state);
        var openAi = _providers.Any(provider => provider.Id == Value("ai.text_provider_id") && provider.Type == "openai" && provider.Capabilities.Contains("chat"));
        _understoryReasoningRow.Visibility = _understoryTest.Visibility = rows ? Visibility.Visible : Visibility.Collapsed;
        _understoryTierRow.Visibility = rows && AdminIntegrationPolicy.ShowServiceTier(Dirty(AdminIntegrationsSettings.UnderstoryTier), chatGpt, openAi, CurrentUnderstoryCapabilities?.ServiceTiers)
            ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (key, row) in new[] { (AdminIntegrationsSettings.UnderstoryModel, _understoryModelRow), (AdminIntegrationsSettings.UnderstoryReasoning, _understoryReasoningRow), (AdminIntegrationsSettings.UnderstoryTier, _understoryTierRow) })
            row.State(Dirty(key), state.RestartKeys.Has(key));
        var provider = _providers.Any(candidate => candidate.Id == Value("ai.text_provider_id") && candidate.Capabilities.Contains("chat"));
        _understoryTest.IsEnabled = Ready && model != "" && (chatGpt || provider);
        _understoryTest.Content = AdminText.T(_understoryTesting ? "web.admin.settings.ai.companionModel.testing" : "web.admin.settings.ai.companionModel.test");
        if (!_understoryOpened) { _understoryOpened = true; _understoryModel.IsExpanded = model != ""; }
        if (AdminIntegrationsSettings.UnderstoryModelKeys.Any(Dirty)) _understoryModel.IsExpanded = true;
    }

    /// <summary>The text model's check, asked with Understory's model in its place.</summary>
    private Task TestUnderstoryModelAsync() => RunCommandAsync(async lease =>
    {
        var state = _controller!.State;
        var (values, dirty) = AdminIntegrationPolicy.UnderstoryCheck(AdminIntegrationsSettings.TextKeys.ToDictionary(key => key, key => Value(key)), state);
        var toasts = App.Services.GetService<ToastService>();
        _understoryTesting = true; Render(state);
        try
        {
            var result = await _api.CheckModelAsync(lease, "ai_chat", values, dirty);
            if (!_active || !lease.IsCurrent) return;
            if (result.Success) toasts?.Success(result.Message); else toasts?.Error(result.Message);
        }
        catch (Exception error) when (error is not (OperationCanceledException or AdminIntegrationsOutcomeUnknownException))
        {
            if (_active && lease.IsCurrent) toasts?.Error(AdminText.T("web.admin.settings.ai.page.textCheckFailed"));
        }
        finally { _understoryTesting = false; }
    });
}
