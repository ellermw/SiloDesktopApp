using System.Text.Json.Nodes;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Admin;

namespace SiloPlayer.Core.Services.Admin;

public enum AdminTvSaveStep { Create, Details, Rule, Collections, Logo, ScreenLogo }

/// <summary>What one press of Save writes.</summary>
public sealed record AdminTvSavePlan
{
    /// <summary>A new channel, with its rule and its collections when it has them: stored together or not at all. Without it an existing channel is edited.</summary>
    public JsonObject? Create { get; init; }
    /// <summary>What changed of an existing channel's details.</summary>
    public JsonObject? Patch { get; init; }
    /// <summary>The rule to store, when what an existing channel plays changed.</summary>
    public JsonObject? Rule { get; init; }
    /// <summary>Only the memberships changed here, each guarded by the affected collection's validator.</summary>
    public AdminTvSetChange? Collections { get; init; }
    public AdminTvLogoDraft Logo { get; init; } = AdminTvLogoDraft.Keep;
    public AdminTvLogoDraft ScreenLogo { get; init; } = AdminTvLogoDraft.Keep;
}

/// <summary>A save that stopped at <see cref="Step"/>; the writes before it landed. The reason is the inner exception.</summary>
/// <param name="unread">
/// The image was removed and only the read for the channel's next validator failed: nothing is unsaved, but the channel has to be read again before its
/// next write.
/// </param>
public sealed class AdminTvSaveException(AdminTvSaveStep step, Exception cause, bool unread = false) : Exception("The channel's save stopped.", cause)
{
    public AdminTvSaveStep Step { get; } = step;
    public bool Unread { get; } = unread;
}

/// <summary>
/// One save of a channel's page (WebUI <c>channelSave.ts</c>). A new channel is created in one request; an existing one has a write for each part, each
/// under the validator the write before it answered. Each one that lands is reported, so that the page always holds the channel as the server last
/// answered it: when a later write is refused, what was saved before it stays saved and only the rest is still unsaved.
/// </summary>
public static class AdminTvChannelSave
{
    /// <param name="start">The channel to edit, or null with a plan that creates one.</param>
    /// <param name="landed">
    /// Called after each write the server took, with the channel as it then stands and what the writes so far found about its schedule, each once: a
    /// write refused later does not take that back.
    /// </param>
    public static async Task<AdminTvHeldChannel> RunAsync(AdminTvChannelPageApi api, MonitorAuthorityLease lease, AdminTvHeldChannel? start, AdminTvSavePlan plan,
        Action<AdminTvHeldChannel, AdminTvSaveStep, IReadOnlyList<string>> landed, CancellationToken ct = default)
    {
        var current = start;
        var warnings = new List<string>();

        void Land(AdminTvHeldChannel channel, AdminTvSaveStep step)
        {
            current = channel;
            landed(channel, step, [.. warnings]);
        }
        void Written(AdminTvWrittenChannel written, AdminTvSaveStep step)
        {
            foreach (var warning in written.Warnings) if (!warnings.Contains(warning)) warnings.Add(warning);
            Land(written.Channel, step);
        }
        static async Task Run(AdminTvSaveStep step, Func<Task> write)
        {
            try { await write(); }
            catch (Exception cause) when (cause is not AdminTvSaveException) { throw new AdminTvSaveException(step, cause); }
        }

        if (plan.Create is { } create) await Run(AdminTvSaveStep.Create, async () => Written(await api.CreateAsync(lease, create, ct), AdminTvSaveStep.Create));
        if (current == null) throw new ArgumentException("A save needs a channel to edit or one to create.", nameof(plan));

        // Turning a channel on builds its schedule at once. A copy must have the new rule first, and stay off if the server refuses it.
        var ruleFirst = plan.Patch?["enabled"] is JsonValue enabled && enabled.GetValue<bool>();
        Task WriteRule(JsonObject rule) => Run(AdminTvSaveStep.Rule, async () => Written(await api.PutRuleAsync(lease, current!, rule, ct), AdminTvSaveStep.Rule));
        if (plan.Rule is { } first && ruleFirst) await WriteRule(first);
        if (plan.Patch is { Count: > 0 } patch)
            await Run(AdminTvSaveStep.Details, async () => Written(await api.UpdateAsync(lease, current!, patch, ct), AdminTvSaveStep.Details));
        if (plan.Rule is { } then && !ruleFirst) await WriteRule(then);

        if (plan.Collections is { IsEmpty: false } change)
            await Run(AdminTvSaveStep.Collections, async () =>
            {
                var before = current!;
                var ids = new List<string>(before.Value.CollectionIds ?? []);
                void Confirm(IReadOnlyList<string> saved) =>
                    Land(before with { Value = before.Value with { CollectionIds = saved } }, AdminTvSaveStep.Collections);

                foreach (var id in change.Remove.Concat(change.Add))
                {
                    var add = change.Add.Contains(id);
                    await api.SetMembershipAsync(lease, before.Value, id, add, ct);
                    if (!add) ids.Remove(id);
                    else if (!ids.Contains(id)) ids.Add(id);
                    // A later failure must not leave this edit pending for the next save.
                    Confirm([.. ids]);
                }

                // Refresh unrelated memberships only. Never advance the channel validator on a collection write.
                IReadOnlyList<string> latest;
                try { latest = (await api.ReadAsync(lease, before.Value.Id, ct)).Value.CollectionIds ?? []; }
                catch (Exception) when (lease.IsCurrent && !ct.IsCancellationRequested) { return; }
                if (!ids.SequenceEqual(latest)) Confirm(latest);
            });

        await WriteImage(plan.Logo, AdminTvChannelImage.Logo, AdminTvSaveStep.Logo);
        await WriteImage(plan.ScreenLogo, AdminTvChannelImage.OnScreenLogo, AdminTvSaveStep.ScreenLogo);
        return current;

        Task WriteImage(AdminTvLogoDraft draft, AdminTvChannelImage which, AdminTvSaveStep step) => !draft.IsStaged ? Task.CompletedTask : Run(step, async () =>
        {
            var before = current!;
            if (draft.File is { } file)
            {
                Land(await api.PutImageAsync(lease, before, which, file, ct), step);
                return;
            }
            await api.DeleteImageAsync(lease, before, which, ct);
            var without = before with
            {
                Value = which == AdminTvChannelImage.Logo ? before.Value with { LogoUrl = null } : before.Value with { OnScreenLogoUrl = null },
            };
            try
            {
                var latest = await api.ReadAsync(lease, before.Value.Id, ct);
                // An on-screen image another administrator changed meanwhile is not this save's to replace: under the old validator its write is refused.
                var imageMoved = which == AdminTvChannelImage.Logo && plan.ScreenLogo.IsStaged
                    && !AdminTvLogoDraft.SameArtwork(before.Value.OnScreenLogoUrl, latest.Value.OnScreenLogoUrl);
                Land(imageMoved ? without : latest, step);
            }
            catch (Exception cause)
            {
                Land(without, step);
                throw new AdminTvSaveException(step, cause, unread: true);
            }
        });
    }
}
