using System.Text.Json;
using System.Xml.Linq;
using SiloPlayer.Core.Models.Catalog;

namespace SiloPlayer.Tests;

public sealed class ItemDetailCurrentParityTests
{
    [Fact]
    public void LeavingTheDetailPageCancelsItsLoadsAndClosesTheTrailerEvenIfTheOverlayIsHidden()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var navigation = page[page.IndexOf("protected override void OnNavigatedFrom(", StringComparison.Ordinal)
            ..page.IndexOf("private string? _currentContentId;", StringComparison.Ordinal)];

        Assert.Contains("ViewModel.CancelPendingLoads();", navigation);
        var hide = navigation.IndexOf("CloseTrailerModal();", StringComparison.Ordinal);
        var release = navigation.IndexOf("_trailerPlayer?.Close();", StringComparison.Ordinal);
        Assert.True(hide >= 0 && release > hide);

        var player = Read("src", "SiloPlayer", "Services", "TrailerWebPlayer.cs");
        Assert.Contains("ResetView(invalidateEnvironment: false);", player);
        Assert.Contains("_ready = null;", player);
        Assert.Contains("view.Close();", player);
        Assert.Contains("host.Child = null;", player);
        Assert.Contains("_ready ??= InitializeAsync(_viewGeneration)", player);
        Assert.Contains("if (generation != _viewGeneration) return;", player);
        Assert.Contains("if (opened != _trailerOpened || TrailerOverlay.Visibility != Visibility.Visible) return;", page);
    }

    [Fact]
    public void DetailCompanionReadsUseTheTokenCancelledOnDeparture()
    {
        var viewModel = Read("src", "SiloPlayer", "ViewModels", "ItemDetailViewModel.cs");
        Assert.Contains("_companionLoadCts?.Cancel();", viewModel);
        Assert.Contains("_companionLoadCts?.Dispose();", viewModel);
        Assert.Contains("_companionLoadCts = null;", viewModel);
        Assert.Contains("GetRatingAsync(contentId, ct)", viewModel);
        Assert.Contains("GetSimilarAsync(seriesScope ?? contentId, ct)", viewModel);
        Assert.Contains("GetSeasonsAsync(contentId, libraryId, ct)", viewModel);
        Assert.Contains("GetEpisodesAsync(contentId, seasonNumber, libraryId, ct)", viewModel);
    }

    [Fact]
    public void SeasonEpisodeFailureUsesTheCurrentPageLevelErrorContract()
    {
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        var code = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");

        Assert.Contains("x:Name=\"SeasonEpisodesFatalError\"", xaml);
        Assert.Contains("x:Name=\"SeasonEpisodesBackButton\"", xaml);
        Assert.Contains("x:Name=\"SeasonEpisodesFatalErrorText\"", xaml);
        Assert.Contains("ShowSeasonEpisodesFatalError(ViewModel.Item);", code);
        Assert.Contains("ContentScroll.Visibility = Visibility.Collapsed;", code);
        Assert.Contains("web.detail.seasons.backToSeries", code);
        Assert.Contains("navigationToken.IsCancellationRequested", code);
    }

    [Fact]
    public void DetailAndOptionalQueryFailuresMatchTheCurrentWebUiContract()
    {
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        var code = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");

        Assert.Contains("x:Name=\"DetailErrorContent\"", xaml);
        Assert.Contains("Text=\"{x:Bind ViewModel.ErrorMessage, Mode=OneWay}\"", xaml);
        Assert.Contains("Click=\"RetryDetail_Click\"", xaml);
        Assert.DoesNotContain("Text=\"Unable to load this item\"", xaml);
        Assert.Contains("ViewModel.ErrorMessage ?? \"Failed to load item\"", code);
        Assert.Contains("SeasonsSection.Visibility = Visibility.Collapsed;", code);
        Assert.Contains("SimilarSection.Visibility = Visibility.Collapsed;", code);
        Assert.Contains("SiblingEpisodesSection.Visibility = Visibility.Collapsed;", code);
    }

    [Fact]
    public void BackgroundRefreshRetryIsInlineAndSeparateFromTheLoadErrorOverlay()
    {
        var document = XDocument.Parse(Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var inline = document.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "RemoteStateRefreshError");
        Assert.Contains("ViewModel.RemoteStateErrorMessage", (string?)inline.Attribute("Visibility") ?? "");
        Assert.Contains(inline.Ancestors(), element => (string?)element.Attribute(x + "Name") == "HeroInfoPanel");
        var retry = inline.Descendants().Single(element => element.Name.LocalName == "Button");
        Assert.Equal("{x:Bind ViewModel.RetryRemoteStateCommand}", (string?)retry.Attribute("Command"));
        Assert.Null(retry.Attribute("Click")); // Never navigate through RetryDetail_Click.
        var overlay = document.Descendants().Single(element => (string?)element.Attribute(x + "Name") == "DetailErrorPanel");
        Assert.Contains("ViewModel.ErrorMessage,", (string?)overlay.Attribute("Visibility") ?? "");
        Assert.DoesNotContain(inline, overlay.Descendants());
    }

    private static readonly JsonSerializerOptions ApiJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
    };

    [Fact]
    public void DetailMetadataOverviewAndActionsAreComposedInsideArtworkHero()
    {
        var code = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");

        Assert.Contains("ComposeHeroLayout();", code);
        Assert.Contains("MoveIntoHero(HeroMetadataRow)", code);
        Assert.Contains("MoveIntoHero(OverviewText)", code);
        Assert.Contains("MoveIntoHero(HeroActionsRow)", code);
        Assert.Contains("MoveIntoHero(PlaybackOptionsRow)", code);
        Assert.Contains("PlaybackOptionsRow.Children.Add(VersionDropdownButton)", code);
        Assert.Contains("PlaybackOptionsRow.Children.Add(AudioTracksButton)", code);
        Assert.Contains("PlaybackOptionsRow.Children.Add(SubtitlesPopoverButton)", code);
        Assert.Contains("? wide ? 0.42 : 0.35", code);
        Assert.Contains(": wide ? 0.72 : 0.60", code);
        Assert.Contains("x:Name=\"HeroInfoPanel\"", xaml);
        Assert.Contains("x:Name=\"HeroActionsRow\"", xaml);
        Assert.Contains("x:Name=\"PlaybackOptionsRow\"", xaml);
        var titleStart = xaml.IndexOf("x:Name=\"TitleText\"", StringComparison.Ordinal);
        var titleEnd = xaml.IndexOf("/>", titleStart, StringComparison.Ordinal);
        Assert.True(titleStart >= 0 && titleEnd > titleStart);
        Assert.DoesNotContain("MaxLines", xaml[titleStart..titleEnd], StringComparison.Ordinal);
    }

    [Fact]
    public void DetailLoadingAndBelowFoldSectionsFollowCurrentResponsiveLayout()
    {
        var code = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        var viewModel = Read("src", "SiloPlayer", "ViewModels", "ItemDetailViewModel.cs");
        var customization = Read("src", "SiloPlayer", "Services", "UICustomizationService.cs");

        Assert.Contains("x:Name=\"DetailSkeletonHero\"", xaml);
        Assert.Contains("x:Name=\"DetailSkeletonPoster\" Width=\"220\" Height=\"330\"", xaml);
        Assert.Contains("x:Name=\"DetailSkeletonSections\"", xaml);
        Assert.Contains("MaxWidth=\"1520\"", xaml);
        Assert.Contains("MaxWidth=\"1400\"", xaml);
        Assert.Contains("Text=\"Crew\"", xaml);
        Assert.Contains("x:Name=\"SimilarPanel\"", xaml);
        Assert.DoesNotContain("x:Name=\"SimilarScrollViewer\"", xaml);
        var similarScroller = NamedElement(xaml, "SimilarScroller");
        Assert.Equal("Enabled", similarScroller.Attribute("HorizontalScrollMode")?.Value);
        Assert.Equal("Disabled", similarScroller.Attribute("VerticalScrollMode")?.Value);
        Assert.Contains("var titleSize = isSeason", code);
        Assert.Contains("TitleText.CharacterSpacing = isSeason ? -25 : -50", code);
        Assert.Contains("TitleText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight", code);
        // The size goes through the helper that keeps the app's text size on top of it when the window is resized.
        Assert.Contains("SizeHeroTitle(titleSize, titleSize * (isSeason ? 1.1d : 0.98d))", code);
        Assert.Contains("FontWeight=\"ExtraBold\"", xaml);
        Assert.Contains("new CarouselRail(SimilarScroller, webUiEdges: true)", code);
        Assert.Contains("_ => viewportWidth >= 1280 ? 8", customization);
        Assert.Contains("card.SetLayout(cardWidth)", code);
        Assert.DoesNotContain("showCaption", code);
        Assert.Contains("x:Name=\"SimilarPanel\" Orientation=\"Horizontal\" Spacing=\"20\"", xaml);
        Assert.Contains("response.Items.Where(item => item.UserState?.NotInterested != true).Take(12)", viewModel);
        Assert.Contains("x:Name=\"SeasonsPrevButton\"", xaml);
        Assert.Contains("x:Name=\"SeasonsNextButton\"", xaml);
        Assert.Contains("Click=\"SeasonsPrev_Click\"", xaml);
        Assert.Contains("Click=\"SeasonsNext_Click\"", xaml);
        Assert.Contains("UpdateSeasonScrollButtons", code);
    }

    [Fact]
    public void ItemDetailDeserializesRemoteVideosAndLocalExtras()
    {
        const string json = """
        {
          "content_id": "movie-1",
          "type": "movie",
          "title": "Example",
          "videos": [{
            "kind": "trailer",
            "site": "YouTube",
            "site_key": "abc_123-Z",
            "name": "Official Trailer",
            "language": "en",
            "is_official": true
          }],
          "extras": [{
            "content_id": "extra-1",
            "kind": "behind_the_scenes",
            "title": "Making Of",
            "duration_seconds": 121.5,
            "file_id": 42
          }],
          "effective_version_edition_key": "imax",
          "playback_variants": [{
            "variant_id": "imax-variant",
            "edition_raw": "IMAX Enhanced",
            "edition_key": "imax",
            "part_count": 1,
            "default_file_id": 77,
            "parts": [{
              "part_index": 0,
              "default_file_id": 77,
              "versions": [{
                "file_id": 77,
                "resolution": "2160p",
                "codec_video": "hevc",
                "codec_audio": "truehd",
                "hdr": true,
                "container": "mkv",
                "file_size": 1,
                "duration": 1,
                "bitrate": 1,
                "edition_key": "imax"
              }]
            }]
          }]
        }
        """;

        var item = JsonSerializer.Deserialize<MediaItemDetail>(json, ApiJson);

        Assert.NotNull(item);
        var video = Assert.Single(item.Videos);
        Assert.Equal("abc_123-Z", video.SiteKey);
        Assert.True(video.IsOfficial);
        var extra = Assert.Single(item.Extras);
        Assert.Equal("extra-1", extra.ContentId);
        Assert.Equal(121.5, extra.DurationSeconds);
        Assert.Equal(42, extra.FileId);
        Assert.Equal("imax", item.EffectiveVersionEditionKey);
        var variant = Assert.Single(item.PlaybackVariants);
        Assert.Equal("IMAX Enhanced", variant.EditionRaw);
        Assert.Equal(77, Assert.Single(variant.Parts).DefaultFileId);
    }

    [Fact]
    public void DetailPageCarriesCurrentTrailerExtraBehaviorAndSectionOrder()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        Assert.Contains("Trailers &amp; More", xaml);
        Assert.Contains("new TrailerWebPlayer(TrailerWebViewHost)).PlayAsync(video.SiteKey)", page);
        // Setting Source starts the web view on the default data folder, which the installed app cannot create.
        Assert.DoesNotContain("TrailerWebView.Source", page);
        Assert.DoesNotContain(".Source =", Read("src", "SiloPlayer", "Services", "TrailerWebPlayer.cs"));
        Assert.Contains("video.Site.Equals(\"youtube\"", page);
        Assert.Contains("playable.GroupBy(extra => extra.Kind)", page);
        Assert.Contains("await playerService.PlayAsync(contentId, libraryId: ViewModel.LibraryId", page);
        Assert.Contains("ArrangeCurrentWebUiContentOrder", page);
        Assert.Contains("var parent = DetailContentPanel", page);
        Assert.Contains("DetailContentPanel.Spacing = width >= 640 ? 56 : 48", page);
        Assert.DoesNotContain("new Thickness(0, 32, 0, 0)", page);
        Assert.Contains("MediaLocationsSection, ExtrasSection, TrailersSection", page);
        Assert.Contains("SeasonsSection, EpisodesSection, ExtrasSection, TrailersSection", page);
        Assert.True(
            xaml.IndexOf("x:Name=\"MediaLocationsSection\"", StringComparison.Ordinal)
            < xaml.IndexOf("x:Name=\"TrailersSection\"", StringComparison.Ordinal),
            "Default XAML order should match the current WebUI leaf detail order: media locations before trailers.");
    }

    [Fact]
    public void DetailActionBarCarriesOnlyApprovedMaintenanceActions()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var api = Read("src", "SiloPlayer.Core", "Api", "MediaMaintenanceApi.cs");

        Assert.Contains("Add to Collection", page);
        Assert.Contains("Media Info", page);
        Assert.Contains("Refresh Metadata", page);
        Assert.Contains("Match Item", page);
        Assert.Contains("ItemMaintenanceActionPolicy.Resolve", page);
        Assert.DoesNotContain("View Play History", page);
        Assert.DoesNotContain("Re-detect Intro Markers", page);
        Assert.Contains("Edit Metadata", page);
        Assert.Contains("AuthorizationPolicy.CanCurateMetadata", page);
        Assert.DoesNotContain("Edit Markers", page);
        Assert.DoesNotContain("Split Versions", page);
        Assert.Contains("ShowRefreshMetadataDialogAsync", page);
        Assert.Contains("[\"mode\"] = mode", api);
        Assert.DoesNotContain("/split", api);
        Assert.Contains("var hasOverflowActions = false;", page);
        Assert.Contains("if (hasOverflowActions)\n                MoreFlyout.Items.Add(new MenuFlyoutSeparator());", page.Replace("\r\n", "\n"));
    }

   [Fact]
    public void MediaInfoUsesCurrentMultiVersionSpecSheetsAndAudioProfiles()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var models = Read("src", "SiloPlayer.Core", "Models", "Playback", "WatchDetailResponse.cs");

        Assert.Contains("BuildMediaInfoSpecSheet", page);
        Assert.Contains("new Expander", page);
        Assert.Contains("web.detail.mediaInfo.row.profile", page);
        Assert.Contains("web.detail.mediaInfo.row.chromaSubsampling", page);
        Assert.DoesNotContain("web.player.info.colorRange", page);
        Assert.Contains("public string? ColorRange { get; set; }", models);
        Assert.Contains("web.detail.mediaInfo.row.hearingImpaired", page);
        Assert.Contains("Dolby Vision (HDR10 compatible)", page);
        Assert.Contains("HDR10 compatible", page);
        Assert.Contains("DolbyVisionCompatibilityLabels", page);
        Assert.Contains("VideoRangeTypeLabels", page);
        Assert.Contains("2 => \"stereo\"", page);
        Assert.Contains("normalized.Contains(\"av1\")", page);
        Assert.Contains("public string? Profile { get; set; }", models);
        Assert.DoesNotContain("AUDIO TRACKS", page, StringComparison.Ordinal);
    }

    [Fact]
    public void DetailContextAndCuratorMediaLocationsFollowCurrentWebUiPolicy()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        var policy = Read("src", "SiloPlayer.Core", "Services", "AuthorizationPolicy.cs");

        Assert.Contains("x:Name=\"HeroContextText\"", xaml);
        Assert.Contains("web.detail.hero.typeMovie", page);
        Assert.Contains("web.detail.hero.typeAudiobook", page);
        Assert.Contains("AuthorizationPolicy.CanCurateMetadata(authService)", page);
        Assert.Contains("_watchDetail.Versions", page);
        Assert.Contains("x:Name=\"MediaLocationsSection\" Visibility=\"Collapsed\" Spacing=\"12\"", xaml);
        Assert.Contains("x:Name=\"MediaLocationsTitle\" Text=\"Media locations\" Style=\"{StaticResource TitleTextStyle}\" FontSize=\"16\"", xaml);
        Assert.Contains("web.detail.mediaInfo.title", page);
        Assert.Contains("ShowMediaInfoDialogAsync(version.FileId)", page);
        Assert.Contains("profile?.IsPrimary == true", policy);
        Assert.Contains("user?.Permissions?.Contains(permission", policy);
        Assert.Contains("VersionRanking.VersionAudioLabel(v)", page);
        Assert.Contains("VersionRanking.VersionAudioLabel(version)", page);
    }

    [Fact]
    public void MovieAndSeriesHeroKickersUseTheExactWebUiSourceFields()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");

        Assert.Contains("\"movie\" when item.Studios is { Count: > 0 } => item.Studios[0]", page);
        Assert.Contains("\"series\" when item.Networks is { Count: > 0 } => item.Networks[0]", page);
        Assert.DoesNotContain("item.Type is \"movie\" or \"series\" && item.Networks", page);
    }

    [Fact]
    public void PrePlaySummariesUseCurrentWebUiLanguageAndOffLabels()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");

        Assert.Contains("MediaLanguageCatalog.Label(track.Language)", page);
        Assert.Contains("VersionRanking.AudioTrackLabel(track)", page);
        Assert.Contains("return string.Join(\" · \", parts)", page);
        Assert.Contains("2 => \"stereo\"", page);
        Assert.Contains("Auto, Off, optional candidate sections", page);
        Assert.Contains("CreateTrackSelectionRow(SiloPlayer.Core.Localization.AppStrings.Get(\"web.detail.tracks.auto\")", page);
        Assert.Contains("CreateTrackSelectionRow(SiloPlayer.Core.Localization.AppStrings.Get(\"web.detail.subtitles.off\")", page);
        Assert.Contains("Text = \"No subtitles available.\"", page);
        Assert.Contains("web.detail.tracks.autoSummary", page);
        Assert.Contains("MediaLanguageCatalog.Label(sub.Language)", page);
        Assert.Contains("\"srt\" or \"subrip\" => \"SRT\"", page);
        Assert.Contains("PreferredTrackSignature: PreviewSubtitleSignature", page);
        Assert.Matches(@"PreviewSubtitleSignature =>\s+_watchDetail\?\.EffectiveSubtitleTrackSignature \?\? PreviewCatalogItem\?\.EffectiveSubtitleTrackSignature;", page);
        Assert.Contains("FallbackLanguage: _watchDetail?.EffectiveSubtitleFallbackLanguage ?? item?.EffectiveSubtitleFallbackLanguage", page);
        Assert.Contains("web.detail.mediaInfo.embedded", page);
        Assert.Contains("web.detail.mediaInfo.external", page);
        Assert.Contains("Text = \"Downloaded\"", page);
        var order = Read("src", "SiloPlayer.Core", "Services", "SubtitleAutoSelect.cs");
        Assert.Contains("SubtitleAutoSelect.DisplayOrder(subs)", page);
        Assert.Contains("OrderBy(row => MediaLanguageCatalog.Label(PreferenceLanguage(row.Track.Language))", order);
        Assert.Contains("ThenByDescending(row => row.Track.Forced == true)", order);
        Assert.Contains("ThenByDescending(row => row.Track.Default == true)", order);
        Assert.Contains("foreach (var row in DisplayOrder(catalog))", order);
        Assert.Contains("OrderByDescending(entry => entry.Score)", page);
        Assert.Contains("SubtitleTrackDescription(sub)", page);
        Assert.Contains("PersistPrePlaySubtitlePreferenceAsync", page);
        Assert.Contains("ResetPrePlaySubtitlePreferenceAsync", page);
        Assert.Contains("DeleteSubtitlePrefsAsync", page);
        Assert.DoesNotContain("Text = \"Add subtitles...\"", page);
    }

    [Fact]
    public void TrailerCardsRevealThePlayOverlayOnlyOnHoverOrFocusLikeTheWebUi()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        Assert.Contains("var playOverlay = new Border", page);
        Assert.Contains("Opacity = 0", page);
        Assert.Contains("card.PointerEntered += (_, _) => playOverlay.Opacity = 1", page);
        Assert.Contains("card.GotFocus += (_, _) => playOverlay.Opacity = 1", page);
    }

    [Fact]
    public void TrailerAndCastRowsExposeTheCurrentWebUiCarouselInteractions()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        Assert.Contains("x:Name=\"TrailersScrollViewer\"", xaml);
        Assert.Contains("x:Name=\"TrailersPrevButton\"", xaml);
        Assert.Contains("x:Name=\"TrailersNextButton\"", xaml);
        Assert.Contains("x:Name=\"CastPrevButton\"", xaml);
        Assert.Contains("x:Name=\"CastNextButton\"", xaml);
        Assert.Contains("PointerPressed=\"DetailCarousel_PointerPressed\"", xaml);
        Assert.Contains("KeyDown=\"HorizontalCarousel_KeyDown\"", xaml);
        Assert.Contains("ScrollDetailCarousel(TrailersScrollViewer", page);
        Assert.Contains("ScrollDetailCarousel(CastScrollViewer", page);
        Assert.Contains("CapturePointer(e.Pointer)", page);
        Assert.Contains("UpdateDetailCarouselButtons", page);
        Assert.Contains("UpdateDetailCarouselButtons(TrailersScrollViewer, TrailersPrevButton, TrailersNextButton)", page);
        Assert.Contains("UpdateDetailCarouselButtons(CastScrollViewer, CastPrevButton, CastNextButton)", page);
    }

   [Fact]
    public void VersionControlIsScopedToTheActiveEditionLikeTheWebUi()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");

        Assert.Contains("VersionDropdownButton.Visibility = versions.Count > 1", page);
        Assert.Contains("DetailVersionRanking.Editions(versions, variants)", page);
        Assert.Contains("BuildVersionFlyout(active?.Versions ?? versions", page);
        Assert.Contains("EditionButton.Visibility = editions.Count > 1", page);
        Assert.Contains("parts.Add(version.Container.ToUpperInvariant())", page);
        Assert.Contains("foreach (var version in OrderVersionsForMenu(versions))", page);
        Assert.Contains(".OrderByDescending(version => ResolutionRank(version.Resolution?.Trim() ?? \"\", includeSd: false))", page);
        Assert.DoesNotContain(".ThenByDescending(v => v.Bitrate)", page);
    }

    [Fact]
    public void SingleVersionResumeUsesTheWebChoiceDialogAndNavigationResetsPlaybackState()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");

        Assert.Contains("ShouldOfferResumeChoice", page);
        Assert.Contains("Title = \"Resume Playback?\"", page);
        Assert.Contains("Content = AppStrings.Get(\"web.detail.actions.resumeAt\", new Dictionary<string, object?> { [\"time\"] = resumeTime })", page);
        Assert.Contains("Content = \"Play from Beginning\"", page);
        Assert.Contains("versionCount <= 1", page);
        Assert.Contains("variantCount <= 1", page);
        Assert.Contains("_watchDetail = null", page);
        Assert.Contains("_selectedVersion = null", page);
        Assert.Contains("_selectedSubtitleSignature = null", page);
        Assert.Contains("any nonzero position remains a", page);
        Assert.DoesNotContain("&& !userData.Played", page);
    }

    [Fact]
    public void VersionChoiceSelectsBeforePlayAndPlayCarriesSelectedFileId()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");

        Assert.Contains("x:Name=\"EditionButton\"", xaml);
        Assert.Contains("ConfigureVersionSelectors", page);
        Assert.Contains("ResolvePlayableContentIdForPlaybackAsync", page);
        Assert.Contains("NavigateToPlayer(contentId, fileId: _selectedVersion?.FileId)", page);
        Assert.DoesNotContain("NavigateToPlayer(ViewModel.Item.ContentId, fileId: _selectedVersion?.FileId)", page);
        Assert.DoesNotContain("_ = playerService.SwitchVersionAsync(fileVersion)", page);
    }

    [Fact]
    public void DetailPageCarriesCurrentOnViewTranslationContract()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.Overview.cs");
        var api = Read("src", "SiloPlayer.Core", "Api", "CatalogApi.cs");
        var model = Read("src", "SiloPlayer.Core", "Models", "Catalog", "MediaItemDetail.cs");

        Assert.Contains("PendingTranslationLanguage", model);
        Assert.Contains("/api/v2/capabilities/metadata-ai", api);
        Assert.Contains("/translate-description", api);
        Assert.Contains("ConfigureOnViewTranslationAsync", page);
        Assert.Contains("TimeSpan.FromSeconds(45)", page);
        Assert.Contains("TimeSpan.FromSeconds(2)", page);
    }

    [Fact]
    public void DetailPageRoutesCurrentAudiobookEbookAndMangaSurfaces()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        var api = Read("src", "SiloPlayer.Core", "Api", "CatalogApi.cs");
        var model = Read("src", "SiloPlayer.Core", "Models", "Catalog", "MediaItemDetail.cs");

        // Current AudiobookContent.tsx: chapters open by default with a Show all
        // window; the narrator card and chapter sort menu were retired upstream.
        var bookLayout = Read("src", "SiloPlayer", "Views", "ItemDetailPage.BookLayout.cs");
        var presentation = Read("src", "SiloPlayer.Core", "Helpers", "AudiobookDetailPresentation.cs");
        Assert.Contains("AudiobookChaptersSection", xaml);
        Assert.Contains("MangaChaptersSection", xaml);
        Assert.Contains("BookRelatedSection", xaml);
        Assert.DoesNotContain("AudiobookNarratorSection", xaml);
        Assert.Contains("AudiobookChaptersToggleButton", xaml);
        Assert.DoesNotContain("AudiobookChapterSortButton", xaml);
        Assert.Contains("BookAuthorLine", xaml);
        Assert.Contains("BookNarratorLine", xaml);
        Assert.Contains("web.detail.books.continueReading", page);
        Assert.Contains("Listen from Start", xaml);
        Assert.Contains("new EbookReaderNavigation(target, _readerTargetFileId, ViewModel.LibraryId)", page);
        Assert.Contains("startPositionOverride: chapter.AbsoluteStart", bookLayout);
        Assert.Contains("offset += Math.Max(0, version.Duration)", presentation);
        Assert.Contains("web.detail.audiobook.resumeChapter", bookLayout);
        Assert.Contains("BuildBookGenreLinks(item)", bookLayout);
        Assert.Contains("Genre: genre", page);
        Assert.Contains("GetMangaSeriesFilesAsync", api);
        Assert.Contains("MangaDetailExtension", model);
        Assert.Contains("LoadMangaChapterPosterAsync", page);
        Assert.Contains("new Expander", page);
        Assert.Contains("MangaDownload_Click", page);
        Assert.Contains("GetItemVersionsAsync(chapter.ContentId)", page);
        Assert.Contains("web.detail.manga.markChapterUnread", page);
        Assert.Contains("MangaJumpButton", xaml);
        Assert.Contains("StartBringIntoView", page);
    }

    [Fact]
    public void DetailAndEpisodeCardsUseSelectedVersionAndCurrentOverlayMetadata()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var episodeModel = Read("src", "SiloPlayer.Core", "Models", "Catalog", "EpisodesResponse.cs");

        Assert.Contains("UpdateSelectedVersionUi", page);
        Assert.Contains("MediaVideoRange.Label", page);
        Assert.Contains(": version.Duration", page);
        Assert.Contains("VersionRanking.PickBestAttributes([selectedVersion]", page);
        Assert.Contains("VersionRanking.PickBestAttributes([best]", page);
        Assert.DoesNotContain("var audioLabel = best.CodecAudio.ToUpperInvariant()", page);
        Assert.Contains("episode.OverlaySummary", page);
        Assert.Contains("AddEpisodeCardOverlays", page);
        Assert.Contains("public SiloPlayer.Core.Models.Home.OverlaySummary? OverlaySummary", episodeModel);
    }

    [Fact]
    public void SeasonDetailTargetsFirstEpisodeThroughCanonicalItemEndpoint()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var api = Read("src", "SiloPlayer.Core", "Api", "CatalogApi.cs");

        Assert.Contains("LoadSeasonEpisodesAsync(", page);
        Assert.Contains("ViewModel.Item.ContentId,", page);
        Assert.Contains("navigationToken", page);
        Assert.Contains("GetItemEpisodesAsync(seasonContentId, libraryId, ct)", page);
        Assert.Contains("web.detail.actions.playFirstEpisode", page);
        // Explicit server targets (including null) take precedence. Only
        // canonical rows from this season may supply the legacy first episode.
        Assert.Contains("_playableContentId = item.HasAuthoritativePlayTarget ? item.PlayContentId", page);
        Assert.Contains("ViewModel.EpisodesSeasonContentId == item.ContentId ? ViewModel.Episodes.FirstOrDefault()?.ContentId : null", page);
        Assert.Contains("No playable episodes found for this season.", page);
        Assert.DoesNotContain("NavigateToPlayer(ViewModel.Item.ContentId, fromStart: true", page);
        Assert.Contains("BuildSeasonBreadcrumb(item, seasonLabel)", page);
        Assert.Contains("web.detail.episodes.heading", page);
        Assert.Contains("x:Name=\"EpisodesTotalText\"", Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml"));
        Assert.Contains("/api/v2/catalog/items/{Uri.EscapeDataString(seasonContentId)}/episodes", api);
        Assert.DoesNotContain("LoadSeasonEpisodesAsync(ViewModel.Item.SeriesId", page);
    }

    [Fact]
    public void SingleSeasonSeriesLoadsEpisodesThroughTheCanonicalSeasonItemEndpoint()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        Assert.Contains("ShowSingleSeasonEpisodesAsync(", page);
        Assert.Contains("ViewModel.Seasons.Count == 1", page);
        Assert.Contains("ViewModel.Seasons[0]", page);
        Assert.Contains("singleSeason.ContentId", page);
        Assert.Contains("singleSeason.SeasonNumber", page);
        Assert.Contains("GetItemEpisodesAsync(seasonContentId, libraryId, ct)", page);
        Assert.Contains("ViewModel.EpisodesSeasonContentId = seasonContentId;", page);
        Assert.Contains("SeasonNumber == 0", page);
        Assert.Contains("ViewModel.SelectedSeasonNumber == 0", page);
        Assert.DoesNotContain("ViewModel.Seasons.Count <= 1", page);
    }

    [Fact]
    public void DetailNavigationCancelsSupersededAndDetachedLoads()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var viewModel = Read("src", "SiloPlayer", "ViewModels", "ItemDetailViewModel.cs");

        Assert.Contains("ViewModel.CancelPendingLoads();", page);
        Assert.Contains("ViewModel.Item?.ContentId != contentId", page);
        Assert.Contains("AllowConcurrentExecutions = true", viewModel);
        Assert.Contains("_detailPrefetchCache.GetAsync(contentId, ct)", viewModel);
        Assert.Contains("ReferenceEquals(_loadCts, loadCts)", viewModel);
        Assert.Contains("catch (OperationCanceledException)", viewModel);
        Assert.Contains("var item = Item;", viewModel);
        Assert.Contains("var contentId = item?.ContentId;", viewModel);
        Assert.Contains("bool Current() => _stateRefreshActive && ReferenceEquals(Item, item) && _catalogApi.IsCurrentContext(context);", viewModel);
        Assert.Contains("var identity = _catalogApi.CaptureIdentityContext();", viewModel);
        Assert.Contains("if (!_catalogApi.IsCurrentIdentityContext(identity)) return;", viewModel);
        Assert.Contains("var publicationContext = _catalogApi.CaptureContext();", viewModel);
        Assert.Contains("MediaSurfaceChangeKind.RatingChanged, contentId, seriesId, nextRating, publicationContext)", viewModel);
        Assert.Contains("if (!Current()) _suppressedViewerFeedback = message;", viewModel);
        Assert.Contains("WeakReferenceMessenger.Default.Send(message)", viewModel);
        Assert.Contains("seriesId, context: publicationContext)", viewModel);
        Assert.Contains("bool Current() => ReferenceEquals(Item, item) && _catalogApi.IsCurrentContext(context)", viewModel);
        Assert.Contains("if (Current())\n                IsWatched = wasWatched;", viewModel.Replace("\r\n", "\n"));
    }

    [Fact]
    public void SeriesAndEpisodeDetailsFollowCurrentNavigationAndActionSemantics()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var landscape = Read("src", "SiloPlayer", "Controls", "LandscapeCard.xaml.cs");

        Assert.Contains("EpisodesSection.Visibility = Visibility.Collapsed", page);
        Assert.Contains("Navigate<ItemDetailPage>(MediaNavigationContext.Detail(season.ContentId, ViewModel.LibraryId))", page);
        Assert.Contains("item.Type is \"season\" or \"episode\"", page);
        Assert.Contains("web.detail.actions.markSeriesUnwatched", page);
        Assert.Contains("web.detail.actions.markSeasonUnwatched", page);
        Assert.Contains("EpisodeContextText.Text = DateTimeDisplay.EpisodeAirDate(item.EpisodeLabels, item.AirDate)\n                    ?? $\"S{item.SeasonNumber} \\u00B7 E{item.EpisodeNumber}\";", page.Replace("\r\n", "\n"));
        Assert.Contains("var currentEpisodeIndex = BuildSiblingEpisodeCards()", page);
        Assert.Contains("nav.Navigate<ItemDetailPage>(MediaNavigationContext.Detail(MediaItem.ContentId, MediaNavigationContext.LibraryId(this)))", landscape);
        Assert.Contains("private void OnHeadingClick", landscape);
        Assert.Contains("MediaItem.ItemSource != \"episode_carousel\"", landscape);
        Assert.Contains("headingIsSeries ? MediaItem.SeriesId! : MediaItem.ContentId", landscape);
        Assert.Contains("private void OnMetadataClick", landscape);
        Assert.Contains("CurrentItemBorder.Visibility = CurrentItemBadge.Visibility", landscape);
        Assert.Contains("UpdateWatchStatus(item)", landscape);
    }

    [Fact]
    public void DetailHeroUsesThemeGradientsResponsiveStackingAndKeyboardTargets()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");

        Assert.Contains("UpdateThemeGradientColors();", page);
        Assert.Contains("Application.Current.Resources[\"AppBackgroundColor\"]", page);
        Assert.Contains("var stackedHero = width < 1024", page);
        Assert.Contains("Grid.SetRow(HeroInfoPanel, stackedHero && !hidesPoster ? 1 : 0)", page);
        Assert.Contains("HeroContentGrid.ColumnSpacing = hidesPoster ? 0 : 24", page);
        Assert.Contains("HeroContentGrid.RowSpacing = stackedHero && !hidesPoster ? 24 : 0", page);
        Assert.Contains("HeroContentGrid.MaxWidth = Math.Max(0, 1520 - (heroGutter * 2))", page);
        Assert.Contains("DetailSkeletonHeroContent.MaxWidth = Math.Max(0, 1520 - (heroGutter * 2))", page);
        Assert.Contains("KeyDown=\"HorizontalCarousel_KeyDown\"", xaml);
        Assert.Contains("x:Name=\"DetailErrorContent\"", xaml);
        Assert.Contains("ViewModel.ErrorMessage", xaml);
        Assert.Contains("AutomationProperties.SetName(button", page);
        Assert.Contains("Margin=\"8,24,0,0\"", xaml);
        Assert.Contains("Width=\"32\" Height=\"32\" CornerRadius=\"16\"", xaml);
        Assert.Contains("BackButton.Margin = new Thickness(8, width >= 640 ? 24 : 16", page);
        Assert.Contains("border-b border-border/10", xaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Opacity=\"0.1\"", xaml);
    }

    [Fact]
    public void EpisodeMoreEpisodesCarouselAlignsTheCurrentEpisodeToTheWebUiStartSnap()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        var landscapeCard = Read("src", "SiloPlayer", "Controls", "LandscapeCard.xaml.cs");

        Assert.Contains("currentEpisodeIndex", page);
        Assert.Contains("AlignSiblingEpisodeToStart(currentEpisodeIndex)", page);
        Assert.Contains("_pendingSiblingEpisodeIndex = episodeIndex", page);
        Assert.Contains("SiblingEpisodesScrollViewer.UpdateLayout()", page);
        Assert.Contains("TryAlignSiblingEpisodeToStart()", page);
        Assert.Contains("ScrollSiblingEpisodesTo(targetOffset", page);
        Assert.Contains("scrollTo(currentEpisodeIndex)", page);
        Assert.Contains("_pendingSiblingEpisodeIndex * (cardWidth + gap)", page);
        Assert.DoesNotContain("cardCenter - viewport / 2d", page);
        Assert.Contains("x:Name=\"SiblingEpisodesPanel\"", xaml);
        Assert.Contains("SiblingEpisodesScrollViewer.Padding = new Thickness(narrow ? 2 : 16", page);
        Assert.Contains("Text=\"More Episodes\" Style=\"{StaticResource TitleTextStyle}\" FontSize=\"20\"", xaml);
        Assert.Contains("x:Name=\"SiblingEpisodesPrevButton\"", xaml);
        Assert.Contains("x:Name=\"SiblingEpisodesNextButton\"", xaml);
        Assert.Contains("Click=\"SiblingEpisodesPrev_Click\"", xaml);
        Assert.Contains("Click=\"SiblingEpisodesNext_Click\"", xaml);
        var rail = NamedElement(xaml, "SiblingEpisodesScrollViewer");
        Assert.Equal("ScrollView", rail.Name.LocalName);
        Assert.Equal("Enabled", rail.Attribute("HorizontalScrollMode")?.Value);
        Assert.Equal("Disabled", rail.Attribute("VerticalScrollMode")?.Value);
        var ignoredInputs = (rail.Attribute("IgnoredInputKinds")?.Value ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("MouseWheel", ignoredInputs);
        Assert.Contains("Keyboard", ignoredInputs);
        Assert.Equal("SiblingEpisodesScrollViewer_KeyDown", rail.Attribute("KeyDown")?.Value);
        Assert.Equal("SiblingEpisodesScrollViewer_PointerWheelChanged", rail.Attribute("PointerWheelChanged")?.Value);
        Assert.Equal("SiblingEpisodesScrollViewer_PointerPressed", rail.Attribute("PointerPressed")?.Value);
        Assert.Equal("SiblingEpisodesScrollViewer_PointerMoved", rail.Attribute("PointerMoved")?.Value);
        Assert.Contains("ScrollSiblingEpisodes(-1)", page);
        Assert.Contains("ScrollSiblingEpisodes(1)", page);
        Assert.Contains("SiblingEpisodesScrollViewer.CapturePointer", page);
        Assert.Contains("UpdateSiblingEpisodeScrollButtons", page);
        Assert.Contains("SiblingEpisodesPrevButton.Visibility = canScrollPrev", page);
        Assert.Contains("SiblingEpisodesNextButton.Visibility = canScrollNext", page);
        Assert.Contains("item.ItemSource == \"episode_carousel\"", landscapeCard);
        Assert.Contains("? \"still\"", landscapeCard);
    }

    [Theory]
    [InlineData("TrailersScrollViewer")]
    [InlineData("CastScrollViewer")]
    public void TrailerAndCastCarouselsKeepNativeScrollingDisabled(string name)
    {
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");
        var scroller = NamedElement(xaml, name);

        Assert.Equal("ScrollViewer", scroller.Name.LocalName);
        Assert.Equal("Disabled", scroller.Attribute("HorizontalScrollMode")?.Value);
        Assert.Equal("Disabled", scroller.Attribute("VerticalScrollMode")?.Value);
    }

    [Fact]
    public void HeroMetadataAndScoresUseTheCurrentWebPresentation()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");

        // Attribute order is immaterial; painted shape is checked by the native fixture.
        var metadata = XDocument.Parse(xaml).Descendants()
            .Single(element => element.Attributes().Any(attribute => attribute.Name.LocalName == "Name" && attribute.Value == "YearBadge"));
        Assert.Equal("10,4", metadata.Attribute("Padding")?.Value);
        Assert.Equal("999", metadata.Attribute(XName.Get("RoundedBadge.Radius", "using:SiloPlayer.Helpers"))?.Value);
        // Native ratings-layout coverage checks reserved height and wrapping;
        // requiring a horizontal outer stack here preserved the overlap bug.
        Assert.Contains("x:Name=\"ImdbScoreText\" FontSize=\"15\" FontWeight=\"Bold\"", xaml);
        Assert.DoesNotContain("x:Name=\"TmdbScorePanel\"", xaml);
        Assert.Contains("foreach (var rating in item.Ratings ?? [])", page);
        Assert.Contains("DisplayRatingEntry.Create(rating)", page);
        Assert.Contains("ScoresPanel.Visibility = entries.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed", page);
        Assert.Contains("RuntimeText.Text = \"\"", page);
        Assert.Contains("MetaDot2.Visibility = Visibility.Collapsed", page);
    }

    [Fact]
    public void HeroArtworkKeepsAStableTitleFallbackAndUsesCachedLogoBytes()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");

        Assert.Contains("TitleText.Visibility = Visibility.Visible", page);
        Assert.Contains("LoadTitleArtPreferenceAsync(item, imageToken)", page);
        Assert.Contains("LoadHeroLogoAsync(item.ContentId, item.LogoUrl, ct, revision)", page);
        Assert.Contains("\"logo\",", page);
        Assert.Contains("ViewModel.Item?.ContentId != contentId", page);
        Assert.Contains("StudioKickerText.Text = kicker.ToUpperInvariant()", page);
    }

    [Fact]
    public void EpisodeStillPaintRechecksSpoilerPolicyAfterAsynchronousImageWork()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var start = page.IndexOf("private async Task LoadEpisodeCardStillAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var still = page[start..];
        var policy = still.IndexOf("bool HideStill() => EpisodeSpoilerPolicy.HideImage(", StringComparison.Ordinal);
        var snapshot = still.IndexOf("var hideStill = HideStill();", StringComparison.Ordinal);
        var blur = still.IndexOf("await ArtworkEffects.BlurEpisodeStillAsync(", StringComparison.Ordinal);
        var decode = still.IndexOf("await bitmapImage.SetSourceAsync(", StringComparison.Ordinal);
        var guard = still.IndexOf("if (!Current() || hideStill != HideStill()) return;", StringComparison.Ordinal);
        var paint = still.IndexOf("stillBorder.Child = image;", StringComparison.Ordinal);

        Assert.True(policy >= 0 && snapshot > policy && blur > snapshot && decode > blur && guard > decode && paint > guard);
        Assert.Contains("_episodeSpoilerPreferences?.HideImages == true", still[policy..snapshot]);
        Assert.Contains("episode.UserData?.Played", still[policy..snapshot]);
        Assert.Contains("episode.UserData?.IsInProgress", still[policy..snapshot]);
        Assert.Contains("episode.UserData?.PositionSeconds", still[policy..snapshot]);
        Assert.DoesNotContain("await ", still[guard..paint]);
    }

    [Fact]
    public void EpisodeRepaintPreservesWatchControlsAndMatchesMetadataSemantics()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");

        Assert.Contains("ArrangeMetadataBadges(item.Type)", page);
        Assert.Contains("MetaPanel.Children.Insert(0, RuntimeBadge)", page);
        Assert.Contains("YearText.Text = YearText.Text.ToUpperInvariant()", page);
        Assert.Contains("$\"{minutes / 60}H {minutes % 60}M\"", page);
        Assert.Contains("DateTimeStyles.AssumeUniversal", page);
        Assert.Contains("DateTimeDisplay.FormatDate(parsed, medium: true)", page);
        Assert.Contains("string.Equals(_watchDetail.ContentId, _playableContentId", page);
        Assert.Contains("UpdatePlayButton();", page);
        Assert.Contains("BuildMediaLocationsSection(canCurateMetadata, _watchDetail.Versions)", page);
        Assert.Contains("UnderlineStyle = UnderlineStyle.None", page);
        Assert.Contains("Navigate<PersonDetailPage>(personId)", page);
        Assert.Contains("nav.Navigate<HomePage>();", page);
        Assert.Contains("showCollectionActions: false", page);
        Assert.DoesNotContain("Resources[\"SurfaceBorderBrush\"]", page);
        Assert.DoesNotContain("Executive Producer\", StringComparison.OrdinalIgnoreCase", page);
        Assert.Contains("new EpisodeCardCaption(episode, FormatDetailDate(episode.AirDate)", page);
        Assert.Contains("DefaultLeafPlayLabel(item.Type)", page);
        Assert.Contains("web.detail.actions.playEpisode", page);
        Assert.Contains("userData.WatchedCount > 0 || userData.InProgressCount > 0", page);
        Assert.Contains("web.detail.seasons.watchedProgress", page);
        Assert.Contains("FormatSeasonProgressText(season)", page);
    }

    [Fact]
    public void MultipartRewatchOffersRestartInMoreEvenWithoutAVersionDropdown()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var start = page.IndexOf("private void BuildMoreFlyout()", StringComparison.Ordinal);
        var end = page.IndexOf("if (MediaItemActionPolicy.CanResetProgress(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var more = page[start..end];

        // One file per part hides the version dropdown and bypasses the resume
        // dialog. More must still offer restart for Played=true and position>0,
        // preferring watch history over stale catalog data, just like Resume.
        Assert.Contains("if ((_watchDetail?.UserData != null ? _watchDetail.UserData.PositionSeconds : item.UserData?.PositionSeconds) is > 0)", more);
        Assert.Contains("Text = \"Play from Beginning\"", more);
        Assert.Contains("restart.Click += (_, _) => PlayFromStart_Click(restart, new RoutedEventArgs());", more);
        Assert.Contains("MoreFlyout.Items.Add(restart);", more);
    }

    [Fact]
    public void PlaybackSelectionsAreScopedToTheResolvedContentAtThePlayerBoundary()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var start = page.IndexOf("private void NavigateToPlayer(", StringComparison.Ordinal);
        var end = page.IndexOf("private void SetNextEpisodeHintIfApplicable(", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var playback = page[start..end];

        // E1's loaded /watch must own its file and tracks even after a mounted
        // series/season resolves E2. Preserve catalog-only selections for leaves.
        Assert.Contains("var selectionsMatchContent = string.Equals(", playback);
        Assert.Contains("_watchDetail?.ContentId ?? ViewModel.Item?.ContentId, contentId, StringComparison.Ordinal)", playback);
        Assert.Contains("fileId: selectionsMatchContent ? fileId : null", playback);
        Assert.Contains("audioTrackIndex: selectionsMatchContent ? playbackIntent.AudioTrackIndex : null", playback);
        Assert.Contains("subtitleSelection: selectionsMatchContent ? playbackIntent.SubtitleIndex : null", playback);
        Assert.Contains("subtitleTrackSignature: selectionsMatchContent ? playbackIntent.SubtitleSignature : null", playback);
        Assert.Contains("sourceVersionPinned: selectionsMatchContent && IsSelectedVersionPinned", playback);
    }

    [Fact]
    public void DetailBackButtonFallsBackToHomeLikeCurrentPageBack()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        Assert.Contains("if (nav.CanGoBack)", page);
        Assert.Contains("nav.GoBack();", page);
        Assert.Contains("nav.Navigate<HomePage>();", page);
    }

    [Fact]
    public void DetailActionsExposeTheSameAccessibleNamesAsTheWebUi()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var xaml = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml");

        Assert.Contains("x:Name=\"PrimaryPlayButton\"", xaml);
        Assert.Contains("Padding=\"12,10\" CornerRadius=\"22\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"{Binding Text, ElementName=PlayButtonText}\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"{Binding Text, ElementName=WatchedText}\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Favorite\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Rating\"", xaml);
        // The rating is the half-star control (#4398): ten named halves, one Tab stop, no Home/End the WebUI does not have.
        var stars = Read("src", "SiloPlayer", "Controls", "HalfStarRating.cs");
        Assert.Contains("<controls:HalfStarRating", xaml);
        Assert.Contains("AutomationProperties.SetName(half, RatingScale.Label(score))", stars);
        Assert.Contains("AutomationProperties.Name=\"More\"", xaml);
        Assert.Contains("MediaItemCardActions.BindText(FavoriteButton", page);
        Assert.Contains("half.IsTabStop = score == tabbable;", stars);
        Assert.Contains("ColorHelper.FromArgb(0xFF, 0xFA, 0xCC, 0x15)", stars);
        Assert.DoesNotContain("AccentHoverBrush", stars);
        Assert.DoesNotContain("VirtualKey.Home", stars);
        Assert.Contains("AutomationProperties.SetItemStatus", stars);
    }

    [Fact]
    public void SeriesUsesTheDetailTargetWithoutWaitingForContinueWatchingEnrichment()
    {
        var page = Read("src", "SiloPlayer", "Views", "ItemDetailPage.xaml.cs");
        var loadStart = page.IndexOf("await ViewModel.LoadSeasonsCommand.ExecuteAsync(null);", StringComparison.Ordinal);
        var cardPaint = page.IndexOf("await LoadSeriesNavigationAsync(reload: false);", loadStart, StringComparison.Ordinal);
        var targetAction = page.IndexOf("await ApplySeriesActionAsync();", loadStart, StringComparison.Ordinal);

        Assert.True(loadStart >= 0);
        Assert.True(cardPaint > loadStart);
        Assert.True(targetAction > cardPaint);
        var navigation = Read("src", "SiloPlayer", "Views", "ItemDetailPage.SeriesNavigation.cs");
        Assert.Contains("SeriesEpisodeNavigation.SelectSeason(screen.Seasons,", navigation);
        Assert.Contains("GetItemEpisodesAsync(season.ContentId, screen.Library, token)", navigation);

        // The wrapper also supports omitted legacy targets, but an explicit
        // detail target must still be applied before any companion read/await.
        var actionStart = page.IndexOf("private async Task ApplySeriesActionAsync()", StringComparison.Ordinal);
        var actionEnd = page.IndexOf("private bool ApplyAuthoritativeSeriesAction()", actionStart, StringComparison.Ordinal);
        Assert.True(actionStart >= 0 && actionEnd > actionStart);
        var action = page[actionStart..actionEnd];
        var authoritative = action.IndexOf("ApplyAuthoritativeSeriesAction()", StringComparison.Ordinal);
        var companion = action.IndexOf("await LoadSeriesPrimaryEpisodesAsync(", StringComparison.Ordinal);
        Assert.True(authoritative >= 0 && companion > authoritative);
        Assert.Contains("if (item?.Type != \"series\" || ApplyAuthoritativeSeriesAction()) return;", action);
        Assert.DoesNotContain("await ", action[..authoritative]);
        Assert.DoesNotContain("FindSeriesContinueWatchingEpisodeAsync", page);
        Assert.Contains("seriesVisit.Loading = true;", page);
        Assert.Contains("SeasonsLoadError.Visibility", page);
    }

    private static XElement NamedElement(string xaml, string name)
        => XDocument.Parse(xaml).Descendants().Single(element =>
            (string?)element.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == name);

    private static string Read(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir) && !File.Exists(Path.Combine(dir, "SiloPlayer.sln")))
            dir = Directory.GetParent(dir)?.FullName ?? "";
        if (string.IsNullOrEmpty(dir)) throw new InvalidOperationException();
        return File.ReadAllText(Path.Combine([dir, .. parts]));
    }

}
