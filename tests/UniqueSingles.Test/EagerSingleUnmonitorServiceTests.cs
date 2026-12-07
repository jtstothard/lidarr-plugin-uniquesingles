using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NLog;
using NLog.Config;
using NLog.Targets;
using NzbDrone.Core.Extras.Metadata;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Plugins;
using Xunit;

namespace UniqueSingles.Test;

/// <summary>
/// Eager pre-grab unmonitor (#26): a monitored single with no downloaded files whose every
/// catalog track is Tier-1/Tier-2 redundant against downloaded library albums is unmonitored
/// at the album lifecycle point where it became grabbable (metadata refresh, add, refresh,
/// monitoring edit) — ahead of grabs, best effort — while every cleanup-path protection stays intact:
/// #17 whole-release protection (any unmatched catalog track, downloaded or not, keeps the
/// single monitored), Tier-3 FlagOnly semantics, the cleanup comparison-pool selection, and
/// no interference with releases that have downloaded content.
/// </summary>
public class EagerSingleUnmonitorServiceTests
{
    // ── Metadata refresh: the production churn scenario from #26 ─────────────

    [Fact]
    public void AlbumInfoRefreshedEvent_FullyTier1RedundantSingleNoFiles_IsUnmonitoredBeforeAnyGrab()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, trackService, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.False(single.Monitored);
        Assert.Equal(new[] { (single.Id, false) }, albumService.SetMonitoredCalls);
        Assert.Single(historyRecorder.Unmonitors);
        Assert.Contains("trigger=metadata-refresh", historyRecorder.Unmonitors[0].Reason);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_Tier2TitleDurationMatchWithoutMbids_IsUnmonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "album-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 181000, null, fileId: 0) }); // no MBID, 1s apart

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.False(single.Monitored);
        Assert.Equal(new[] { (single.Id, false) }, albumService.SetMonitoredCalls);
        Assert.Single(historyRecorder.Unmonitors);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_SingleWithExclusiveUndownloadedBside_StaysMonitored()
    {
        // #17 whole-release protection: the redundant downloaded A-side must not carry an
        // exclusive undownloaded B-side into an unmonitor.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[]
            {
                Track("Hit", 180000, "shared-recording-mbid", fileId: 0),
                Track("Exclusive B-Side", 200000, "exclusive-mbid", fileId: 0),
            });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_Tier3TitleOnlyDurationMismatch_StaysMonitored()
    {
        // FlagOnly semantics: title-only evidence never authorizes the eager unmonitor.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "album-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 195000, "single-recording-mbid", fileId: 0) }); // 15s apart

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_SingleHasDownloadedContent_IsNotTouched()
    {
        // Releases with content stay owned by the import-time/scheduled cleanup paths,
        // whose unmonitor is followed by file deletion.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 21) }); // has a file

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_AddedNonSingleAndAlreadyUnmonitored_Ignored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var addedEp = new Album { Id = 300, Title = "Some EP", AlbumType = "EP", Monitored = true };
        var unmonitoredSingle = Single(201, "Old Single", monitored: false);
        var redundantSingle = Single(202, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist,
            album,
            redundantSingle,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) },
            extraAlbums: new[] { unmonitoredSingle, addedEp });

        service.Handle(new AlbumInfoRefreshedEvent(
            artist,
            new List<Album> { addedEp, unmonitoredSingle, redundantSingle },
            new List<Album>(),
            new List<Album>()));

        Assert.False(redundantSingle.Monitored); // only the redundant monitored single acted on
        Assert.False(unmonitoredSingle.Monitored);
        Assert.True(addedEp.Monitored);
        Assert.Equal(new[] { (redundantSingle.Id, false) }, albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_MixedAddedSingles_OnlyFullyRedundantOnesUnmonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var redundant = Single(203, "Redundant Single", monitored: true);
        var exclusive = Single(204, "Exclusive Single", monitored: true);
        var (albumService, trackService, _, service) = Setup(
            artist,
            album,
            redundant,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) },
            extraAlbums: new[] { exclusive });
        trackService.WithTracks(exclusive.Id, Track("Unreleased", 200000, "exclusive-mbid", fileId: 0));

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { redundant, exclusive }, new List<Album>(), new List<Album>()));

        Assert.False(redundant.Monitored);
        Assert.True(exclusive.Monitored);
        Assert.Equal(new[] { (redundant.Id, false) }, albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_EmptyOrNullAdded_IsNoOp()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, trackService, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album>(), new List<Album>(), new List<Album>()));
        service.Handle(new AlbumInfoRefreshedEvent(null!, new List<Album> { single }, new List<Album>(), new List<Album>()));
        service.Handle((AlbumInfoRefreshedEvent)null!);

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(trackService.AlbumLookupIds);
    }

    // ── Comparison pool mirrors the cleanup path selection ──────────────────

    [Fact]
    public void AlbumInfoRefreshedEvent_UnmonitoredComparisonAlbum_IsNotAComparisonSource()
    {
        var artist = Artist();
        var unmonitoredAlbum = DownloadedAlbum(monitored: false);
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, unmonitoredAlbum, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_LiveSecondaryTypeComparisonAlbum_IsNotAComparisonSource()
    {
        var artist = Artist();
        var liveAlbum = DownloadedAlbum();
        liveAlbum.SecondaryTypes = new List<SecondaryAlbumType> { SecondaryAlbumType.Live };
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, liveAlbum, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Theory]
    [InlineData("Live")]
    [InlineData("Remix")]
    [InlineData("DJ-mix")]
    [InlineData("Demo")]
    public void AlbumInfoRefreshedEvent_CandidateWithExcludedSecondaryType_StaysMonitoredEvenOnExactMbid(string secondaryType)
    {
        // Mirror of the source-side exclusion: a Live/Remix/DJ-mix/Demo single is a distinct
        // version, so no evidence tier (Tier 1 included) unmonitors it.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single (Live)", monitored: true);
        single.SecondaryTypes = new List<SecondaryAlbumType> { (SecondaryAlbumType)secondaryType };
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(historyRecorder.Unmonitors);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_CandidateWithUnknownSecondaryTypes_StaysMonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.SecondaryTypes = null!;
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_CompilationComparisonAlbum_CannotAuthorizeTier2()
    {
        // A "Greatest Hits" re-recording shares the bare title and a near-equal length.
        var artist = Artist();
        var compilation = DownloadedAlbum();
        compilation.SecondaryTypes = new List<SecondaryAlbumType> { SecondaryAlbumType.Compilation };
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, compilation, single,
            albumTracks: new[] { Track("Hit", 180000, "compilation-recording", fileId: 11) },
            singleTracks: new[] { Track("Hit", 181500, "studio-recording", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_CompilationComparisonAlbum_StillAuthorizesTier1()
    {
        var artist = Artist();
        var compilation = DownloadedAlbum();
        compilation.SecondaryTypes = new List<SecondaryAlbumType> { SecondaryAlbumType.Compilation };
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, compilation, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 190000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.False(single.Monitored);
        Assert.Equal(new[] { (single.Id, false) }, albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_ComparisonAlbumWithUnknownSecondaryTypes_IsNotAComparisonSource()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        album.SecondaryTypes = null!;
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_UndownloadedComparisonAlbum_IsNotAComparisonSource()
    {
        // Only downloaded comparison tracks count (R012) — an undownloaded album with the
        // same track is not evidence the single is redundant.
        var artist = Artist();
        var album = DownloadedAlbum(); // no tracks with files below
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_TrackLookupFailure_FailsSafeKeepsMonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, trackService, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        trackService.ThrowOnGetTracksByAlbum = true;

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    // ── Manual add / album refresh / monitoring edit paths ──────────────────

    [Fact]
    public void AlbumAddedEvent_RedundantSingleWithTracks_IsUnmonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumAddedEvent(single));

        Assert.False(single.Monitored);
        Assert.Equal(new[] { (single.Id, false) }, albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumAddedEvent_WithoutTracksYet_FailsSafeKeepsMonitored()
    {
        // Manual add typically publishes AlbumAddedEvent before the album refresh inserts
        // track rows; the follow-up refresh re-evaluates with tracks present.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: Array.Empty<Track>());

        service.Handle(new AlbumAddedEvent(single));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumUpdatedEvent_RedundantSingle_IsUnmonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumUpdatedEvent(single));

        Assert.False(single.Monitored);
        Assert.Equal(new[] { (single.Id, false) }, albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumEditedEvent_MonitoringToggledOnRedundantSingle_IsUnmonitoredWithoutRecursion()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumEditedEvent(single, single));

        Assert.False(single.Monitored);
        Assert.Equal(new[] { (single.Id, false) }, albumService.SetMonitoredCalls);

        // The unmonitor publishes AlbumEditedEvent with the persisted unmonitored state;
        // the re-entrant dispatch must terminate immediately.
        service.Handle(new AlbumEditedEvent(single, single));
        Assert.Single(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumAddedEvent_ArtistResolutionFailure_IsContained()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        // Album's ctor plants a placeholder Artist (Id 0); resolution falls back to the
        // persisted ArtistMetadataId, whose lookup fails here — both must stay contained.
        var single = Single(200, "Hit Single", monitored: true);
        single.ArtistMetadataId = 77;
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) },
            throwOnGetArtist: true);

        service.Handle(new AlbumAddedEvent(single));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    // ── Settings gate and precedence ─────────────────────────────────────────

    [Fact]
    public void SettingsGate_DisabledViaNotificationSettings_NeverUnmonitors()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) },
            notificationSettings: new UniqueSinglesSettings { EagerUnmonitorRedundantSingles = false });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));
        service.Handle(new AlbumAddedEvent(single));
        service.Handle(new AlbumUpdatedEvent(single));
        service.Handle(new AlbumEditedEvent(single, single));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void SettingsGate_MetadataSettingsUsed_WhenNoNotificationExists()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, _, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) },
            notificationSettings: null,
            metadataSettings: new UniqueSinglesSettings { EagerUnmonitorRedundantSingles = false });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void SettingsGate_DefaultSettings_EnableTheEagerPath()
    {
        var settings = new UniqueSinglesSettings();

        Assert.True(settings.EagerUnmonitorRedundantSingles);
        Assert.True(settings.ToCleanupOptions().EagerUnmonitorRedundantSingles);
    }

    [Fact]
    public void CleanupOptions_EagerFlag_SurvivesWithAudioCancellationCopy()
    {
        var options = new UniqueSinglesSettings { EagerUnmonitorRedundantSingles = false }.ToCleanupOptions();

        Assert.False(options.WithAudioCancellation(System.Threading.CancellationToken.None).EagerUnmonitorRedundantSingles);
    }

    // ── Failure containment ──────────────────────────────────────────────────

    [Fact]
    public void UnmonitorFailure_IsContainedAndSingleStaysMonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        albumService.ThrowOnSetAlbumMonitored = true;

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(historyRecorder.Unmonitors);
    }

    [Fact]
    public void HistoryRecorderFailure_KeepsSingleMonitored_SoALaterDownloadCannotLeak()
    {
        // The Unmonitor row is what lets the leak backstop clean a download that lands after the
        // unmonitor. Without it the single must stay monitored (the import self-check then owns
        // any download); unmonitoring anyway would reopen the leak.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        historyRecorder.ThrowOnRecord = true;

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void EagerUnmonitor_WritesHistoryRowBeforeUnmonitoring()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        var sequence = new List<string>();
        historyRecorder.Sequence = sequence;
        albumService.Sequence = sequence;

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.Equal(new[] { $"history:unmonitor:{single.Id}", $"set-monitored:{single.Id}:False" }, sequence);
        Assert.False(single.Monitored);
    }

    [Fact]
    public void EagerUnmonitorFailureAfterRowWritten_RevertsTheRow()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        albumService.ThrowOnSetAlbumMonitored = true;

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Equal(new[] { single.Id }, historyRecorder.Reverted);
        Assert.Empty(historyRecorder.Unmonitors);
    }

    // ── The eager path can never trigger a search or grab ────────────────────

    [Fact]
    public void EagerService_HasNoSearchGrabDownloadOrDeleteDependencies()
    {
        var constructor = typeof(EagerSingleUnmonitorService).GetConstructors().Single();

        foreach (var parameter in constructor.GetParameters())
        {
            var typeNames = new[] { parameter.ParameterType.Name }
                .Concat(parameter.ParameterType.GetInterfaces().Select(i => i.Name));

            Assert.All(typeNames, name =>
                Assert.False(
                    name.Contains("Command", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Search", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Grab", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Download", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("DeleteMediaFiles", StringComparison.OrdinalIgnoreCase),
                    $"Eager path must not depend on {parameter.ParameterType.Name}: it may never trigger or influence a search, grab, download, or file deletion."));
        }
    }

    [Fact]
    public void EagerPath_PerformsOnlyReadOnlyAndUnmonitorCalls()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, trackService, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        // The only state-changing calls across every double are the single unmonitor and
        // its audit row. Lookups are reads; nothing else was invoked (doubles throw on
        // unused mutating members).
        Assert.Equal(new[] { (single.Id, false) }, albumService.SetMonitoredCalls);
        Assert.Equal(new[] { single.Id }, albumService.AlbumLookupIds); // single-album DB re-read (#76)
        Assert.Empty(albumService.AllLibraryLookupCalls); // no GetArtistAlbumsWithFiles calls
        Assert.Equal(new[] { single.Id, album.Id }, trackService.AlbumLookupIds); // candidate + comparison reads only
        Assert.Single(historyRecorder.Unmonitors);
    }

    // ── Leak window: in-flight downloads and user re-monitors ────────────────

    [Fact]
    public void AlbumInfoRefreshedEvent_RedundantSingleWithDownloadInFlight_StaysMonitored()
    {
        // A single already grabbed/downloading is file-less right now. Unmonitoring it would
        // let the download import into an unmonitored release that nothing cleans.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var probe = new SingleCleanupServiceTests.StubInFlightProbe();
        probe.InFlightAlbumIds.Add(single.Id);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) },
            inFlightProbe: probe);

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));
        service.Handle(new AlbumUpdatedEvent(single));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(historyRecorder.Unmonitors);
        Assert.Contains(single.Id, probe.Queried);
    }

    [Fact]
    public void AlbumEditedEvent_UserRemonitorsPluginUnmonitoredSingle_RecordsOverrideAndNeverUnmonitorsAgain()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;

        // SetAlbumMonitored(id, true) from the UI/API toggle publishes (album, album).
        service.Handle(new AlbumEditedEvent(single, single));
        service.Handle(new AlbumUpdatedEvent(single));
        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(historyRecorder.Unmonitors);
        Assert.Equal(new[] { single.Id }, historyRecorder.UserRemonitors);
    }

    [Fact]
    public void AlbumEditedEvent_UserRemonitor_ArtistUnresolvable_StillRecordsOverrideAndProtects()
    {
        // The row is keyed by album, so it is written even when the artist cannot be resolved.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) },
            throwOnGetArtist: true);
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;

        service.Handle(new AlbumEditedEvent(single, single));

        Assert.Equal(new[] { single.Id }, historyRecorder.UserRemonitors);
        Assert.Null(Assert.Single(historyRecorder.UserRemonitorArtists));
        Assert.Equal(UnmonitorProvenance.UserRemonitored, historyRecorder.GetProvenance(single.Id));
        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(historyRecorder.Unmonitors);
    }

    [Fact]
    public void AlbumEditedEvent_UserRemonitorRowWriteFails_SingleStaysProtected()
    {
        // The UserRemonitor row could not be written, so the latest plugin row is still the
        // Unmonitor. A monitored single with a standing plugin Unmonitor row is protected anyway.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;
        historyRecorder.FailUserRemonitor = true;

        service.Handle(new AlbumEditedEvent(single, single));
        service.Handle(new AlbumUpdatedEvent(single));
        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, historyRecorder.GetProvenance(single.Id));
        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(historyRecorder.Unmonitors);
    }

    [Fact]
    public void AlbumEditedEvent_UpdateAlbumRemonitorTransition_RecordsUserOverride()
    {
        // UpdateAlbum (album editor) publishes (updated, stored): false -> true is a re-monitor.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var stored = Single(200, "Hit Single", monitored: false);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;

        service.Handle(new AlbumEditedEvent(single, stored));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Equal(new[] { single.Id }, historyRecorder.UserRemonitors);
    }

    [Fact]
    public void AlbumUpdatedEvent_UserRemonitoredSingle_StaysMonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.UserRemonitored;

        service.Handle(new AlbumUpdatedEvent(single));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void AlbumUpdatedEvent_MonitoredSingleWithStandingPluginUnmonitorRow_IsNotUnmonitoredAgain()
    {
        // The single is monitored but its latest plugin row is an Unmonitor: either the user
        // re-monitored it and the UserRemonitor row was lost, or Lidarr's AlbumMonitoredService
        // (artist add) re-monitored it with UpdateMany. The two cannot be told apart, so the
        // single is protected rather than unmonitored against a possible user decision.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;

        service.Handle(new AlbumUpdatedEvent(single));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(historyRecorder.Unmonitors);
        Assert.Empty(historyRecorder.UserRemonitors);
    }

    [Fact]
    public void AlbumEditedEvent_NonMonitoringEditOfMonitoredSingle_IsNotTreatedAsUserRemonitor()
    {
        // UpdateAlbum passes the stored album as OldAlbum; an edit that leaves an already
        // monitored album monitored is not a re-monitor.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var stored = Single(200, "Hit Single", monitored: true);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;

        service.Handle(new AlbumEditedEvent(single, stored));

        // Not recorded as a re-monitor; the standing Unmonitor row on a monitored single still
        // keeps it from being unmonitored again.
        Assert.Empty(historyRecorder.UserRemonitors);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void TryUnmonitorIfRedundant_RoutineSkipsAndKeepsLogAtDebug_ActionableDecisionsLogAtInfo()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var liveSingle = Single(200, "Live Single", monitored: true);
        liveSingle.SecondaryTypes = new List<SecondaryAlbumType> { SecondaryAlbumType.Live };
        var downloadedSingle = Single(201, "Downloaded Single", monitored: true);
        var exclusiveSingle = Single(202, "Exclusive Single", monitored: true);
        var tier3Single = Single(203, "Tier3 Single", monitored: true);
        var inFlightSingle = Single(204, "In-Flight Single", monitored: true);
        var remonitoredSingle = Single(205, "User Remonitored Single", monitored: true);
        var redundantSingle = Single(206, "Redundant Single", monitored: true);

        var albumService = new RecordingAlbumService(
            album, liveSingle, downloadedSingle, exclusiveSingle, tier3Single, inFlightSingle, remonitoredSingle, redundantSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Hit", 180000, "shared-mbid", fileId: 11),
                Track("Long", 240000, "long-mbid", fileId: 12))
            .WithTracks(liveSingle.Id, Track("Hit", 180000, "shared-mbid", fileId: 0))
            .WithTracks(downloadedSingle.Id, Track("Hit", 180000, "shared-mbid", fileId: 21))
            .WithTracks(exclusiveSingle.Id, Track("Exclusive B-Side", 190000, "exclusive-mbid", fileId: 0))
            .WithTracks(tier3Single.Id, Track("Long", 180000, "other-mbid", fileId: 0))
            .WithTracks(inFlightSingle.Id, Track("Hit", 180000, "shared-mbid", fileId: 0))
            .WithTracks(remonitoredSingle.Id, Track("Hit", 180000, "shared-mbid", fileId: 0))
            .WithTracks(redundantSingle.Id, Track("Hit", 180000, "shared-mbid", fileId: 0));

        var historyRecorder = new RecordingHistoryRecorder();
        historyRecorder.Provenance[remonitoredSingle.Id] = UnmonitorProvenance.UserRemonitored;

        var probe = new SingleCleanupServiceTests.StubInFlightProbe();
        probe.InFlightAlbumIds.Add(inFlightSingle.Id);

        using var logger = new TestLogger();
        var service = CreateService(
            albumService,
            trackService,
            historyRecorder,
            artist,
            new List<NotificationDefinition>(),
            new List<MetadataDefinition>(),
            inFlightProbe: probe,
            logger: logger);
        var options = new UniqueSinglesSettings().ToCleanupOptions();

        Assert.False(service.TryUnmonitorIfRedundant(artist, liveSingle, "metadata-refresh", options));
        Assert.False(service.TryUnmonitorIfRedundant(artist, downloadedSingle, "album-updated", options));
        Assert.False(service.TryUnmonitorIfRedundant(artist, exclusiveSingle, "metadata-refresh", options));
        Assert.False(service.TryUnmonitorIfRedundant(artist, tier3Single, "metadata-refresh", options));
        Assert.False(service.TryUnmonitorIfRedundant(artist, inFlightSingle, "metadata-refresh", options));
        Assert.False(service.TryUnmonitorIfRedundant(artist, remonitoredSingle, "metadata-refresh", options));
        Assert.True(service.TryUnmonitorIfRedundant(artist, redundantSingle, "metadata-refresh", options));

        // Routine skips and keeps stay at Debug only.
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=candidate-excluded-secondary-type", StringComparison.Ordinal) && m.Contains("singleId=200", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=has-downloaded-content", StringComparison.Ordinal) && m.Contains("singleId=201", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("outcome=keep-exclusive", StringComparison.Ordinal) && m.Contains("singleId=202", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("outcome=keep", StringComparison.Ordinal) && m.Contains("singleId=203", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("singleId=200", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("singleId=201", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("singleId=202", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("singleId=203", StringComparison.Ordinal));

        // Actionable unmonitor and #71 protection decisions stay at Info.
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=download-in-flight", StringComparison.Ordinal) && m.Contains("singleId=204", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=user-remonitored", StringComparison.Ordinal) && m.Contains("singleId=205", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("UniqueSingles eager unmonitor success:", StringComparison.Ordinal) && m.Contains("singleId=206", StringComparison.Ordinal));
    }

    // ── Stale in-memory Album instances (#76) ────────────────────────────────

    [Fact]
    public void AlbumUpdatedEvent_ThenStaleAlbumInfoRefreshedEvent_SyncsMonitoredAndDoesNotLogFalseUserRemonitor()
    {
        // Reproduces live production #76: RefreshAlbumService fires AlbumUpdatedEvent first and
        // UniqueSingles persists Monitored=false + PluginUnmonitored; ~1.4-2.1s later
        // RefreshArtistService fires AlbumInfoRefreshedEvent carrying a stale in-memory Album
        // instance whose Monitored flag is still true.
        var artist = Artist();
        var album = DownloadedAlbum();
        var persistedSingle = Single(200, "Healmode", monitored: true);
        var updatedSingle = Single(200, "Healmode", monitored: true);
        updatedSingle.Artist = artist;
        var staleRefreshedSingle = Single(200, "Healmode", monitored: true);
        staleRefreshedSingle.Artist = artist;

        var albumService = new RecordingAlbumService(album, persistedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Healmode", 180000, "shared-recording-mbid", fileId: 11))
            .WithTracks(persistedSingle.Id, Track("Healmode", 180000, "shared-recording-mbid", fileId: 0));
        var historyRecorder = new RecordingHistoryRecorder();
        using var logger = new TestLogger();
        var service = CreateService(albumService, trackService, historyRecorder, artist, new(), new(), logger: logger);

        // Step 1: RefreshAlbumService fires AlbumUpdatedEvent -> unmonitors and records PluginUnmonitored.
        service.Handle(new AlbumUpdatedEvent(updatedSingle));

        Assert.False(updatedSingle.Monitored);
        Assert.False(persistedSingle.Monitored);
        Assert.Equal(new[] { (persistedSingle.Id, false) }, albumService.SetMonitoredCalls);
        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, historyRecorder.GetProvenance(persistedSingle.Id));

        // Step 2: RefreshArtistService fires AlbumInfoRefreshedEvent with its stale Monitored=true instance.
        trackService.AlbumLookupIds.Clear();
        albumService.ArtistAlbumLookupIds.Clear();
        service.Handle(new AlbumInfoRefreshedEvent(
            artist,
            new List<Album> { staleRefreshedSingle },
            new List<Album>(),
            new List<Album>()));

        Assert.False(staleRefreshedSingle.Monitored);
        Assert.Single(albumService.SetMonitoredCalls);
        Assert.Single(historyRecorder.Unmonitors);
        Assert.Empty(trackService.AlbumLookupIds);
        Assert.Empty(albumService.ArtistAlbumLookupIds);
        Assert.False(logger.HasMessageContaining("reason=user-remonitored"));
        Assert.True(logger.HasLogAtLevel("Debug", "reason=already-unmonitored-in-db"));
    }

    [Fact]
    public void AlbumInfoRefreshedEvent_GenuineUserRemonitorInDb_StaysProtectedAndLogsUserRemonitored()
    {
        // When the persisted DB album genuinely has Monitored=true alongside standing
        // PluginUnmonitored provenance, the release MUST still be protected and log user-remonitored.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Healmode", monitored: true);
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Healmode", 180000, "shared-recording-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Healmode", 180000, "shared-recording-mbid", fileId: 0));
        var historyRecorder = new RecordingHistoryRecorder();
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;
        using var logger = new TestLogger();
        var service = CreateService(albumService, trackService, historyRecorder, artist, new(), new(), logger: logger);

        service.Handle(new AlbumInfoRefreshedEvent(artist, new List<Album> { single }, new List<Album>(), new List<Album>()));

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(historyRecorder.Unmonitors);
        Assert.True(logger.HasLogAtLevel("Info", "reason=user-remonitored"));
    }

    [Fact]
    public void TryUnmonitorIfRedundant_GetAlbumReturnsNull_FallsBackToInMemoryMonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var (albumService, _, historyRecorder, service) = Setup(
            artist, album, single,
            albumTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 11) },
            singleTracks: new[] { Track("Hit", 180000, "shared-recording-mbid", fileId: 0) });
        albumService.ReturnNullOnGetAlbum = true;

        var unmonitored = service.TryUnmonitorIfRedundant(artist, single, "metadata-refresh", new UniqueSinglesSettings().ToCleanupOptions());

        Assert.True(unmonitored);
        Assert.False(single.Monitored);
        Assert.Equal(new[] { (single.Id, false) }, albumService.SetMonitoredCalls);
        Assert.Single(historyRecorder.Unmonitors);
    }

    [Fact]
    public void TryUnmonitorIfRedundant_GetAlbumThrows_FailsSafeKeepsMonitored()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        var albumService = new RecordingAlbumService(album, single) { ThrowOnGetAlbum = true };
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Hit", 180000, "shared-recording-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Hit", 180000, "shared-recording-mbid", fileId: 0));
        var historyRecorder = new RecordingHistoryRecorder();
        using var logger = new TestLogger();
        var service = CreateService(albumService, trackService, historyRecorder, artist, new(), new(), logger: logger);

        var unmonitored = service.TryUnmonitorIfRedundant(artist, single, "metadata-refresh", new UniqueSinglesSettings().ToCleanupOptions());

        Assert.False(unmonitored);
        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(historyRecorder.Unmonitors);
        Assert.True(logger.HasLogAtLevel("Warn", "reason=album-reload-failed"));
    }

    [Fact]
    public void AlbumEditedEvent_StaleMonitoredTrueWhenDbUnmonitored_SyncsWithoutRecordingUserRemonitor()
    {
        var artist = Artist();
        var album = DownloadedAlbum();
        var persistedSingle = Single(200, "Hit Single", monitored: false);
        var staleEditedSingle = Single(200, "Hit Single", monitored: true);
        staleEditedSingle.Artist = artist;
        var albumService = new RecordingAlbumService(album, persistedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Hit", 180000, "shared-recording-mbid", fileId: 11))
            .WithTracks(persistedSingle.Id, Track("Hit", 180000, "shared-recording-mbid", fileId: 0));
        var historyRecorder = new RecordingHistoryRecorder();
        historyRecorder.Provenance[persistedSingle.Id] = UnmonitorProvenance.PluginUnmonitored;
        using var logger = new TestLogger();
        var service = CreateService(albumService, trackService, historyRecorder, artist, new(), new(), logger: logger);

        service.Handle(new AlbumEditedEvent(staleEditedSingle, staleEditedSingle));

        Assert.False(staleEditedSingle.Monitored);
        Assert.Empty(historyRecorder.UserRemonitors);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, historyRecorder.GetProvenance(persistedSingle.Id));
        Assert.True(logger.HasLogAtLevel("Debug", "reason=already-unmonitored-in-db"));
    }

    [Fact]
    public void AlbumEditedEvent_GetAlbumThrowsOnRemonitor_FallsThroughAndRecordsUserRemonitor()
    {
        // Fail safe: if the DB reload throws during an explicit re-monitor, still record
        // UserRemonitor so the user's choice stays protected even if they later unmonitor it.
        var artist = Artist();
        var album = DownloadedAlbum();
        var single = Single(200, "Hit Single", monitored: true);
        single.Artist = artist;
        var albumService = new RecordingAlbumService(album, single) { ThrowOnGetAlbum = true };
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Hit", 180000, "shared-recording-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Hit", 180000, "shared-recording-mbid", fileId: 0));
        var historyRecorder = new RecordingHistoryRecorder();
        historyRecorder.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;
        using var logger = new TestLogger();
        var service = CreateService(albumService, trackService, historyRecorder, artist, new(), new(), logger: logger);

        service.Handle(new AlbumEditedEvent(single, single));

        Assert.True(single.Monitored);
        Assert.Single(historyRecorder.UserRemonitors);
        Assert.Equal(UnmonitorProvenance.UserRemonitored, historyRecorder.GetProvenance(single.Id));
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.True(logger.HasLogAtLevel("Warn", "reason=album-reload-failed"));
        Assert.True(logger.HasLogAtLevel("Info", "reason=user-remonitored"));
    }

    // ── Test seams ───────────────────────────────────────────────────────────

    private static (RecordingAlbumService AlbumService, RecordingTrackService TrackService, RecordingHistoryRecorder HistoryRecorder, EagerSingleUnmonitorService Service) Setup(
        Artist artist,
        Album comparisonAlbum,
        Album single,
        Track[] albumTracks,
        Track[] singleTracks,
        Album[]? extraAlbums = null,
        UniqueSinglesSettings? notificationSettings = null,
        UniqueSinglesSettings? metadataSettings = null,
        bool throwOnGetArtist = false,
        IInFlightReleaseProbe? inFlightProbe = null)
    {
        var albums = new List<Album> { comparisonAlbum, single }.Concat(extraAlbums ?? Array.Empty<Album>()).ToArray();
        var albumService = new RecordingAlbumService(albums);
        var trackService = new RecordingTrackService()
            .WithTracks(comparisonAlbum.Id, albumTracks)
            .WithTracks(single.Id, singleTracks);
        var historyRecorder = new RecordingHistoryRecorder();

        var notificationDefinitions = notificationSettings == null
            ? new List<NotificationDefinition>()
            : new List<NotificationDefinition> { new() { Settings = notificationSettings } };
        var metadataDefinitions = metadataSettings == null
            ? new List<MetadataDefinition>()
            : new List<MetadataDefinition> { new() { Implementation = nameof(UniqueSinglesScanTask), Settings = metadataSettings } };

        var service = CreateService(albumService, trackService, historyRecorder, artist, notificationDefinitions, metadataDefinitions, throwOnGetArtist, inFlightProbe);
        return (albumService, trackService, historyRecorder, service);
    }

    private static EagerSingleUnmonitorService CreateService(
        RecordingAlbumService albumService,
        RecordingTrackService trackService,
        RecordingHistoryRecorder historyRecorder,
        Artist artist,
        List<NotificationDefinition> notificationDefinitions,
        List<MetadataDefinition> metadataDefinitions,
        bool throwOnGetArtist = false,
        IInFlightReleaseProbe? inFlightProbe = null,
        TestLogger? logger = null)
    {
        var effectiveLogger = logger ?? new TestLogger();
        var notificationFactory = new StubNotificationFactory(notificationDefinitions);
        var metadataFactory = DispatchProxy.Create<IMetadataFactory, MetadataFactoryProxy>();
        ((MetadataFactoryProxy)(object)metadataFactory).Definitions = metadataDefinitions;

        return new EagerSingleUnmonitorService(
            albumService,
            trackService,
            new LookupArtistService(artist, throwOnGetArtist),
            historyRecorder,
            inFlightProbe ?? new SingleCleanupServiceTests.StubInFlightProbe(),
            new Lazy<INotificationFactory>(() => notificationFactory),
            new Lazy<IMetadataFactory>(() => metadataFactory),
            effectiveLogger.Logger);
    }

    private static Artist Artist() => new() { Id = 42, Name = "Kim Petras", Monitored = true };

    private static Album DownloadedAlbum(bool monitored = true) => new()
    {
        Id = 100,
        Title = "Feed the Beast",
        AlbumType = "Album",
        Monitored = monitored,
    };

    private static Album Single(int id, string title, bool monitored) => new()
    {
        Id = id,
        Title = title,
        AlbumType = "Single",
        Monitored = monitored,
    };

    private static Track Track(string title, int duration, string? mbid, int fileId) => new()
    {
        Title = title,
        Duration = duration,
        ForeignRecordingId = mbid,
        TrackFileId = fileId,
    };

    public class MetadataFactoryProxy : DispatchProxy
    {
        public List<MetadataDefinition> Definitions { get; set; } = new();

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            return method!.Name == "All" ? Definitions : throw new NotSupportedException(method.Name);
        }
    }

    private sealed class LookupArtistService : IArtistService
    {
        private readonly Artist? _artist;
        private readonly bool _throwOnLookup;

        public LookupArtistService(Artist? artist, bool throwOnLookup = false)
        {
            _artist = artist;
            _throwOnLookup = throwOnLookup;
        }

        public Artist GetArtist(int artistId)
        {
            if (_throwOnLookup || _artist == null || _artist.Id != artistId)
            {
                throw new InvalidOperationException($"Artist {artistId} not found");
            }

            return _artist;
        }

        public Artist GetArtistByMetadataId(int artistMetadataId)
        {
            if (_throwOnLookup)
            {
                throw new InvalidOperationException($"Artist for metadata {artistMetadataId} not found");
            }

            return GetArtist(_artist!.Id);
        }

        public List<Artist> GetAllArtists() => _artist == null ? new List<Artist>() : new List<Artist> { _artist };

        // Unused IArtistService members — throw for safety
        public List<Artist> GetArtists(IEnumerable<int> artistIds) => NotUsed<List<Artist>>();
        public Artist AddArtist(Artist newArtist, bool doRefresh) => NotUsed<Artist>();
        public List<Artist> AddArtists(List<Artist> newArtists, bool doRefresh) => NotUsed<List<Artist>>();
        public Artist FindById(string foreignArtistId) => NotUsed<Artist>();
        public Artist FindByName(string title) => NotUsed<Artist>();
        public Artist FindByNameInexact(string title) => NotUsed<Artist>();
        public List<Artist> GetCandidates(string title) => NotUsed<List<Artist>>();
        public void DeleteArtist(int artistId, bool deleteFiles, bool addImportListExclusion = false) => NotUsed();
        public void DeleteArtists(List<int> artistIds, bool deleteFiles, bool addImportListExclusion = false) => NotUsed();
        public Dictionary<int, List<int>> GetAllArtistsTags() => NotUsed<Dictionary<int, List<int>>>();
        public List<Artist> AllForTag(int tagId) => NotUsed<List<Artist>>();
        public Artist UpdateArtist(Artist artist, bool publishUpdatedEvent = true) => NotUsed<Artist>();
        public List<Artist> UpdateArtists(List<Artist> artist, bool useExistingRelativeFolder) => NotUsed<List<Artist>>();
        public Dictionary<int, string> AllArtistPaths() => NotUsed<Dictionary<int, string>>();
        public bool ArtistPathExists(string folder) => NotUsed<bool>();
        public void RemoveAddOptions(Artist artist) => NotUsed();

        private static T NotUsed<T>() => throw new NotSupportedException("Not used in focused eager unmonitor tests.");
        private static void NotUsed() => throw new NotSupportedException("Not used in focused eager unmonitor tests.");
    }

    private sealed class RecordingAlbumService : IAlbumService
    {
        private readonly List<Album> _albums;

        public RecordingAlbumService(params Album[] albums)
        {
            _albums = albums.ToList();
        }

        public bool ThrowOnSetAlbumMonitored { get; set; }
        public bool ThrowOnGetAlbum { get; set; }
        public bool ReturnNullOnGetAlbum { get; set; }
        public List<int> AlbumLookupIds { get; } = new();
        public List<int> ArtistAlbumLookupIds { get; } = new();
        public List<int> AllLibraryLookupCalls { get; } = new();
        public List<(int AlbumId, bool Monitored)> SetMonitoredCalls { get; } = new();

        public Album GetAlbum(int albumId)
        {
            AlbumLookupIds.Add(albumId);
            if (ThrowOnGetAlbum)
            {
                throw new InvalidOperationException("album lookup failed");
            }

            if (ReturnNullOnGetAlbum)
            {
                return null!;
            }

            return _albums.Single(a => a.Id == albumId);
        }

        public List<Album> GetAlbums(IEnumerable<int> albumIds)
        {
            var ids = albumIds.ToHashSet();
            return _albums.Where(a => ids.Contains(a.Id)).ToList();
        }

        public List<Album> GetAlbumsByArtist(int artistId)
        {
            ArtistAlbumLookupIds.Add(artistId);
            return _albums;
        }

        public List<Album> GetNextAlbumsByArtistMetadataId(IEnumerable<int> artistMetadataIds) => NotUsed<List<Album>>();
        public List<Album> GetLastAlbumsByArtistMetadataId(IEnumerable<int> artistMetadataIds) => NotUsed<List<Album>>();
        public List<Album> GetAlbumsByArtistMetadataId(int artistMetadataId) => NotUsed<List<Album>>();
        public List<Album> GetAlbumsForRefresh(int artistMetadataId, List<string> foreignIds) => NotUsed<List<Album>>();
        public Album AddAlbum(Album newAlbum, bool doRefresh) => NotUsed<Album>();
        public Album FindById(string foreignId) => NotUsed<Album>();
        public Album FindByTitle(int artistMetadataId, string title) => NotUsed<Album>();
        public Album FindByTitleInexact(int artistMetadataId, string title) => NotUsed<Album>();
        public List<Album> GetCandidates(int artistMetadataId, string title) => NotUsed<List<Album>>();
        public void DeleteAlbum(int albumId, bool deleteFiles, bool addImportListExclusion = false) => NotUsed();
        public List<Album> GetAllAlbums() => _albums.ToList();
        public Album UpdateAlbum(Album album) => NotUsed<Album>();

        public List<string>? Sequence { get; set; }

        public void SetAlbumMonitored(int albumId, bool monitored)
        {
            Sequence?.Add($"set-monitored:{albumId}:{monitored}");
            SetMonitoredCalls.Add((albumId, monitored));
            if (ThrowOnSetAlbumMonitored)
            {
                throw new InvalidOperationException("unmonitor failed");
            }

            var stored = _albums.FirstOrDefault(a => a.Id == albumId);
            if (stored != null)
            {
                stored.Monitored = monitored;
            }
        }

        public void SetMonitored(IEnumerable<int> ids, bool monitored)
        {
            foreach (var id in ids)
            {
                SetAlbumMonitored(id, monitored);
            }
        }

        public void UpdateLastSearchTime(List<Album> albums) => NotUsed();
        public NzbDrone.Core.Datastore.PagingSpec<Album> AlbumsWithoutFiles(NzbDrone.Core.Datastore.PagingSpec<Album> pagingSpec) => NotUsed<NzbDrone.Core.Datastore.PagingSpec<Album>>();
        public List<Album> AlbumsBetweenDates(DateTime start, DateTime end, bool includeUnmonitored) => NotUsed<List<Album>>();
        public List<Album> ArtistAlbumsBetweenDates(Artist artist, DateTime start, DateTime end, bool includeUnmonitored) => NotUsed<List<Album>>();
        public void InsertMany(List<Album> albums) => NotUsed();
        public void UpdateMany(List<Album> albums) => NotUsed();
        public void DeleteMany(List<Album> albums) => NotUsed();
        public void SetAddOptions(IEnumerable<Album> albums) => NotUsed();
        public Album FindAlbumByRelease(string albumReleaseId) => NotUsed<Album>();
        public Album FindAlbumByTrackId(int trackId) => NotUsed<Album>();

        public List<Album> GetArtistAlbumsWithFiles(Artist artist)
        {
            AllLibraryLookupCalls.Add(artist.Id);
            return _albums;
        }

        private static T NotUsed<T>() => throw new NotSupportedException("Not used in focused eager unmonitor tests.");
        private static void NotUsed() => throw new NotSupportedException("Not used in focused eager unmonitor tests.");
    }

    private sealed class RecordingTrackService : ITrackService
    {
        private readonly Dictionary<int, List<Track>> _tracksByAlbum = new();

        public bool ThrowOnGetTracksByAlbum { get; set; }
        public List<int> AlbumLookupIds { get; } = new();
        public List<int> ArtistLookupIds { get; } = new();

        public RecordingTrackService WithTracks(int albumId, params Track[] tracks)
        {
            _tracksByAlbum[albumId] = tracks.ToList();
            return this;
        }

        public Track GetTrack(int id) => NotUsed<Track>();
        public List<Track> GetTracks(IEnumerable<int> ids) => NotUsed<List<Track>>();

        public List<Track> GetTracksByArtist(int artistId)
        {
            ArtistLookupIds.Add(artistId);
            return _tracksByAlbum.Values.SelectMany(t => t).ToList();
        }

        public List<Track> GetTracksByAlbum(int albumId)
        {
            if (ThrowOnGetTracksByAlbum)
            {
                throw new InvalidOperationException("track lookup failed");
            }

            AlbumLookupIds.Add(albumId);
            return _tracksByAlbum.TryGetValue(albumId, out var tracks) ? tracks : new List<Track>();
        }

        public List<Track> GetTracksByRelease(int albumReleaseId) => NotUsed<List<Track>>();
        public List<Track> GetTracksByReleases(List<int> albumReleaseIds) => NotUsed<List<Track>>();
        public List<Track> GetTracksForRefresh(int albumReleaseId, List<string> foreignTrackIds) => NotUsed<List<Track>>();
        public List<Track> TracksWithFiles(int artistId) => _tracksByAlbum.Values.SelectMany(t => t).Where(t => t.HasFile).ToList();
        public List<Track> TracksWithoutFiles(int albumId) => GetTracksByAlbum(albumId).Where(t => !t.HasFile).ToList();
        public List<Track> GetTracksByFileId(int trackFileId) => NotUsed<List<Track>>();
        public List<Track> GetTracksByFileId(IEnumerable<int> trackFileIds) => NotUsed<List<Track>>();
        public void UpdateTrack(Track track) => NotUsed();
        public void InsertMany(List<Track> tracks) => NotUsed();
        public void UpdateMany(List<Track> tracks) => NotUsed();
        public void DeleteMany(List<Track> tracks) => NotUsed();
        public void SetFileIds(List<Track> tracks) => NotUsed();

        private static T NotUsed<T>() => throw new NotSupportedException("Not used in focused eager unmonitor tests.");
        private static void NotUsed() => throw new NotSupportedException("Not used in focused eager unmonitor tests.");
    }

    private sealed class RecordingHistoryRecorder : ICleanupHistoryRecorder
    {
        public bool ThrowOnRecord { get; set; }
        public bool FailUserRemonitor { get; set; }
        public List<(int ArtistId, int AlbumId, string Reason)> Unmonitors { get; } = new();
        public List<int> Reverted { get; } = new();
        public List<int> UserRemonitors { get; } = new();
        public List<Artist?> UserRemonitorArtists { get; } = new();
        public Dictionary<int, UnmonitorProvenance> Provenance { get; } = new();

        /// <summary>Records the order of history writes relative to other recorded actions.</summary>
        public List<string>? Sequence { get; set; }

        public UnmonitorProvenance GetProvenance(int albumId) =>
            Provenance.TryGetValue(albumId, out var provenance) ? provenance : UnmonitorProvenance.None;

        public bool RecordUserRemonitor(Artist? artist, Album single)
        {
            if (FailUserRemonitor)
            {
                return false;
            }

            UserRemonitors.Add(single.Id);
            UserRemonitorArtists.Add(artist);
            Provenance[single.Id] = UnmonitorProvenance.UserRemonitored;
            return true;
        }

        public bool RecordUnmonitor(Artist artist, Album single, string reason)
        {
            Sequence?.Add($"history:unmonitor:{single.Id}");
            if (ThrowOnRecord)
            {
                throw new InvalidOperationException("history write failed");
            }

            Unmonitors.Add((artist.Id, single.Id, reason));
            Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;
            return true;
        }

        public bool RecordUnmonitorReverted(Artist artist, Album single)
        {
            // A reverted unmonitor leaves no live Unmonitor row.
            Reverted.Add(single.Id);
            Unmonitors.RemoveAll(u => u.AlbumId == single.Id);
            Provenance[single.Id] = UnmonitorProvenance.None;
            return true;
        }

        public bool RecordProtectionCleared(Artist? artist, Album single, string reason)
        {
            Provenance[single.Id] = UnmonitorProvenance.None;
            return true;
        }

        public bool FilesCameFromCleanableGrab(int albumId, IReadOnlyCollection<int> trackFileIds, out string detail)
        {
            detail = "not-used";
            return false;
        }
    }

    private sealed class StubNotificationFactory : INotificationFactory
    {
        private readonly List<NotificationDefinition> _definitions;

        public StubNotificationFactory(List<NotificationDefinition> definitions) => _definitions = definitions;

        public List<NotificationDefinition> All() => _definitions;

        // Unused INotificationFactory members — throw for safety
        public List<INotification> GetAvailableProviders() => NotUsed<List<INotification>>();
        public bool Exists(int id) => NotUsed<bool>();
        public NotificationDefinition Find(int id) => NotUsed<NotificationDefinition>();
        public NotificationDefinition Get(int id) => NotUsed<NotificationDefinition>();
        public IEnumerable<NotificationDefinition> Get(IEnumerable<int> ids) => NotUsed<IEnumerable<NotificationDefinition>>();
        public NotificationDefinition Create(NotificationDefinition definition) => NotUsed<NotificationDefinition>();
        public void Update(NotificationDefinition definition) => NotUsed();
        public IEnumerable<NotificationDefinition> Update(IEnumerable<NotificationDefinition> definitions) => NotUsed<IEnumerable<NotificationDefinition>>();
        public void Delete(int id) => NotUsed();
        public void Delete(IEnumerable<int> ids) => NotUsed();
        public IEnumerable<NotificationDefinition> GetDefaultDefinitions() => NotUsed<IEnumerable<NotificationDefinition>>();
        public IEnumerable<NotificationDefinition> GetPresetDefinitions(NotificationDefinition providerDefinition) => NotUsed<IEnumerable<NotificationDefinition>>();
        public void SetProviderCharacteristics(NotificationDefinition definition) => NotUsed();
        public void SetProviderCharacteristics(INotification provider, NotificationDefinition definition) => NotUsed();
        public INotification GetInstance(NotificationDefinition definition) => NotUsed<INotification>();
        public FluentValidation.Results.ValidationResult Test(NotificationDefinition definition) => NotUsed<FluentValidation.Results.ValidationResult>();
        public object RequestAction(NotificationDefinition definition, string action, IDictionary<string, string> query) => NotUsed<object>();
        public List<NotificationDefinition> AllForTag(int tagId) => NotUsed<List<NotificationDefinition>>();
        public List<INotification> OnGrabEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnReleaseImportEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnUpgradeEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnRenameEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnArtistAddEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnArtistDeleteEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnAlbumDeleteEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnHealthIssueEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnHealthRestoredEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnDownloadFailureEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnImportFailureEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnTrackRetagEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();
        public List<INotification> OnApplicationUpdateEnabled(bool filterBlockedNotifications = true) => NotUsed<List<INotification>>();

        private static T NotUsed<T>() => throw new NotSupportedException("Not used in focused eager unmonitor tests.");
        private static void NotUsed() => throw new NotSupportedException("Not used in focused eager unmonitor tests.");
    }

    private sealed class TestLogger : IDisposable
    {
        private readonly LogFactory _factory;
        private readonly MemoryTarget _target;

        public TestLogger()
        {
            _factory = new LogFactory();
            _target = new MemoryTarget { Layout = "${level}|${message}" };
            var config = new LoggingConfiguration();
            config.AddRuleForAllLevels(_target);
            _factory.Configuration = config;
            Logger = _factory.GetLogger(Guid.NewGuid().ToString("N"));
        }

        public Logger Logger { get; }

        public List<string> InfoMessages
        {
            get
            {
                _factory.Flush();
                return _target.Logs.Where(log => log.StartsWith("Info|", StringComparison.Ordinal)).ToList();
            }
        }

        public List<string> DebugMessages
        {
            get
            {
                _factory.Flush();
                return _target.Logs.Where(log => log.StartsWith("Debug|", StringComparison.Ordinal)).ToList();
            }
        }

        public bool HasMessageContaining(string substring)
        {
            _factory.Flush();
            return _target.Logs.Any(log => log.Contains(substring, StringComparison.OrdinalIgnoreCase));
        }

        public bool HasLogAtLevel(string level, string substring)
        {
            _factory.Flush();
            return _target.Logs.Any(log =>
                log.StartsWith(level + "|", StringComparison.OrdinalIgnoreCase)
                && log.Contains(substring, StringComparison.OrdinalIgnoreCase));
        }

        public void Dispose()
        {
            _factory.Flush();
            _factory.Dispose();
        }
    }
}
