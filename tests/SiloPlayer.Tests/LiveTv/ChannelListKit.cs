using System.Globalization;
using SiloPlayer.Core.Models.Tv;
using SiloPlayer.Core.Services.LiveTv;
using SiloPlayer.Core.Services.Tv;
using SiloPlayer.Tests.LiveGuide;

namespace SiloPlayer.Tests.LiveTv;

/// <summary>
/// The server's channel lists over a lineup the test makes up (WebUI <c>listServer.test-support.ts</c>): the same filters,
/// search, opening places and cursors as <c>GET /api/v2/tv/on-now</c>. It keeps what each request named.
/// </summary>
internal sealed class ChannelListServer
{
    public sealed record Listed(string Id, string Name, string? Number = null, string? Group = null, bool Favorite = false, string Extra = "");

    public TvHarness H { get; } = new();
    public List<Listed> Channels { get; set; } = [];
    /// <summary>Each collection by its id: its name, and its channels in its own order.</summary>
    public Dictionary<string, (string Name, string[] Channels)> Collections { get; } = [];
    public List<(string Name, int Count)> Groups { get; set; } = [];
    /// <summary>The channels with a program on, until <see cref="ProgramsEnd"/>; the others have nothing scheduled.</summary>
    public Func<string, bool> HasProgram { get; set; } = _ => false;
    public DateTimeOffset ProgramsEnd { get; set; } = TvTestClock.Start.AddMinutes(16);
    /// <summary>Cursors handed out before this was raised are not taken any more.</summary>
    public int Generation { get; set; }
    public TaskCompletionSource? Gate { get; set; }
    public Func<TvRequest, (int Status, string Type)?> Refuses { get; set; } = _ => null;
    public bool Partial { get; set; }

    /// <summary>What each On Now request named besides its page size and artwork.</summary>
    public List<string> Asked { get; } = [];
    public IEnumerable<string> ListsAsked => Asked.Where(query => !query.StartsWith("channel_id"));
    public List<string> Counted { get; } = [];

    public ChannelListServer(int count = 0, Func<int, string?>? group = null)
    {
        Channels = Lineup(count, group);
        H.Respond = RespondAsync;
        H.Snapshot("rev-1");
    }

    public static List<Listed> Lineup(int count, Func<int, string?>? group = null)
        => Enumerable.Range(1, count).Select(n => new Listed($"ch-{n}", $"Channel {n}", n.ToString(CultureInfo.InvariantCulture), group?.Invoke(n - 1))).ToList();

    /// <summary>Every fourth channel in "Harbor", the rest in "Meadow".</summary>
    public static ChannelListServer Grouped(int count) => new(count, at => at % 4 == 0 ? "Harbor" : "Meadow")
    {
        Groups = [("Harbor", (count + 3) / 4), ("Meadow", count - (count + 3) / 4)],
    };

    private static string Named(TvRequest request) => string.Join('&', request.Query
        .Where(pair => pair.Key is not ("limit" or "logo_width" or "upcoming")).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));

    private async Task<HttpResponseMessage> RespondAsync(TvRequest request)
    {
        var path = request.Path["/api/v2/tv/".Length..];
        var revision = TvJson.Text(H.Revision);
        switch (path)
        {
            case "capabilities": return TvHarness.Json("""{"state":"available","allowed":true}""");
            case "collections":
                var collections = Collections.Select(one => $$"""{"id":{{TvJson.Text(one.Key)}},"name":{{TvJson.Text(one.Value.Name)}},"channel_count":{{one.Value.Channels.Length}},"hidden":false}""");
                return TvHarness.Json("{\"items\":[" + string.Join(',', collections) + "],\"lineup_revision\":" + revision + "}");
            case "groups":
                var groups = Groups.Select(one => "{\"name\":" + TvJson.Text(one.Name) + ",\"channel_count\":" + one.Count + "}");
                return TvHarness.Json("{\"items\":[" + string.Join(',', groups) + "],\"page\":{\"has_more\":false},\"lineup_revision\":" + revision + "}");
            case "channels":
                Counted.Add(Named(request));
                return TvHarness.Json(TvJson.Channels(H.Revision, ListOf(request)!.Count));
            case "on-now": break;
            default: return TvHarness.Problem(404, "not_found");
        }
        Asked.Add(Named(request));
        if (Gate is { } gate) await gate.Task;
        if (Refuses(request) is { } refusal) return TvHarness.Problem(refusal.Status, refusal.Type);
        var (items, page, position) = request.Query.TryGetValue("channel_id", out var named)
            ? (Channels.Where(channel => channel.Id == named).ToList(), TvJson.Page(null), """{"offset":0,"total":1}""")
            : PageOf(request);
        if (items == null) return TvHarness.Problem(page == "" ? 404 : 400, page == "" ? "not_found" : page);
        return TvHarness.Json($$"""
            {"items":[{{string.Join(',', items.Select(Item))}}],"page":{{page}},"position":{{position}},
             "lineup_revision":{{revision}},"server_time":"{{TvJson.At(H.Time.GetUtcNow())}}","timezone":"UTC","utc_offsets":[],"search_partial":{{(Partial ? "true" : "false")}}}
            """);
    }

    private string Item(Listed channel)
    {
        var said = "{\"channel\":{\"id\":" + TvJson.Text(channel.Id) + ",\"name\":" + TvJson.Text(channel.Name) + ",\"mode\":\"live\",\"tags\":[],\"listed\":true"
            + ",\"favorite\":" + (channel.Favorite ? "true" : "false")
            + (channel.Number == null ? "" : ",\"number\":" + TvJson.Text(channel.Number))
            + (channel.Group == null ? "" : ",\"group\":" + TvJson.Text(channel.Group)) + channel.Extra + "},";
        return said + (!HasProgram(channel.Id) || H.Time.GetUtcNow() >= ProgramsEnd ? "\"reason\":\"no_program\"}"
            : "\"now\":" + TvJson.Slot("p-" + channel.Id, TvTestClock.Start.AddMinutes(-14), ProgramsEnd, channel: channel.Id) + "}");
    }

    private List<Listed>? ListOf(TvRequest request)
    {
        IEnumerable<Listed> list = Channels;
        if (request.Query.TryGetValue("collection_id", out var collection))
        {
            if (!Collections.TryGetValue(collection, out var held)) return null;
            var byId = Channels.ToDictionary(channel => channel.Id);
            list = held.Channels.Where(byId.ContainsKey).Select(id => byId[id]);
        }
        if (request.Query.ContainsKey("favorites_only")) list = list.Where(channel => channel.Favorite);
        if (request.Query.TryGetValue("group", out var group)) list = list.Where(channel => channel.Group == group);
        if (!request.Query.TryGetValue("q", out var q)) return list.ToList();
        var words = q.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return list.Where(channel => words.All(word => channel.Name.ToLowerInvariant().Contains(word) || channel.Number?.StartsWith(word) == true))
            .OrderBy(channel => words.Length == 1 && channel.Number == words[0] ? 0 : channel.Name.ToLowerInvariant().StartsWith(string.Join(' ', words)) ? 1 : 2).ToList();
    }

    /// <summary>A page, or no items and the problem: "" for not found.</summary>
    private (List<Listed>? Items, string Page, string Position) PageOf(TvRequest request)
    {
        var limit = int.Parse(request.Query["limit"], CultureInfo.InvariantCulture);
        if (ListOf(request) is not { } list) return (null, "", "");
        var (from, to) = (0, limit);
        var places = request.Query.Keys.Count(key => key is "cursor" or "around" or "from_number" or "offset");
        Assert.True(places <= 1, "The server takes one place at a time.");
        if (request.Query.TryGetValue("cursor", out var cursor))
        {
            var parts = cursor.Split(':');
            if (parts[0] != Generation.ToString(CultureInfo.InvariantCulture)) return (null, "invalid_cursor", "");
            var at = int.Parse(parts[2], CultureInfo.InvariantCulture);
            (from, to) = parts[1] == "b" ? (Math.Max(0, at - limit), at) : (at, at + limit);
        }
        else if (request.Query.TryGetValue("around", out var around))
        {
            var index = list.FindIndex(channel => channel.Id == around);
            if (index < 0) return (null, "", "");
            from = Math.Max(0, Math.Min(index - limit / 2, list.Count - limit));
            to = from + limit;
        }
        else if (request.Query.TryGetValue("from_number", out var number))
        {
            Assert.False(request.Query.ContainsKey("q") || request.Query.ContainsKey("collection_id"), "A number is of the lineup alone.");
            var wanted = double.Parse(number.Replace('-', '.'), CultureInfo.InvariantCulture);
            var index = list.FindIndex(channel => !double.TryParse(channel.Number, CultureInfo.InvariantCulture, out var own) || own >= wanted);
            from = index < 0 ? Math.Max(0, list.Count - limit) : index;
            to = from + limit;
        }
        else if (request.Offset > 0) (from, to) = (request.Offset, request.Offset + limit);
        to = Math.Min(to, list.Count);
        return (from >= list.Count ? [] : list[from..to],
            TvJson.Page(to < list.Count ? $"{Generation}:f:{to}" : null),
            $$"""{"offset":{{from}},"total":{{list.Count}}{{(from > 0 ? $",\"previous_cursor\":\"{Generation}:b:{Math.Min(from, list.Count)}\"" : "")}}}""");
    }
}

/// <summary>The channel list over that server, with a panel that keeps where it stands and what has the focus.</summary>
internal sealed class ChannelListKit : IDisposable
{
    public const double Row = 64, Height = 640;

    internal sealed class Panel : IChannelListView
    {
        public ChannelListKit Kit = null!;
        public IReadOnlyList<TvOnNowItem> Rows = [];
        public double Top;
        /// <summary>A channel's id, "list", "search", or "group:" and the entry's key.</summary>
        public string Focus = "";
        /// <summary>Every place the rows were put at.</summary>
        public readonly List<double> Stood = [];

        public bool RowsHaveFocus => Focus == "list" || Focus.StartsWith("ch-") || Focus.StartsWith("u-");
        public bool SearchHasFocus => Focus == "search";
        public void ShowRows(IReadOnlyList<TvOnNowItem> rows, double top)
        {
            // The row that had the focus is gone, and the focus with it.
            if (Focus.StartsWith("ch-") && !rows.Any(row => row.Channel.Id == Focus)) Focus = "";
            Rows = rows;
            ScrollTo(top);
        }
        public void ScrollTo(double top) => Stood.Add(Top = top);
        public void HoldFocus() => Focus = "list";
        public void FocusRow(int index)
        {
            var id = Focus = Rows[index].Channel.Id;
            Kit.Server.H.Post(() => Kit.Model.RowFocused(id));
        }
        public void FocusSearch() => Focus = "search";
        public void FocusGroup(string key) => Focus = "group:" + key;
    }

    public ChannelListServer Server { get; }
    public Panel View { get; } = new();
    public ChannelListModel Model { get; }
    public List<string> Picked { get; } = [];
    public List<(string Channel, DateTimeOffset At)> Guide { get; } = [];
    public bool? ByGroup { get; private set; }

    public ChannelListKit(ChannelListServer server, string current, string? number = null, bool byGroup = false, string? group = null, bool laidOut = true)
    {
        Server = server;
        View.Kit = this;
        Model = new(server.H.Reads, View, new(current)
        {
            InitialNumber = number, ByGroup = byGroup, CurrentGroup = group, CanShowInGuide = true, RememberByGroup = by => ByGroup = by,
        }, server.H.Post);
        Model.Picked += Picked.Add;
        Model.GuideAsked += (channel, at) => Guide.Add((channel, at));
        if (laidOut) Model.ViewMoved(0, Height);
        Model.Start();
        server.H.Pump();
    }

    public string[] Asked => [.. Server.ListsAsked];
    public string[] Ids => [.. View.Rows.Select(row => row.Channel.Id)];
    /// <summary>The place that puts row <paramref name="index"/> in the middle of the list.</summary>
    public static double Centred(int index) => index * Row - (Height - Row) / 2;

    public void Scroll(double top)
    {
        View.Top = top;
        Model.ViewMoved(top, Height);
        Server.H.Pump();
    }

    public void Press(ChannelListKey key)
    {
        Assert.True(Model.PressInRows(key));
        Server.H.Pump();
    }

    public void Type(string text)
    {
        foreach (var one in text) Assert.True(Model.TypeInRows(one.ToString()));
        Server.H.Pump();
    }

    /// <summary>Types in the search box and waits out the pause.</summary>
    public void Search(string text)
    {
        View.Focus = "search";
        Model.SetSearch(text);
        Server.H.Advance(0.3);
    }

    /// <summary>For what takes time and other threads: the retries of a read that fails.</summary>
    public async Task Through(Func<bool> condition)
    {
        for (var step = 0; step < 100; step++)
        {
            Server.H.Advance(0.5);
            if (condition()) return;
            await Task.Delay(5);
        }
        Assert.Fail("What was waited for did not come.");
    }

    public void Dispose()
    {
        Model.Dispose();
        Server.H.Dispose();
    }
}
