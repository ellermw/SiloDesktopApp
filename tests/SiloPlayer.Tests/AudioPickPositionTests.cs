using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

// Official #7311, with the cases of audioChoicePersistence.test.ts.
public sealed class AudioPickPositionTests
{
    private static AudioTrackInfo Track(string? language = null, string? codec = "aac", string? title = null) => new() { Language = language, Codec = codec, Title = title };

    private static int? On(AudioTrackInfo[] picked, AudioTrackInfo[] other) => AudioPickPosition.On(picked, other, 1);

    [Fact]
    public void AnIdenticalTrackAtTheSamePositionKeepsThePick()
    {
        Assert.Equal(1, On([Track("en"), Track("en")], [Track("en"), Track("en")]));
        Assert.Equal(1, On([Track("en", title: "English"), Track("en", title: "English")], [Track("en", title: "english"), Track("en", title: " english ")]));
        Assert.Equal(1, On([Track("en"), Track("en")], [Track("eng"), Track("eng")]));
        Assert.Equal(1, On([Track(codec: null), Track(codec: null)], [Track(codec: null), Track(codec: null)]));
    }

    [Fact]
    public void APickWithoutALanguageFollowsItsOnlyIdenticalTrackOrKeepsItsPosition()
    {
        Assert.Equal(0, On([Track("en"), Track("und")], [Track(), Track("en")]));
        Assert.Equal(0, On([Track(), Track("und", "ac3")], [Track("und", "ac3"), Track()]));
        Assert.Equal(1, On([Track(), Track()], [Track(), Track("und", "ac3")]));
    }

    [Fact]
    public void AUniqueUntaggedPickCanMoveToAShorterVersion()
    {
        AudioTrackInfo[] source = [Track("en"), Track("fr"), Track("und", "ac3")];
        Assert.Equal(0, AudioPickPosition.On(source, [Track(codec: "ac3"), Track("en")], 2));
        Assert.Null(AudioPickPosition.On(source, [Track(), Track("en")], 2));
    }

    [Fact]
    public void DuplicateDestinationsDoNotChooseAnArbitraryMatch()
    {
        AudioTrackInfo[] source = [Track("en"), Track("und", "ac3")];
        Assert.Equal(1, On(source, [Track(codec: "ac3"), Track(), Track(codec: "ac3")]));
        Assert.Null(On(source, [Track(codec: "ac3"), Track("en"), Track(codec: "ac3")]));
    }

    [Theory]
    [InlineData("Main", "Director Commentary")]
    [InlineData("Director Commentary", "Main")]
    public void PositionalFallbackDoesNotSwitchCommentaryRoles(string picked, string other)
    {
        Assert.Null(On([Track("en"), Track(title: picked)], [Track(codec: "ac3", title: picked), Track(title: other)]));
    }

    [Fact]
    public void WhatALanguageCanFindIsLeftToTheLanguage()
    {
        Assert.Null(On([Track("es"), Track("en")], [Track("en"), Track("es")]));
        Assert.Null(On([Track("en"), Track()], [Track("en"), Track("es")]));
        // A region is part of the language: it is not the same track.
        Assert.Null(On([Track("en"), Track("pt-BR")], [Track("en"), Track("pt-PT")]));
        // The server skips a codec it does not know when another track has a known one.
        Assert.Null(On([Track("en"), Track(codec: null)], [Track("en"), Track(codec: null)]));
        Assert.Null(On([Track("en"), Track("en")], [Track("en")]));
        Assert.Null(AudioPickPosition.On([Track("en")], [Track("en")], -1));
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("pre-play")]
    [InlineData("in-player")]
    public async Task OnlyExplicitUntaggedPicksCarryPositionAcrossVersions(string selection)
    {
        using var scope = new PlaybackTrackIntentTests.Fixture();
        var versions = scope.Manager.WatchDetail!.Versions;
        versions.Single(v => v.FileId == 42).AudioTracks = [Track("und")];
        versions.Single(v => v.FileId == 43).AudioTracks = [Track(codec: "ac3"), Track("en")];
        await scope.Manager.StartSessionAsync(42, audioTrackIndex: selection == "pre-play" ? 0 : null);
        if (selection == "in-player") scope.Manager.RecordLocalAudioSelection(0);

        await scope.Manager.StartReplacementSessionAsync(43, 8);

        var start = scope.Wire.Starts[1];
        if (selection == "auto") Assert.False(start.TryGetProperty("audio_track_index", out _));
        else Assert.Equal(0, start.GetProperty("audio_track_index").GetInt32());
    }

    [Fact]
    public async Task ReturningToTheOriginalVersionRestoresItsAutomaticGrantAmongIdenticalTracks()
    {
        using var scope = new PlaybackTrackIntentTests.Fixture();
        var versions = scope.Manager.WatchDetail!.Versions;
        versions.Single(v => v.FileId == 42).AudioTracks = [Track("en"), Track("en")];
        versions.Single(v => v.FileId == 43).AudioTracks = [Track("en")];
        scope.Wire.InitialAudioSelection = 1;
        var session = await scope.Manager.StartSessionAsync(42);
        Assert.False(scope.Wire.Starts[0].TryGetProperty("audio_track_index", out _));
        Assert.Equal(1, session.AudioTrackIndex);

        scope.Wire.InitialAudioSelection = 0;
        await scope.Manager.StartReplacementSessionAsync(43, 8);
        await scope.Manager.StartReplacementSessionAsync(42, 9);

        Assert.Equal(1, scope.Wire.Starts[2].GetProperty("audio_track_index").GetInt32());
    }

    [Fact]
    public async Task APartOutsideTopLevelVersionsCanReceiveAndSupplyAPick()
    {
        using var scope = new PlaybackTrackIntentTests.Fixture();
        var detail = scope.Manager.WatchDetail!;
        detail.Versions.Single(v => v.FileId == 42).AudioTracks = [Track("en"), Track("und")];
        detail.PlaybackVariants = [new() { PartCount = 2, Parts =
        [
            new() { PartIndex = 1, Versions = [new() { FileId = 43 }] },
            new() { PartIndex = 2, Versions = [new() { FileId = 45, AudioTracks = [Track(), Track("en")] }] },
        ] }];
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalAudioSelection(1);
        await scope.Manager.StartReplacementSessionAsync(45, 8);
        Assert.Equal(0, scope.Wire.Starts[1].GetProperty("audio_track_index").GetInt32());

        scope.Manager.RecordLocalAudioSelection(0);
        await scope.Manager.StartReplacementSessionAsync(42, 9);
        Assert.Equal(1, scope.Wire.Starts[2].GetProperty("audio_track_index").GetInt32());
    }

    [Theory]
    [InlineData("mul", "ac3", "eac3", "en")]
    [InlineData("zxx", "dts", "ac3", "en")]
    [InlineData("mul", "aac", "ac3", "und")]
    [InlineData("mis", "aac", "ac3", "und")]
    public async Task UniqueSpecialTagFollowsAReorderedTrackBeforePosition(string tag, string codec, string otherCodec, string atPosition)
    {
        using var scope = new PlaybackTrackIntentTests.Fixture();
        var versions = scope.Manager.WatchDetail!.Versions;
        versions.Single(v => v.FileId == 42).AudioTracks = [Track("en"), Track(tag, codec)];
        versions.Single(v => v.FileId == 43).AudioTracks = [Track(tag, otherCodec), Track(atPosition)];
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalAudioSelection(1);

        await scope.Manager.StartReplacementSessionAsync(43, 8);

        Assert.Equal(0, scope.Wire.Starts[1].GetProperty("audio_track_index").GetInt32());
    }

    [Fact]
    public void RepeatedSpecialTagsKeepThePickedPositionAcrossEncodingChanges()
    {
        Assert.Equal(1, On([Track("en"), Track("mul", "truehd"), Track("mul", "ac3")],
            [Track("en"), Track("mul", "eac3"), Track("mul", "aac")]));
        Assert.Equal(1, On([Track("zxx"), Track("zxx", "ac3")], [Track("zxx"), Track("zxx", "eac3")]));
        Assert.Equal(2, AudioPickPosition.On([Track("mis"), Track("mis"), Track("mis", "ac3")],
            [Track("mis"), Track("mis"), Track("mis", "eac3")], 2));
    }

    [Fact]
    public void SpecialTagMustBeUniqueAmongEligibleTracksWithTheSameRole()
    {
        AudioTrackInfo[] source = [Track("en"), Track("mis", "ac3")];
        Assert.Equal(0, On(source, [Track(" MIS "), Track("und"), Track("mis", null), Track("mis", title: "Commentary")]));
        Assert.Null(On(source, [Track("mis"), Track("und"), Track("mis")]));
    }

    [Fact]
    public async Task LanguageRankingCannotBreakATieBetweenTracksWithoutASpokenLanguage()
    {
        using var scope = new PlaybackTrackIntentTests.Fixture();
        var versions = scope.Manager.WatchDetail!.Versions;
        versions.Single(v => v.FileId == 42).AudioTracks = [Track("en"), Track("zxx")];
        versions.Single(v => v.FileId == 43).AudioTracks = [Track("zxx"), Track("en"), Track("zxx")];
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalAudioSelection(1);

        await scope.Manager.StartReplacementSessionAsync(43, 8);

        Assert.False(scope.Wire.Starts[1].TryGetProperty("audio_track_index", out _));
    }

    [Fact]
    public async Task LanguageRankingCannotReselectAnUnknownCodecWhenAKnownCodecExists()
    {
        using var scope = new PlaybackTrackIntentTests.Fixture();
        var versions = scope.Manager.WatchDetail!.Versions;
        versions.Single(v => v.FileId == 42).AudioTracks = [Track("en", null, "Main")];
        versions.Single(v => v.FileId == 43).AudioTracks = [Track("en", null, "Main"), Track("en", "aac", "Alternate")];
        await scope.Manager.StartSessionAsync(42);
        scope.Manager.RecordLocalAudioSelection(0);

        await scope.Manager.StartReplacementSessionAsync(43, 8);

        Assert.Equal(1, scope.Wire.Starts[1].GetProperty("audio_track_index").GetInt32());
    }
}
