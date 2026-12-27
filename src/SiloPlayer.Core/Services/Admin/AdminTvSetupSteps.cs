using SiloPlayer.Core.Models.Admin;
using Text = SiloPlayer.Core.Services.Admin.AdminTvSourcesText;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvSetupAction { None, AddSource, AddGuide, OpenSource, OpenSettings }

/// <summary>One step before live channels play. A step that is done has only its title; what is left says how.</summary>
/// <param name="Number">Its place among all steps, from 1.</param>
/// <param name="Label">The words of its button or link; null without an action.</param>
public sealed record AdminTvSetupStep(int Number, bool Done, string Title, string Body, AdminTvSetupAction Action, string? Label = null, string? SourceId = null);

/// <summary>
/// What is left to do before live channels play, on a server that has none playing yet (WebUI <c>LiveSetupSteps</c>).
/// </summary>
public static class AdminTvSetupSteps
{
    /// <summary>
    /// The four steps, or null once a source, one of its channels and the feature are all on. A guide is worth having and not needed, so a missing
    /// one alone does not keep the list up.
    /// </summary>
    public static IReadOnlyList<AdminTvSetupStep>? For(AdminTvSourcesSettings settings, IReadOnlyList<AdminTvSourceRecord> sources, IReadOnlyList<AdminTvGuideSourceRecord> guides)
    {
        var running = sources.Where(source => source.Enabled).ToArray();
        // Channels chosen of a source that is off play for no one while another is on.
        var chosen = (running.Length > 0 ? running : sources).Any(source => source.EnabledCount > 0);
        var on = settings.IsLiveOn && running.Length > 0;
        if (chosen && on) return null;
        // One that has channels to choose from, before one that is empty.
        var unchosen = sources.Where(source => source.EnabledCount == 0).ToArray();
        var toChoose = unchosen.FirstOrDefault(source => source.Enabled && source.ChannelCount > 0) ?? unchosen.FirstOrDefault() ?? sources.FirstOrDefault();
        var toEnable = sources.FirstOrDefault(source => !source.Enabled && source.EnabledCount > 0);

        static AdminTvSetupStep Step(int number, string key, bool done, AdminTvSetupAction action, string? label, string? source = null) =>
            new(number, done, Text.T("live.steps." + key + ".title"), Text.T("live.steps." + key + ".body", ("label", Text.Label)), action, label, source);
        static AdminTvSetupStep Open(int number, string key, bool done, AdminTvSourceRecord? source) => source == null
            ? Step(number, key, done, AdminTvSetupAction.None, null)
            : Step(number, key, done, AdminTvSetupAction.OpenSource, Text.T("live.steps.choose.open", ("name", source.Name)), source.Id);
        return
        [
            Step(1, "connect", sources.Count > 0, AdminTvSetupAction.AddSource, Text.T("live.sources.add")),
            Open(2, "choose", chosen, toChoose),
            sources.Count > 0 ? Step(3, "guide", guides.Count > 0, AdminTvSetupAction.AddGuide, Text.T("live.sources.addGuide")) : Step(3, "guide", guides.Count > 0, AdminTvSetupAction.None, null),
            settings.IsLiveOn ? Open(4, "on", on, toEnable ?? toChoose) : Step(4, "on", on, AdminTvSetupAction.OpenSettings, Text.T("live.steps.on.settings")),
        ];
    }
}
