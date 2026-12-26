using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;
using SiloPlayer.Core.Services;
using SiloPlayer.Core.Services.Admin;
using SiloPlayer.Views.Admin.Tv;
using static SiloPlayer.Views.Admin.AdminUserResourceUi;

namespace SiloPlayer.Views.Admin;

/// <summary>
/// Live on the access group pages (official 8050e7785): the group's allowances card between Downloads and Requests, and what each group card
/// says the group gives of Live. Nothing is drawn on a server without the Live administration routes.
/// </summary>
public sealed partial class AdminAccessGroupsPage
{
    private readonly AdminTvAccessGate? _liveGate = App.Services.GetService<AdminTvAccessGate>();
    private readonly AdminTvAccessApi? _liveApi = App.Services.GetService<AdminTvAccessApi>();
    private AdminTvAllowancesCard? _liveCard;
    private AdminTvAccessSettings? _liveSettings;
    private readonly Dictionary<string, string> _liveFacts = new(StringComparer.Ordinal);

    private bool LiveSupported => _liveApi != null && _liveGate?.Supported == true;
    private bool LiveDirty => _liveCard?.Model.Dirty == true;

    private Task ProbeLiveAsync() => _liveGate?.ProbeAsync() ?? Task.CompletedTask;

    /// <summary>The card of the group being edited, placed again in each tree the editor builds.</summary>
    private UIElement? LiveAccessCard(string groupId)
    {
        if (!LiveSupported) return null;
        if (_liveCard == null || _liveCard.Model.Subject.Id != groupId)
        {
            RetireLiveCard();
            _liveCard = new(_liveApi!, App.Services.GetRequiredService<AdminMonitorAuthority>(), AdminTvAccessSubjectRef.Group(groupId));
            _liveCard.Changed += UpdateActions;
        }
        Detach(_liveCard.Root);
        // A stream limit of the group, where the server has one: with none allowed, channels from tuners and playlists stay hidden.
        var streams = _draft?["conditional_live_streams"] is JsonValue typed && typed.TryGetValue<int>(out var drafted) ? drafted
            : _editor?.Value.Member("conditional_live_streams") is { ValueKind: JsonValueKind.Number } stored && stored.TryGetInt32(out var saved) ? saved : (int?)null;
        _liveCard.SetNoLiveStreams(streams == 0);
        _liveCard.Show();
        return _liveCard.Root;
    }

    private void RetireLiveCard()
    {
        if (_liveCard == null) return;
        Detach(_liveCard.Root);
        _liveCard.Dispose();
        _liveCard = null;
    }

    /// <summary>Whether Live is on, and open to everyone or restricted. A failed read leaves the cards without the fact.</summary>
    private async Task ReadLiveSettingsAsync()
    {
        _liveSettings = null;
        _liveFacts.Clear();
        if (!LiveSupported) return;
        _liveSettings = await Session.ReadAsync("live-settings", async owner =>
        {
            try { return await _liveApi!.SettingsAsync(owner); }
            catch (Exception error) when (error is not OperationCanceledException) { return null; }
        });
    }

    /// <summary>
    /// The Live fact of one group card. Its place is taken at once, so that its words arriving move nothing. It is last among the facts:
    /// while the group's own request limit, drawn before it, is still being read (<paramref name="follows"/>) it stays unseen, so that
    /// nothing on screen is pushed along. Open access needs no read of its own.
    /// </summary>
    private void AddLiveFact(Panel facts, string id, bool follows, IDictionary<string, Border> pending)
    {
        if (_liveSettings is not { Enabled: true } live) return;
        var known = live.AccessMode == "everyone" ? AdminTvAccessText.GroupFact(null) : _liveFacts.GetValueOrDefault(id);
        var chip = Id(Chip(known ?? AdminTvAccessText.GroupFact(null)), "GroupCardLive_" + id);
        if (known == null || follows)
        {
            chip.Opacity = 0;
            AutomationProperties.SetAccessibilityView(chip.Child, AccessibilityView.Raw);
            if (known != null || live.AccessMode == "restricted") pending[id] = chip;
        }
        facts.Children.Add(chip);
    }

    /// <summary>With the Live fact a card can take a second row of facts: the cards of a row then share its height, as in the web's grid.</summary>
    private void StretchForLive(Button card)
    {
        if (_liveSettings is not { Enabled: true }) return;
        card.VerticalAlignment = VerticalAlignment.Stretch;
        card.VerticalContentAlignment = VerticalAlignment.Top;
    }

    private async Task<string?> ReadLiveFactAsync(string id) => await Session.ReadAsync("card-live-" + id, async owner =>
    {
        if (_liveSettings?.AccessMode == "everyone") return AdminTvAccessText.GroupFact(null);
        try
        {
            var read = await _liveApi!.AccessAsync(owner, AdminTvAccessSubjectRef.Group(id));
            var allowances = read.Value.Allowances ?? [];
            return AdminTvAccessText.GroupFact(allowances.Any(item => item.Target.Kind == "all") ? null : allowances.Count);
        }
        catch (Exception error) when (error is not OperationCanceledException) { return (string?)null; }
    });

    private void ShowLiveFact(string id, Border chip, string fact)
    {
        _liveFacts[id] = fact;
        var text = (TextBlock)chip.Child;
        text.Text = fact;
        AutomationProperties.SetAccessibilityView(text, AccessibilityView.Content);
        chip.Opacity = 1;
    }
}
