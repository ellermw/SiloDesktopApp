using SiloPlayer.Core.Models.Playback;
using SiloPlayer.Core.Services;

namespace SiloPlayer.Tests;

// Official #7311, with the cases of audioChoicePersistence.test.ts. The picked track is the second one of its file.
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
}
