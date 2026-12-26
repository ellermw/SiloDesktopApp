using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Tv;

namespace SiloPlayer.Core.Services.Tv;

// The pages of the player's channel list (WebUI hooks/queries/tvListWindow.ts).
public sealed partial class TvReadCoordinator
{
    /// <summary>A row of the player's list draws a logo and no other picture.</summary>
    private static readonly TvArtworkWidths ListArtwork = new(Logo: 300);

    /// <summary>
    /// One page of a channel list, with what each channel shows now. It is kept nowhere: the pages that follow it are read by
    /// its cursors, which are good for minutes and for its own lineup, so a list is opened again rather than reloaded. For the
    /// same reason a page of an older lineup is not read again here; the change itself has the list opened again.
    /// <list type="bullet">
    /// <item>A list that does not hold the channel it was to open around opens at its start.</item>
    /// <item>A place past the end of a list that got shorter opens its last page.</item>
    /// </list>
    /// </summary>
    internal async Task<TvOnNowPage> ReadListPageAsync(TvListFilter filter, TvPageAt at, int limit, CancellationToken ct)
    {
        for (var failures = 0; ; failures++)
        {
            try
            {
                var viewer = Current();
                var ticket = viewer.Lineup.TakeTicket();
                TvOnNowPage page;
                try { page = await Page(at).ConfigureAwait(false); }
                catch (Exception error) when (at.IsAround && TvProblems.IsNotFound(error)) { page = await Page(TvPageAt.Start).ConfigureAwait(false); }
                if (at.IsOffset && page.Items.Count == 0 && page.Position?.PreviousCursor is { Length: > 0 } last)
                    page = await Page(TvPageAt.Cursor(last)).ConfigureAwait(false);
                EnsureCurrent(viewer);
                if (page.LineupRevision is { Length: > 0 } revision && viewer.Lineup.Judge(ticket, revision) == TvRevisionVerdict.Newer)
                    _ = ReloadAllAsync(viewer);
                return page;
            }
            catch (Exception error) when (failures < 2 && !ct.IsCancellationRequested && TvProblems.IsTransient(error))
            {
                await Task.Delay(TvRead<TvOnNowPage>.RetryDelay(error, failures), Time, ct).ConfigureAwait(false);
            }
        }

        async Task<TvOnNowPage> Page(TvPageAt place)
        {
            var page = await NoteFailures(() => _api.GetOnNowAsync(filter, limit, place, ListArtwork, ct)).ConfigureAwait(false);
            // A page read with a cursor is for the first page's instant.
            if (!place.IsCursor) Clock.Note(Clock.Measure(page.ServerTime));
            return page;
        }
    }
}
