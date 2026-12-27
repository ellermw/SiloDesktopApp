using System.Net;
using System.Text.Json;
using SiloPlayer.Core.Api;
using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

/// <summary>The rules of the player's marker draft (official useMarkerEditor.ts) and what a save sends and changes.</summary>
public sealed class PlayerMarkerEditorTests
{
    private const long File = 48213;

    private static PlayerMarkerEditor Open(MarkerSpan? intro = null, MarkerSpan? credits = null, double duration = 1500)
    {
        var editor = new PlayerMarkerEditor();
        editor.Begin(File, duration, kind => kind switch { "intro" => intro, "credits" => credits, _ => null });
        return editor;
    }

    [Fact]
    public void OpensOnTheFirstMarkerThatIsSet()
    {
        Assert.Equal("intro", Open().ActiveKind);
        var editor = Open(credits: new(1400, 1490));
        Assert.Equal("credits", editor.ActiveKind);
        Assert.True(editor.Editing);
        Assert.False(editor.Dirty);
        Assert.Null(editor["intro"]);
        Assert.Equal(new MarkerSpan(1400, 1490), editor["credits"]);
    }

    [Theory]
    [InlineData(true, 100, 100, 160)]
    [InlineData(false, 100, 40, 100)]
    [InlineData(true, 1480, 1480, 1500)]
    [InlineData(false, 20, 0, 20)]
    [InlineData(true, 9000, 1499.5, 1500)]
    [InlineData(true, 1500, 1499.5, 1500)]
    [InlineData(false, 0, 0, 0.5)]
    public void ANewMarkerSpansAMinuteInsideTheFile(bool start, double at, double from, double to)
    {
        var editor = Open();
        editor.Select("recap");
        editor.SetEdge("recap", start, at);
        Assert.Equal(new MarkerSpan(from, to), editor["recap"]);
        Assert.Equal("recap", editor.ActiveKind);
    }

    [Theory]
    [InlineData(true, 30, 30, 90)]
    [InlineData(true, 200, 89.5, 90)]
    [InlineData(true, -5, 0, 90)]
    [InlineData(false, 70, 10, 70)]
    [InlineData(false, 2, 10, 10.5)]
    [InlineData(false, 9000, 10, 1500)]
    public void TheEndsNeverMeetOrLeaveTheFile(bool start, double at, double from, double to)
    {
        var editor = Open(new(10, 90));
        editor.SetEdge("intro", start, at);
        Assert.Equal(new MarkerSpan(from, to), editor["intro"]);
        Assert.True(editor.Dirty);
    }

    [Theory]
    [InlineData(true, 1300, 1300, 1500)]
    [InlineData(true, 1500, 1499.5, 1500)]
    [InlineData(false, 1500, 1499.5, 1500)]
    public void EditingAStoredRangeBeyondTheFileKeepsAPositiveGap(bool start, double at, double from, double to)
    {
        var editor = Open(new(1600, 1700));
        editor.SetEdge("intro", start, at);
        Assert.Equal(new MarkerSpan(from, to), editor.BeginSave()!.Ranges["intro"]);
    }

    [Fact]
    public void ASaveRechecksTheDurationWithoutDiscardingAnInvalidDraft()
    {
        var editor = Open();
        editor.SetEdge("intro", true, 100);
        editor.Duration = 50;
        Assert.Null(editor.BeginSave());
        Assert.True(editor.Editing && editor.Dirty && !editor.Saving);
        editor.SetEdge("intro", false, 50);
        Assert.Equal(new MarkerSpan(49.5, 50), editor.BeginSave()!.Ranges["intro"]);
    }

    [Fact]
    public void AMovedHandleSelectsItsKindAndUnknownInputChangesNothing()
    {
        var editor = Open(new(10, 90), new(1400, 1490));
        editor.SetEdge("credits", true, 1390);
        Assert.Equal("credits", editor.ActiveKind);
        editor.SetEdge("bonus", true, 5);
        editor.SetEdge("credits", true, double.NaN);
        editor.Select("bonus");
        Assert.Equal("credits", editor.ActiveKind);
        Assert.Equal(new MarkerSpan(1390, 1490), editor["credits"]);
    }

    [Fact]
    public void ResetGivesBackWhatTheEditorOpenedWith()
    {
        var editor = Open(new(10, 90));
        editor.SetEdge("intro", true, 20);
        editor.SetEdge("recap", true, 200);
        editor.Clear("credits");
        Assert.True(editor.IsKindDirty("intro"));
        Assert.False(editor.IsKindDirty("credits"));
        editor.Reset("intro");
        Assert.Equal(new MarkerSpan(10, 90), editor["intro"]);
        Assert.False(editor.IsKindDirty("intro"));
        Assert.True(editor.Dirty);
        editor.ResetAll();
        Assert.Null(editor["recap"]);
        Assert.False(editor.Dirty);
    }

    [Fact]
    public async Task ASaveSendsTheChangedKindsAloneToTheFileOfTheDraft()
    {
        var editor = Open(new(10, 90), new(1400, 1490));
        editor.SetEdge("intro", false, 95.25);
        editor.Clear("credits");
        var save = editor.BeginSave()!;
        Assert.True(editor.Saving);
        Assert.Null(editor.BeginSave());

        using var wire = new Wire();
        using var http = new HttpClient(wire);
        var client = new SiloApiClient(http);
        client.SetBaseUrl("https://example.test");
        client.SetAccessToken("fixture-only");
        await new MediaMarkerApi(client).SetFileMarkersAsync(client.CaptureContext(), save.FileId, save.Body());
        Assert.Equal("PUT /api/v2/markers/files/48213", wire.Request);
        Assert.Equal("""{"intro":{"start_seconds":10,"end_seconds":95.25},"credits":null}""", wire.Body);

        editor.CompleteSave(save);
        Assert.False(editor.Saving);
        Assert.False(editor.Editing);
    }

    [Fact]
    public void ASaveOfNothingClosesTheEditorWithoutARequest()
    {
        var editor = Open(new(10, 90));
        editor.SetEdge("intro", true, 20);
        editor.SetEdge("intro", true, 10);
        Assert.Null(editor.BeginSave());
        Assert.False(editor.Editing);
        Assert.False(editor.Saving);
    }

    [Fact]
    public void AFailedSaveKeepsTheDraftAndTheNextChangeTakesTheMessageAway()
    {
        var editor = Open(new(10, 90));
        editor.SetEdge("intro", true, 20);
        var save = editor.BeginSave()!;
        editor.FailSave(save, "No.");
        Assert.True(editor.Editing);
        Assert.False(editor.Saving);
        Assert.Equal("No.", editor.Error);
        Assert.Equal(new MarkerSpan(20, 90), editor["intro"]);
        editor.SetEdge("intro", true, 21);
        Assert.Null(editor.Error);
    }

    [Fact]
    public void ADelayedSaveKeepsLaterEditsAndResetsInTheSameOpening()
    {
        var editor = Open(new(10, 90), new(1400, 1490));
        editor.SetEdge("intro", true, 20);
        editor.Clear("credits");
        var save = editor.BeginSave()!;

        editor.SetEdge("intro", true, 30);
        editor.Reset("credits");
        editor.SetEdge("recap", true, 200);
        editor.CompleteSave(save);

        Assert.True(editor.Editing);
        Assert.False(editor.Saving);
        Assert.Equal(new MarkerSpan(30, 90), editor["intro"]);
        Assert.Equal(new MarkerSpan(1400, 1490), editor["credits"]);
        Assert.Equal(new MarkerSpan(200, 260), editor["recap"]);
        Assert.True(editor.IsKindDirty("credits"));
        editor.ResetAll();
        Assert.Equal(new MarkerSpan(20, 90), editor["intro"]);
        Assert.Null(editor["credits"]);
        Assert.Null(editor["recap"]);
        Assert.False(editor.Dirty);

        editor.SetEdge("intro", true, 30);
        var next = editor.BeginSave()!;
        editor.Reset("intro");
        editor.SetEdge("intro", true, 30);
        editor.CompleteSave(next);
        Assert.False(editor.Editing);
        Assert.False(editor.Dirty);
    }

    // Official #4108: the panel was closed and opened again while the save was under way.
    [Fact]
    public void ASaveThatEndsAfterAReopenOnlyMovesTheNewDraftsBaseline()
    {
        var editor = Open(new(10, 90), new(1400, 1490));
        editor.SetEdge("intro", true, 20);
        editor.SetEdge("credits", true, 1390);
        var save = editor.BeginSave()!;
        editor.Cancel();
        editor.Begin(File, 1500, kind => kind switch { "intro" => new(10, 90), "credits" => new(1400, 1490), _ => null });
        editor.SetEdge("intro", false, 80);
        editor.CompleteSave(save);
        Assert.True(editor.Editing);
        Assert.Equal(new MarkerSpan(10, 80), editor["intro"]);
        Assert.True(editor.IsKindDirty("intro"));
        Assert.Equal(new MarkerSpan(1390, 1490), editor["credits"]);
        Assert.False(editor.IsKindDirty("credits"));
    }

    [Fact]
    public void ASaveOfAnotherFileTouchesNothingOfTheDraftOpenNow()
    {
        var editor = Open(new(10, 90));
        editor.SetEdge("intro", true, 20);
        var save = editor.BeginSave()!;
        editor.Cancel();
        editor.Begin(7, 600, _ => null);
        editor.FailSave(save, "No.");
        Assert.Null(editor.Error);
        editor.CompleteSave(save);
        Assert.Null(editor["intro"]);
        Assert.True(editor.Editing);
        Assert.False(editor.Dirty);
    }

    [Fact]
    public void SavedRangesReplaceTheKindsOccurrencesAndDropWhatWasRecordedAboutTheOldRange()
    {
        var version = new FileVersion
        {
            FileId = 48213, Intro = new() { Start = 10, End = 90, Source = "detected", Confidence = .9 }, Credits = new() { Start = 1400, End = 1490, Source = "online" },
            Recap = new() { Start = 100, End = 130, Source = "detected" },
            MarkerSegments = [new() { Kind = "intro", StartSeconds = 10, EndSeconds = 90 }, new() { Kind = "intro", StartSeconds = 700, EndSeconds = 720 },
                new() { Kind = "recap", StartSeconds = 100, EndSeconds = 130 }, new() { Kind = "credits", StartSeconds = 1400, EndSeconds = 1490 }],
        };
        PlaybackMarkerUpdate.Apply(version, PlaybackMarkerUpdate.Saved(version, new Dictionary<string, MarkerSpan?> { ["intro"] = new(20, 90), ["credits"] = null }));
        Assert.Equal((20d, 90d), (version.Intro!.Start, version.Intro.End));
        Assert.Null(version.Intro.Source);
        Assert.Null(version.Intro.Confidence);
        Assert.Null(version.Credits);
        Assert.Equal("detected", version.Recap!.Source);
        Assert.Equal([("recap", 100d, 130d), ("intro", 20d, 90d)], version.MarkerSegments!.Select(segment => (segment.Kind, segment.StartSeconds, segment.EndSeconds)));
    }

    // The server's own update can arrive before the answer to the save.
    [Fact]
    public void ASaveTheServerAlreadyAnnouncedKeepsItsRecord()
    {
        var version = new FileVersion { FileId = 48213, Intro = new() { Start = 20, End = 90, Source = "manual" }, MarkerSegments = [new() { Kind = "intro", StartSeconds = 20, EndSeconds = 90 }] };
        var before = version.Intro;
        PlaybackMarkerUpdate.Apply(version, PlaybackMarkerUpdate.Saved(version, new Dictionary<string, MarkerSpan?> { ["intro"] = new(20, 90), ["recap"] = null }));
        Assert.Same(before, version.Intro);
        Assert.Single(version.MarkerSegments!);
    }

    [Fact]
    public void AVersionWithoutOccurrencesGetsNone()
    {
        var version = new FileVersion { FileId = 48213 };
        var payload = PlaybackMarkerUpdate.Saved(version, new Dictionary<string, MarkerSpan?> { ["recap"] = new(5, 65) });
        Assert.False(payload.TryGetProperty("marker_segments", out _));
        PlaybackMarkerUpdate.Apply(version, payload);
        Assert.Equal(65, version.Recap!.End);
        Assert.Null(version.MarkerSegments);
    }

    private sealed class Wire : HttpMessageHandler
    {
        internal string Request = "", Body = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request.Method + " " + request.RequestUri!.PathAndQuery;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
