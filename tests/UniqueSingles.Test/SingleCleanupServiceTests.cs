using NLog;
using NLog.Config;
using NLog.Targets;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Plugins;
using Xunit;

namespace UniqueSingles.Test;

public partial class SingleCleanupServiceTests
{
    [Theory]
    [InlineData("Album")]
    [InlineData("EP")]
    public void CleanupSinglesForArtist_AlbumOrEpImport_CleansFullyRedundantMonitoredSingle(string importedType)
    {
        var artist = Artist();
        var importedAlbum = Album(100, "Imported", importedType);
        var redundantSingle = Album(200, "Hit Single", "Single");
        var albumService = new RecordingAlbumService(importedAlbum, redundantSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(importedAlbum.Id,
                Track("Exact", 180000, "mbid-1", fileId: 11),
                Track("Duration Match", 200000, "album-mbid-2", fileId: 12))
            .WithTracks(redundantSingle.Id,
                Track("Exact", 181000, "mbid-1", fileId: 21),
                Track("Duration Match", 201000, "single-mbid-2", fileId: 22));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(redundantSingle.Id, File(900, redundantSingle.Id, "/music/single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        service.CleanupSinglesForArtist(artist, importedAlbum);

        Assert.Equal(new[] { artist.Id }, albumService.ArtistAlbumLookupIds);
        Assert.Empty(albumService.AllLibraryLookupCalls);
        Assert.Contains((redundantSingle.Id, false), albumService.SetMonitoredCalls);
        Assert.False(redundantSingle.Monitored);
        Assert.Equal(new[] { redundantSingle.Id }, mediaFileService.AlbumLookupIds);
        Assert.Single(deleteMediaFiles.DeletedFiles);
        Assert.Equal(900, deleteMediaFiles.DeletedFiles[0].TrackFile.Id);
        Assert.Empty(trackService.ArtistLookupIds);
    }

    [Fact]
    public void CleanupSingleSelfCheck_RedundantImportedSingle_CleansItself()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var importedSingle = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, importedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "album-mbid", fileId: 11))
            .WithTracks(importedSingle.Id, Track("Song", 181000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(importedSingle.Id, File(901, importedSingle.Id, "/music/imported-single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        service.CleanupSingleSelfCheck(artist, importedSingle);

        Assert.Equal(new[] { artist.Id }, albumService.ArtistAlbumLookupIds);
        Assert.Contains((importedSingle.Id, false), albumService.SetMonitoredCalls);
        Assert.Single(deleteMediaFiles.DeletedFiles);
        Assert.Equal(importedSingle.Id, deleteMediaFiles.DeletedFiles[0].TrackFile.AlbumId);
    }

    [Fact]
    public void CleanupSingleSelfCheckWithOptions_RedundantImportedSingle_ReturnsCleanedCounts()
    {
        var artist = Artist();
        var comparisonEp = Album(100, "EP", "EP");
        var importedSingle = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(comparisonEp, importedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(comparisonEp.Id, Track("Song", 180000, "ep-mbid", fileId: 11))
            .WithTracks(importedSingle.Id, Track("Song", 181000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(importedSingle.Id, File(901, importedSingle.Id, "/music/imported-single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EP" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, importedSingle, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Equal(0, result.UnmonitorFailures);
        Assert.Equal(0, result.DeleteFailures);
        Assert.Contains((importedSingle.Id, false), albumService.SetMonitoredCalls);
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CleanupSingleSelfCheckWithOptions_UnsupportedImport_ReturnsSkippedCounts()
    {
        var artist = Artist();
        var importedAlbum = Album(200, "Album", "Album");
        var albumService = new RecordingAlbumService(importedAlbum);
        var trackService = new RecordingTrackService();
        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, importedAlbum, options);

        Assert.Equal(0, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Equal(0, result.UnmonitorFailures);
        Assert.Equal(0, result.DeleteFailures);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CleanupSingleSelfCheckWithOptions_Tier3Skip_DoesNotCountReviewNeeded()
    {
        var artist = Artist();
        var comparisonAlbum = Album(100, "Album", "Album");
        var importedSingle = Album(200, "Maybe Different Version", "Single");
        var logger = new RecordingLogger();
        var albumService = new RecordingAlbumService(comparisonAlbum, importedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(comparisonAlbum.Id, Track("Song", 220000, "album-mbid", fileId: 11))
            .WithTracks(importedSingle.Id, Track("Song", 180000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(importedSingle.Id, File(901, importedSingle.Id, "/music/tier3.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.Skip);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, importedSingle, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Contains(logger.DebugMessages, m => m.Contains("cleanup-skipped", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("cleanup-skipped", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("review-needed", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CleanupSingleSelfCheckWithOptions_SingleComparison_ExcludesImportedSingleFromOwnComparisonTracks()
    {
        var artist = Artist();
        var importedSingle = Album(200, "Self Match", "Single");
        var albumService = new RecordingAlbumService(importedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(importedSingle.Id, Track("Song", 180000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(importedSingle.Id, File(901, importedSingle.Id, "/music/imported-single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Single" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, importedSingle, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        // With no other comparison releases the track is unmatched, which logs a keep-exclusive
        // outcome; the summary counter now reports that same aggregate instead of skipped.
        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.KeepExclusive);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CleanupSinglesForArtist_UnmatchedSingle_DoesNotUnmonitorOrDelete()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Exclusive", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Album Song", 180000, "album-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Exclusive B Side", 190000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/exclusive.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        service.CleanupSinglesForArtist(artist, album);

        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(mediaFileService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CleanupSinglesForArtist_Tier3OnlySingle_LogsReviewAndDoesNotUnmonitorOrDelete()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Maybe Different Version", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 220000, "album-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/tier3.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        service.CleanupSinglesForArtist(artist, album);

        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(mediaFileService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.InfoMessages, m => m.Contains("review-needed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CleanupSinglesForArtist_UnmonitoredSingle_IsSkippedWithoutTrackLookupOrDelete()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Already Done", "Single", monitored: false);
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11));
        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        service.CleanupSinglesForArtist(artist, album);

        Assert.DoesNotContain(single.Id, trackService.AlbumLookupIds);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(mediaFileService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CleanupSingleSelfCheckWithOptions_AlreadyUnmonitored_ReturnsSkippedCountsAndReason()
    {
        var artist = Artist();
        var comparisonAlbum = Album(100, "Album", "Album");
        var importedSingle = Album(200, "Already Done", "Single", monitored: false);
        var logger = new RecordingLogger();
        var albumService = new RecordingAlbumService(comparisonAlbum, importedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(comparisonAlbum.Id, Track("Song", 180000, "album-mbid", fileId: 11));
        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, importedSingle, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Equal(0, result.UnmonitorFailures);
        Assert.Equal(0, result.DeleteFailures);
        Assert.DoesNotContain(importedSingle.Id, trackService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=already-unmonitored", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("reason=already-unmonitored", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CleanupSinglesForArtist_SingleWithNoDownloadedTracks_Tier1Match_Unmonitors()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Not Downloaded", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "mbid", fileId: 0));
        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        service.CleanupSinglesForArtist(artist, album);

        // With new Tier-1 behavior, single should be unmonitored (exact MBID match)
        Assert.Contains((single.Id, false), albumService.SetMonitoredCalls);
        Assert.Empty(mediaFileService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles); // No files to delete
    }

    [Fact]
    public void CleanupSingleSelfCheckWithOptions_NoDownloadedTracks_ReturnsSkippedCountsAndReason()
    {
        var artist = Artist();
        var comparisonAlbum = Album(100, "Album", "Album");
        var importedSingle = Album(200, "Not Downloaded", "Single");
        var logger = new RecordingLogger();
        var albumService = new RecordingAlbumService(comparisonAlbum, importedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(comparisonAlbum.Id, Track("Song", 180000, "album-mbid", fileId: 11))
            // Exclusive track: a Tier-1/Tier-2 match would now be unmonitored (see the Tier-2 no-files tests).
            .WithTracks(importedSingle.Id, Track("Exclusive Song", 180000, "single-mbid", fileId: 0));
        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, importedSingle, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Equal(0, result.UnmonitorFailures);
        Assert.Equal(0, result.DeleteFailures);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(mediaFileService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        // Eager is on by default, so the Tier-1/Tier-2 check ran and failed; the reason says so.
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=no-downloaded-single-tracks-not-tier1-or-tier2", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("reason=no-downloaded-single-tracks-not-tier1-or-tier2", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CleanupSingleSelfCheckWithOptions_NoDownloadedTracks_EagerOff_ReasonNamesTier1Only()
    {
        var artist = Artist();
        var comparisonAlbum = Album(100, "Album", "Album");
        var importedSingle = Album(200, "Not Downloaded", "Single");
        var logger = new RecordingLogger();
        var albumService = new RecordingAlbumService(comparisonAlbum, importedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(comparisonAlbum.Id, Track("Song", 180000, "album-mbid", fileId: 11))
            .WithTracks(importedSingle.Id, Track("Exclusive Song", 180000, "single-mbid", fileId: 0));
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles(), logger);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly, eagerUnmonitorRedundantSingles: false);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, importedSingle, options);

        Assert.Equal(1, result.Skipped);
        Assert.Empty(albumService.SetMonitoredCalls);
        // Only the Tier-1 check runs with eager off, so the Tier-1-only wording stays accurate.
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=no-downloaded-single-tracks-not-tier1|", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.DebugMessages, m => m.Contains("not-tier1-or-tier2", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("reason=no-downloaded-single-tracks-not-tier1", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CleanupSinglesForArtist_UnmonitorFailure_SkipsDeleteAndDoesNotThrow()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single)
        {
            ThrowOnSetAlbumMonitored = true,
        };
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/would-delete.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var exception = Record.Exception(() => service.CleanupSinglesForArtist(artist, album));

        Assert.Null(exception);
        Assert.True(single.Monitored);
        Assert.Empty(mediaFileService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.WarnMessages, m => m.Contains("unmonitor failure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CleanupSinglesForArtist_DeleteFailure_IsLoggedAndSwallowedAfterUnmonitor()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/delete-fails.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles { ThrowOnDelete = true };
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var exception = Record.Exception(() => service.CleanupSinglesForArtist(artist, album));

        Assert.Null(exception);
        Assert.False(single.Monitored);
        Assert.Single(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.WarnMessages, m => m.Contains("delete failure", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CleanupSinglesForArtist_FolderCleanup_RunsOnlyAfterAllAudioDeleted(bool deleteFails, bool expectFolderCleanup)
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/Artist/Single/(2024) Single/01 Song.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles { ThrowOnDelete = deleteFails };
        var folderCleanup = new RecordingFolderCleanup();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, folderCleanup: folderCleanup);

        service.CleanupSinglesForArtist(artist, album);

        if (expectFolderCleanup)
        {
            var call = Assert.Single(folderCleanup.Calls);
            Assert.Equal(single.Id, call.SingleId);
            Assert.Equal(new List<int> { 901 }, call.FileIds);
        }
        else
        {
            Assert.Empty(folderCleanup.Calls);
        }
    }

    [Fact]
    public void ScanArtistWithOptions_SweepsStrandedFoldersWithTheArtistsAlbums()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var doneSingle = Album(200, "Already Done", "Single", monitored: false);
        var albumService = new RecordingAlbumService(album, doneSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(doneSingle.Id, Track("Song", 180000, "mbid", fileId: 0));
        var folderCleanup = new RecordingFolderCleanup();
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles(), folderCleanup: folderCleanup);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        service.ScanArtistWithOptions(artist, options);

        var sweep = Assert.Single(folderCleanup.Sweeps);
        Assert.Equal(artist.Id, sweep.ArtistId);
        Assert.Equal(new List<int> { 100, 200 }, sweep.AlbumIds.OrderBy(id => id).ToList());
    }

    // ============================================================
    // New methods with options
    // ============================================================

    [Fact]
    public void CleanupWithOptions_CustomDurationTolerance_AffectsMatching()
    {
        var artist = Artist();
        var importedAlbum = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(importedAlbum, single);
        var trackService = new RecordingTrackService()
            .WithTracks(importedAlbum.Id,
                Track("Song", 200000, "album-mbid", fileId: 11))
            .WithTracks(single.Id,
                Track("Song", 250000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        // Default tolerance (3000ms) should NOT match (diff = 50000ms)
        var defaultOptions = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        var defaultResult = service.CleanupWithOptions(artist, importedAlbum, defaultOptions);

        Assert.Equal(1, defaultResult.CandidatesChecked);
        Assert.Equal(0, defaultResult.Cleaned);
        Assert.Equal(1, defaultResult.Skipped);
        Assert.Empty(deleteMediaFiles.DeletedFiles);

        // 50000ms tolerance should match
        var tolerantOptions = new SingleCleanupOptions(50000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        var tolerantResult = service.CleanupWithOptions(artist, importedAlbum, tolerantOptions);

        Assert.Equal(1, tolerantResult.CandidatesChecked);
        Assert.Equal(1, tolerantResult.Cleaned);
        Assert.Equal(0, tolerantResult.Skipped);
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CleanupWithOptions_ReleaseTypeFiltering_OnlyComparesConfiguredTypes()
    {
        // First artist - album only
        var artist1 = Artist(1);
        var importedAlbum1 = Album(100, "Album", "Album");
        var single1 = Album(200, "Single 1", "Single");
        var albumService1 = new RecordingAlbumService(importedAlbum1, single1);
        var trackService1 = new RecordingTrackService()
            .WithTracks(importedAlbum1.Id,
                Track("Song", 180000, "album-mbid", fileId: 11))
            .WithTracks(single1.Id,
                Track("Song", 181000, "single1-mbid", fileId: 21));
        var mediaFileService1 = new RecordingMediaFileService()
            .WithFiles(single1.Id, File(901, single1.Id, "/music/single1.flac"));
        var deleteMediaFiles1 = new RecordingDeleteMediaFiles();
        var service1 = Service(albumService1, trackService1, mediaFileService1, deleteMediaFiles1);

        // Only Album configured → should match because Album has track
        var albumOnlyOptions = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);
        var albumOnlyResult = service1.CleanupWithOptions(artist1, importedAlbum1, albumOnlyOptions);

        Assert.Equal(1, albumOnlyResult.Cleaned);
        Assert.Single(deleteMediaFiles1.DeletedFiles);

        // Second artist - EP only
        var artist2 = Artist(2);
        var importedEp = Album(101, "EP", "EP");
        var single2 = Album(201, "Single 2", "Single");
        var albumService2 = new RecordingAlbumService(importedEp, single2);
        var trackService2 = new RecordingTrackService()
            .WithTracks(importedEp.Id,
                Track("Song", 180000, "ep-mbid", fileId: 12))
            .WithTracks(single2.Id,
                Track("Song", 181000, "single2-mbid", fileId: 22));
        var mediaFileService2 = new RecordingMediaFileService()
            .WithFiles(single2.Id, File(902, single2.Id, "/music/single2.flac"));
        var deleteMediaFiles2 = new RecordingDeleteMediaFiles();
        var service2 = Service(albumService2, trackService2, mediaFileService2, deleteMediaFiles2);

        // Only EP configured → should match because EP has track
        var epOnlyOptions = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EP" }, Tier3Action.FlagOnly);
        var epOnlyResult = service2.CleanupWithOptions(artist2, importedEp, epOnlyOptions);

        Assert.Equal(1, epOnlyResult.Cleaned);
        Assert.Single(deleteMediaFiles2.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_ReturnsAccurateCounts()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var redundantSingle = Album(200, "Hit", "Single");
        var unmatchedSingle = Album(201, "Exclusive", "Single");
        var albumService = new RecordingAlbumService(album, redundantSingle, unmatchedSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Hit", 180000, "album-mbid", fileId: 11))
            .WithTracks(redundantSingle.Id,
                Track("Hit", 181000, "single-mbid", fileId: 21))
            .WithTracks(unmatchedSingle.Id,
                Track("Exclusive", 190000, "single-mbid", fileId: 22));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(redundantSingle.Id, File(901, redundantSingle.Id, "/music/hit.flac"))
            .WithFiles(unmatchedSingle.Id, File(902, unmatchedSingle.Id, "/music/exclusive.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(2, result.CandidatesChecked); // 2 singles checked
        Assert.Equal(1, result.Cleaned); // 1 redundant single cleaned
        Assert.Equal(0, result.Skipped); // exclusive keep is its own aggregate, not skipped
        Assert.Equal(1, result.KeepExclusive); // 1 unmatched single kept for exclusive content
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Equal(0, result.UnmonitorFailures);
        Assert.Equal(0, result.DeleteFailures);
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_Tier3Only_ReviewNeededCounted()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var tier3Single = Album(200, "Maybe Different Version", "Single");
        var albumService = new RecordingAlbumService(album, tier3Single);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Song", 220000, "album-mbid", fileId: 11))
            .WithTracks(tier3Single.Id,
                Track("Song", 180000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(tier3Single.Id, File(901, tier3Single.Id, "/music/tier3.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(1, result.ReviewNeeded);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.InfoMessages, m => m.Contains("review-needed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ScanArtistWithOptions_UnmonitoredSingle_SkippedWithoutDelete()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var unmonitoredSingle = Album(200, "Already Done", "Single", monitored: false);
        var albumService = new RecordingAlbumService(album, unmonitoredSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(unmonitoredSingle.Id,
                Track("Song", 180000, "mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Empty(mediaFileService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_Idempotent_SecondRunReturnsZeroCleaned()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var redundantSingle = Album(200, "Hit", "Single");
        var albumService = new RecordingAlbumService(album, redundantSingle);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Hit", 180000, "album-mbid", fileId: 11))
            .WithTracks(redundantSingle.Id,
                Track("Hit", 181000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(redundantSingle.Id, File(901, redundantSingle.Id, "/music/hit.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);

        // First run
        var firstResult = service.ScanArtistWithOptions(artist, options);
        Assert.Equal(1, firstResult.Cleaned);
        Assert.Equal(1, firstResult.CandidatesChecked);
        Assert.Single(deleteMediaFiles.DeletedFiles);

        // Second run - single is now unmonitored, should skip
        var secondResult = service.ScanArtistWithOptions(artist, options);
        Assert.Equal(1, secondResult.CandidatesChecked);
        Assert.Equal(0, secondResult.Cleaned);
        Assert.Equal(1, secondResult.Skipped);
        // Only one delete call (from first run)
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_UnmonitorFailure_CountsCorrectly()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single)
        {
            ThrowOnSetAlbumMonitored = true,
        };
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id,
                Track("Song", 180000, "mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/would-delete.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.UnmonitorFailures);
        Assert.Equal(0, result.DeleteFailures);
        Assert.True(single.Monitored);
        Assert.Empty(mediaFileService.AlbumLookupIds);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.WarnMessages, m => m.Contains("unmonitor failure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ScanArtistWithOptions_DeleteFailure_CountsCorrectly()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id,
                Track("Song", 180000, "mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/delete-fails.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles { ThrowOnDelete = true };
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned); // Unmonitored successfully
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.UnmonitorFailures);
        Assert.Equal(1, result.DeleteFailures);
        Assert.False(single.Monitored);
        Assert.Single(deleteMediaFiles.DeletedFiles); // Unmonitor attempt logged
        Assert.Contains(logger.WarnMessages, m => m.Contains("reason=delete-failed", StringComparison.OrdinalIgnoreCase));
    }

    // ============================================================
    // AutoClean tests
    // ============================================================

    [Fact]
    public void ScanArtistWithOptions_AutoClean_Tier3OnlyMatch_ProceedsToCleanup()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var tier3Single = Album(200, "Maybe Different Version", "Single");
        var albumService = new RecordingAlbumService(album, tier3Single);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Song", 220000, "album-mbid", fileId: 11))
            .WithTracks(tier3Single.Id,
                Track("Song", 180000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(tier3Single.Id, File(901, tier3Single.Id, "/music/tier3.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.AutoClean);
        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.False(tier3Single.Monitored);
        Assert.Single(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.InfoMessages, m => m.Contains("cleanup-approved", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ScanArtistWithOptions_AutoClean_NoMatchTrack_StillSkipped()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Mixed Match", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Song", 180000, "album-mbid", fileId: 11),
                Track("Other Song", 200000, "album-mbid-2", fileId: 12))
            .WithTracks(single.Id,
                Track("Song", 220000, "single-mbid", fileId: 21),    // Tier3: title match, duration mismatch
                Track("Exclusive Track", 190000, "single-mbid-2", fileId: 22)); // NoMatch: no title match
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/mixed.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.AutoClean);
        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        // The exclusive track keeps the release; this is a keep-exclusive outcome (its own
        // aggregate) rather than a plain skip, matching its outcome=keep-exclusive line.
        Assert.Equal(0, result.Skipped);
        Assert.Equal(1, result.KeepExclusive);
        Assert.True(single.Monitored);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_AutoClean_UnmonitorFailure_ReturnsUnmonitorFailure()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var tier3Single = Album(200, "Maybe Different Version", "Single");
        var albumService = new RecordingAlbumService(album, tier3Single)
        {
            ThrowOnSetAlbumMonitored = true,
        };
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Song", 220000, "album-mbid", fileId: 11))
            .WithTracks(tier3Single.Id,
                Track("Song", 180000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(tier3Single.Id, File(901, tier3Single.Id, "/music/tier3.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.AutoClean);
        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.UnmonitorFailures);
        Assert.True(tier3Single.Monitored);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_AutoClean_FlagOnlyBehavior_UnchangedRegression()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var tier3Single = Album(200, "Maybe Different Version", "Single");
        var albumService = new RecordingAlbumService(album, tier3Single);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Song", 220000, "album-mbid", fileId: 11))
            .WithTracks(tier3Single.Id,
                Track("Song", 180000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(tier3Single.Id, File(901, tier3Single.Id, "/music/tier3.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);

        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);
        var result = service.ScanArtistWithOptions(artist, options);

        // Existing FlagOnly behavior: Tier3 → review-needed, skipped, no cleanup
        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(1, result.ReviewNeeded);
        Assert.True(tier3Single.Monitored);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.InfoMessages, m => m.Contains("review-needed", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Cleanup_ExclusiveContentTakesPrecedenceOverTitleOnlyReview(bool viaImport, bool duplicateAside)
    {
        using var audio = new SyntheticAudioFiles();
        var sourcePath = audio.Create("source.wav");
        var candidatePath = audio.Create("candidate.wav");
        var artist = Artist();
        var album = Album(100, "Retained album", "Album");
        var single = Album(200, "A-side and exclusive B-side", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("A-side", 220000, "album-a", 11))
            .WithTracks(single.Id,
                Track("A-side", duplicateAside ? 220000 : 180000, "single-a", 21),
                Track("Exclusive B-side", 190000, "single-b", 22));
        using var logger = new RecordingLogger();
        var media = new RecordingMediaFileService()
            .WithFiles(album.Id, File(11, album.Id, sourcePath))
            .WithFiles(single.Id, File(21, single.Id, candidatePath));
        var deletes = new RecordingDeleteMediaFiles { DeleteSyntheticFiles = true };
        var service = Service(albumService, trackService, media, deletes, logger);
        var options = new SingleCleanupOptions(3000, new HashSet<string> { "Album" }, Tier3Action.FlagOnly);

        var result = viaImport
            ? service.CleanupWithOptions(artist, album, options)
            : service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Skipped); // exclusive keep is its own aggregate, not skipped
        Assert.Equal(1, result.KeepExclusive);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Equal(0, result.Cleaned);
        Assert.True(single.Monitored);
        Assert.True(album.Monitored);
        Assert.True(System.IO.File.Exists(sourcePath));
        Assert.True(System.IO.File.Exists(candidatePath));
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(deletes.DeletedFiles);
        Assert.Contains(logger.DebugMessages, m => m.Contains("keep-exclusive") && m.Contains("singleId=200"));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("keep-exclusive"));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("review-needed"));
        Assert.DoesNotContain(logger.DebugMessages, m => m.Contains("review-needed"));
        Assert.Contains(logger.DebugMessages, m => m.Contains(duplicateAside ? "Tier2_TitleDuration" : "Tier3_TitleOnly") && m.Contains("A-side"));
        Assert.Contains(logger.DebugMessages, m => m.Contains("Exclusive B-side") && m.Contains("NoMatch"));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("track-evidence"));
    }

    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(true, 1, false)]
    [InlineData(false, 2, false)]
    [InlineData(true, 2, false)]
    [InlineData(false, 2, true)]
    [InlineData(true, 2, true)]
    public void Cleanup_FinalReleaseOutcomeAgreesWithCountsAndRetainsSource(bool viaImport, int trackCount, bool redundant)
    {
        using var audio = new SyntheticAudioFiles();
        var artist = Artist();
        var album = Album(100, "Retained album", "Album");
        var single = Album(200, "Candidate", "Single");
        var albums = new RecordingAlbumService(album, single);
        var tracks = new RecordingTrackService();
        var sourceTracks = new List<Track>();
        var candidateTracks = new List<Track>();
        var media = new RecordingMediaFileService();
        var sourceFiles = new List<TrackFile>();
        var candidateFiles = new List<TrackFile>();
        for (var i = 0; i < trackCount; i++)
        {
            var source = Track($"Song {i}", 220000, $"source-{i}", 11 + i);
            source.Id = 101 + i;
            source.AlbumId = album.Id;
            sourceTracks.Add(source);
            var candidate = Track($"Song {i}", redundant ? 220000 : 180000, $"candidate-{i}", 21 + i);
            candidate.Id = 201 + i;
            candidate.AlbumId = single.Id;
            candidateTracks.Add(candidate);
            sourceFiles.Add(File(source.TrackFileId, album.Id, audio.Create($"source-{i}.wav")));
            candidateFiles.Add(File(candidate.TrackFileId, single.Id, audio.Create($"candidate-{i}.wav")));
        }

        tracks.WithTracks(album.Id, sourceTracks.ToArray()).WithTracks(single.Id, candidateTracks.ToArray());
        media.WithFiles(album.Id, sourceFiles.ToArray()).WithFiles(single.Id, candidateFiles.ToArray());
        var deletes = new RecordingDeleteMediaFiles { DeleteSyntheticFiles = true };
        using var logger = new RecordingLogger();
        var service = Service(albums, tracks, media, deletes, logger);
        var options = new SingleCleanupOptions(3000, new HashSet<string> { "Album" }, Tier3Action.FlagOnly);

        var result = viaImport
            ? service.CleanupWithOptions(artist, album, options)
            : service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(redundant ? 1 : 0, result.Cleaned);
        Assert.Equal(redundant ? 0 : 1, result.Skipped);
        Assert.Equal(redundant ? 0 : 1, result.ReviewNeeded);
        Assert.Equal(!redundant, single.Monitored);
        Assert.True(album.Monitored);
        Assert.All(sourceFiles, f => Assert.True(System.IO.File.Exists(f.Path)));
        Assert.All(candidateFiles, f => Assert.Equal(!redundant, System.IO.File.Exists(f.Path)));
        Assert.Equal(redundant ? trackCount : 0, deletes.DeletedFiles.Count);
        Assert.Equal(redundant ? 0 : 1, logger.InfoMessages.Count(m => m.Contains("review-needed")));
        Assert.Contains(logger.InfoMessages, m => m.Contains(redundant ? "cleanup-approved" : "outcome=unresolved-review") && m.Contains("singleId=200"));
        Assert.True(logger.InfoMessages.Any(m => m.Contains("trackId=201") && m.Contains("matchedAlbumId=100") && m.Contains("matchedTrackId=101")), string.Join("\n", logger.InfoMessages));
    }

    private sealed class SyntheticAudioFiles : IDisposable
    {
        private readonly string _directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "uniquesingles-" + Guid.NewGuid().ToString("N"));

        public string Create(string name)
        {
            System.IO.Directory.CreateDirectory(_directory);
            var path = System.IO.Path.Combine(_directory, name);
            using var writer = new System.IO.BinaryWriter(System.IO.File.Create(path));
            // Valid mono 16-bit PCM WAVE: 80 synthetic samples at 8 kHz.
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(196);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(8000);
            writer.Write(16000);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            writer.Write(160);
            for (var i = 0; i < 80; i++)
            {
                writer.Write((short)(i % 8 * 100));
            }

            return path;
        }

        public void Dispose() => System.IO.Directory.Delete(_directory, true);
    }

    private static SingleCleanupService Service(
        RecordingAlbumService albumService,
        RecordingTrackService trackService,
        RecordingMediaFileService mediaFileService,
        RecordingDeleteMediaFiles deleteMediaFiles,
        RecordingLogger? logger = null,
        RecordingHistoryRecorder? historyRecorder = null,
        StubInFlightProbe? inFlightProbe = null,
        RecordingFolderCleanup? folderCleanup = null)
    {
        var loggerHarness = logger ?? new RecordingLogger();
        return new SingleCleanupService(
            albumService,
            trackService,
            mediaFileService,
            deleteMediaFiles,
            historyRecorder ?? new RecordingHistoryRecorder(),
            inFlightProbe ?? new StubInFlightProbe(),
            folderCleanup ?? new RecordingFolderCleanup(),
            loggerHarness.Logger);
    }

    internal sealed class RecordingFolderCleanup : ISingleFolderCleanup
    {
        public List<(int SingleId, List<int> FileIds)> Calls { get; } = new();

        public List<(int ArtistId, List<int> AlbumIds)> Sweeps { get; } = new();

        public void RemoveLeftovers(Artist artist, Album single, IReadOnlyCollection<TrackFile> deletedFiles)
        {
            Calls.Add((single.Id, deletedFiles.Select(f => f.Id).ToList()));
        }

        public void SweepStrandedFolders(Artist artist, IReadOnlyCollection<Album> albums)
        {
            Sweeps.Add((artist.Id, albums.Select(a => a.Id).ToList()));
        }
    }

    private static Artist Artist() => new() { Id = 42, Name = "Test Artist" };

    private static Artist Artist(int id) => new() { Id = id, Name = $"Test Artist {id}" };

    private static Album Album(int id, string title, string type, bool monitored = true) => new()
    {
        Id = id,
        Title = title,
        AlbumType = type,
        Monitored = monitored,
    };

    private static Track Track(string title, int duration, string mbid, int fileId) => new()
    {
        Title = title,
        Duration = duration,
        ForeignRecordingId = mbid,
        TrackFileId = fileId,
    };

    private static TrackFile File(int id, int albumId, string path) => new()
    {
        Id = id,
        AlbumId = albumId,
        Path = path,
    };

    private static T NotUsed<T>() => throw new NotSupportedException("Not used in focused cleanup tests.");

    private static void NotUsed() => throw new NotSupportedException("Not used in focused cleanup tests.");

    private sealed class RecordingAlbumService : IAlbumService
    {
        private readonly List<Album> _albums;

        public RecordingAlbumService(params Album[] albums)
        {
            _albums = albums.ToList();
        }

        public Action? BeforeArtistLookup { get; set; }
        public Action? AfterUnmonitor { get; set; }
        public bool ThrowOnSetAlbumMonitored { get; set; }
        public List<int> ArtistAlbumLookupIds { get; } = new();
        public List<int> AllLibraryLookupCalls { get; } = new();
        public List<(int AlbumId, bool Monitored)> SetMonitoredCalls { get; } = new();

        public Album GetAlbum(int albumId)
        {
            AllLibraryLookupCalls.Add(albumId);
            return _albums.Single(a => a.Id == albumId);
        }

        public List<Album> GetAlbums(IEnumerable<int> albumIds)
        {
            var ids = albumIds.ToHashSet();
            return _albums.Where(a => ids.Contains(a.Id)).ToList();
        }

        public List<Album> GetAlbumsByArtist(int artistId)
        {
            BeforeArtistLookup?.Invoke();
            ArtistAlbumLookupIds.Add(artistId);
            // A snapshot, like a repository read: later swaps and removals never mutate a list
            // a caller is already iterating.
            return _albums.ToList();
        }

        /// <summary>Replaces the stored album with a distinct instance, like a repository re-read.</summary>
        public void ReplaceAlbum(Album fresh)
        {
            var index = _albums.FindIndex(a => a.Id == fresh.Id);
            _albums[index] = fresh;
        }

        public void RemoveAlbum(int albumId) => _albums.RemoveAll(a => a.Id == albumId);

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
            AfterUnmonitor?.Invoke();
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

        public void InsertMany(List<Album> albums) => _albums.AddRange(albums);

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
    }

    private sealed class RecordingTrackService : ITrackService
    {
        private readonly Dictionary<int, List<Track>> _tracksByAlbum = new();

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
            AlbumLookupIds.Add(albumId);
            return _tracksByAlbum.TryGetValue(albumId, out var tracks) ? tracks : new List<Track>();
        }

        public List<Track> GetTracksByRelease(int albumReleaseId) => NotUsed<List<Track>>();

        public List<Track> GetTracksByReleases(List<int> albumReleaseIds) => NotUsed<List<Track>>();

        public List<Track> GetTracksForRefresh(int albumReleaseId, List<string> foreignTrackIds) => NotUsed<List<Track>>();

        public List<Track> TracksWithFiles(int artistId) => _tracksByAlbum.Values.SelectMany(t => t).Where(t => t.HasFile).ToList();

        public List<Track> TracksWithoutFiles(int albumId) => GetTracksByAlbum(albumId).Where(t => !t.HasFile).ToList();

        public List<Track> GetTracksByFileId(int trackFileId) => _tracksByAlbum.Values.SelectMany(t => t).Where(t => t.TrackFileId == trackFileId).ToList();

        public List<Track> GetTracksByFileId(IEnumerable<int> trackFileIds)
        {
            var ids = trackFileIds.ToHashSet();
            return _tracksByAlbum.Values.SelectMany(t => t).Where(t => ids.Contains(t.TrackFileId)).ToList();
        }

        public void UpdateTrack(Track track) => NotUsed();

        public void InsertMany(List<Track> tracks) => NotUsed();

        public void UpdateMany(List<Track> tracks) => NotUsed();

        public void DeleteMany(List<Track> tracks) => NotUsed();

        public void SetFileIds(List<Track> tracks) => NotUsed();
    }

    private sealed class RecordingMediaFileService : IMediaFileService
    {
        private readonly Dictionary<int, List<TrackFile>> _filesByAlbum = new();

        public List<int> AlbumLookupIds { get; } = new();

        public RecordingMediaFileService WithFiles(int albumId, params TrackFile[] files)
        {
            _filesByAlbum[albumId] = files.ToList();
            return this;
        }

        public TrackFile Add(TrackFile trackFile)
        {
            WithFiles(trackFile.AlbumId, GetFilesByAlbum(trackFile.AlbumId).Append(trackFile).ToArray());
            return trackFile;
        }

        public void AddMany(List<TrackFile> trackFiles)
        {
            foreach (var trackFile in trackFiles)
            {
                Add(trackFile);
            }
        }

        public void Update(TrackFile trackFile) => NotUsed();

        public void Update(List<TrackFile> trackFile) => NotUsed();

        public void Delete(TrackFile trackFile, DeleteMediaFileReason reason)
        {
            if (_filesByAlbum.TryGetValue(trackFile.AlbumId, out var files))
            {
                files.RemoveAll(f => f.Id == trackFile.Id);
            }
        }

        public void DeleteMany(List<TrackFile> trackFiles, DeleteMediaFileReason reason)
        {
            foreach (var trackFile in trackFiles)
            {
                Delete(trackFile, reason);
            }
        }

        public List<TrackFile> GetFilesByArtist(int artistId) => NotUsed<List<TrackFile>>();

        public List<TrackFile> GetFilesByAlbum(int albumId)
        {
            AlbumLookupIds.Add(albumId);
            return _filesByAlbum.TryGetValue(albumId, out var files) ? files : new List<TrackFile>();
        }

        public List<TrackFile> GetFilesByRelease(int releaseId) => NotUsed<List<TrackFile>>();

        public List<TrackFile> GetUnmappedFiles() => new();

        public List<System.IO.Abstractions.IFileInfo> FilterUnchangedFiles(List<System.IO.Abstractions.IFileInfo> files, FilterFilesType filter) => files;

        public TrackFile Get(int id)
        {
            return _filesByAlbum.Values.SelectMany(f => f).Single(f => f.Id == id);
        }

        public List<TrackFile> Get(IEnumerable<int> ids)
        {
            var requested = ids.ToHashSet();
            return _filesByAlbum.Values.SelectMany(f => f).Where(f => requested.Contains(f.Id)).ToList();
        }

        public List<TrackFile> GetFilesWithBasePath(string path)
        {
            return _filesByAlbum.Values.SelectMany(f => f)
                .Where(f => f.Path.StartsWith(path, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public List<TrackFile> GetFileWithPath(List<string> path)
        {
            var requested = path.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return _filesByAlbum.Values.SelectMany(f => f).Where(f => requested.Contains(f.Path)).ToList();
        }

        public TrackFile GetFileWithPath(string path)
        {
            return _filesByAlbum.Values.SelectMany(f => f).Single(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase));
        }

        public void UpdateMediaInfo(List<TrackFile> trackFiles) => NotUsed();
    }

    private sealed class RecordingDeleteMediaFiles : IDeleteMediaFiles
    {
        public bool ThrowOnDelete { get; set; }
        public bool DeleteSyntheticFiles { get; set; }

        /// <summary>
        /// Runs inside the destructive delete call, after the final revalidation check but before
        /// the file is removed — the exact externally-mutable window the delete guard must close.
        /// </summary>
        public Action<TrackFile>? BeforeDelete { get; set; }

        /// <summary>Runs at the end of the destructive delete call, after the file is removed.</summary>
        public Action<TrackFile>? AfterDelete { get; set; }

        public List<(Artist Artist, TrackFile TrackFile)> DeletedFiles { get; } = new();

        public void DeleteTrackFile(Artist artist, TrackFile trackFile)
        {
            BeforeDelete?.Invoke(trackFile);
            DeletedFiles.Add((artist, trackFile));
            if (ThrowOnDelete)
            {
                throw new InvalidOperationException("delete failed");
            }

            if (DeleteSyntheticFiles)
            {
                System.IO.File.Delete(trackFile.Path);
            }

            AfterDelete?.Invoke(trackFile);
        }

        public void DeleteTrackFile(TrackFile trackFile, string subfolder = "") => NotUsed();
    }

    internal sealed class RecordingHistoryRecorder : ICleanupHistoryRecorder
    {
        public bool ThrowOnRecord { get; set; }
        public bool FailRecord { get; set; }
        public List<(int ArtistId, int AlbumId, string Reason)> Unmonitors { get; } = new();
        public List<int> Reverted { get; } = new();
        public List<int> UserRemonitors { get; } = new();
        public List<(Artist? Artist, int AlbumId, string Reason)> ProtectionClears { get; } = new();
        public Dictionary<int, UnmonitorProvenance> Provenance { get; } = new();

        /// <summary>Albums whose current files all came from grabs the leak backstop may clean.</summary>
        public HashSet<int> CleanableGrabAlbumIds { get; } = new();
        public List<(int AlbumId, IReadOnlyCollection<int> FileIds)> GrabChecks { get; } = new();

        /// <summary>Runs after each FilesCameFromCleanableGrab result is decided, with its 1-based call number.</summary>
        public Action<int>? OnGrabCheck { get; set; }

        /// <summary>Records the order of history writes relative to other recorded actions.</summary>
        public List<string>? Sequence { get; set; }

        public UnmonitorProvenance GetProvenance(int albumId) =>
            Provenance.TryGetValue(albumId, out var provenance) ? provenance : UnmonitorProvenance.None;

        public bool RecordUserRemonitor(Artist? artist, Album single)
        {
            UserRemonitors.Add(single.Id);
            return true;
        }

        public bool RecordProtectionCleared(Artist? artist, Album single, string reason)
        {
            if (ThrowOnRecord)
            {
                throw new InvalidOperationException("history insert failed");
            }

            if (FailRecord)
            {
                return false;
            }

            ProtectionClears.Add((artist, single.Id, reason ?? string.Empty));
            Provenance[single.Id] = UnmonitorProvenance.None;
            return true;
        }

        public bool RecordUnmonitor(Artist artist, Album single, string reason)
        {
            Sequence?.Add($"history:unmonitor:{single.Id}");
            if (ThrowOnRecord)
            {
                throw new InvalidOperationException("history insert failed");
            }

            if (FailRecord)
            {
                return false;
            }

            Unmonitors.Add((artist.Id, single.Id, reason ?? string.Empty));
            return true;
        }

        public bool RecordUnmonitorReverted(Artist artist, Album single)
        {
            // A reverted unmonitor leaves no live Unmonitor row.
            Reverted.Add(single.Id);
            Unmonitors.RemoveAll(u => u.AlbumId == single.Id);
            return true;
        }

        public bool FilesCameFromCleanableGrab(int albumId, IReadOnlyCollection<int> trackFileIds, out string detail)
        {
            GrabChecks.Add((albumId, trackFileIds));
            var race = CleanableGrabAlbumIds.Contains(albumId) && trackFileIds.Count > 0;
            // State changes made here are seen from the next call on, as if they happened
            // after this check returned (during matching or exact-audio analysis).
            OnGrabCheck?.Invoke(GrabChecks.Count);
            detail = race ? "all-files-from-grabs-before-unmonitor" : "fileId=0 grabbed-after-unmonitor";
            return race;
        }
    }

    internal sealed class StubInFlightProbe : IInFlightReleaseProbe
    {
        public HashSet<int> InFlightAlbumIds { get; } = new();
        public List<int> Queried { get; } = new();

        public bool IsInFlight(Album release, out string detail)
        {
            Queried.Add(release.Id);
            var inFlight = InFlightAlbumIds.Contains(release.Id);
            detail = inFlight ? "tracked-download state=Downloading downloadId=test" : "none";
            return inFlight;
        }
    }

    private sealed class RecordingLogger : IDisposable
    {
        private readonly LogFactory _factory;
        private readonly MemoryTarget _target;

        public RecordingLogger()
        {
            _factory = new LogFactory();
            _target = new MemoryTarget
            {
                Layout = "${level}|${message}|${exception:format=Type,Message}",
            };

            var config = new LoggingConfiguration();
            config.AddRuleForAllLevels(_target);
            _factory.Configuration = config;
            Logger = _factory.GetLogger(Guid.NewGuid().ToString("N"));
        }

        public Logger Logger { get; }

        public List<string> DebugMessages => Entries.Where(entry => entry.StartsWith("Debug|", StringComparison.Ordinal)).ToList();

        public List<string> InfoMessages => Entries.Where(entry => entry.StartsWith("Info|", StringComparison.Ordinal)).ToList();

        public List<string> WarnMessages => Entries.Where(entry => entry.StartsWith("Warn|", StringComparison.Ordinal)).ToList();

        public List<string> AllMessages => Entries.ToList();

        private IList<string> Entries
        {
            get
            {
                _factory.Flush();
                return _target.Logs;
            }
        }

        public void Dispose()
        {
            _factory.Flush();
            _factory.Dispose();
        }
    }

    // ============================================================
    // Tier-1 unmonitor behaviour tests (no downloaded files)
    // ============================================================

    [Fact]
    public void CheckAndCleanSingleWithStats_Tier1RedundantNoFiles_UnmonitorsOnly()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var singleWithNoFiles = Album(200, "Redundant Single", "Single");
        var albumService = new RecordingAlbumService(album, singleWithNoFiles);

        // Album has files, single has no files but exact MBID matches
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "exact-mbid", fileId: 11))
            .WithTracks(singleWithNoFiles.Id, Track("Song", 180000, "exact-mbid", fileId: 0)); // No file

        var mediaFileService = new RecordingMediaFileService(); // No files for single
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, singleWithNoFiles, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned); // Should be cleaned (unmonitored)
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Contains((singleWithNoFiles.Id, false), albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles); // No files to delete
        Assert.Empty(mediaFileService.AlbumLookupIds);
    }

    [Fact]
    public void CheckAndCleanSingleWithStats_NotTier1RedundantNoFiles_Skips()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var singleWithNoFiles = Album(200, "Unique Single", "Single");
        var albumService = new RecordingAlbumService(album, singleWithNoFiles);

        // Single has no files and no MBID match (different track)
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Different Song", 180000, "album-mbid", fileId: 11))
            .WithTracks(singleWithNoFiles.Id, Track("Unique Song", 180000, "single-mbid", fileId: 0));

        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, singleWithNoFiles, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped); // Should be skipped
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Empty(albumService.SetMonitoredCalls); // Not unmonitored
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CheckAndCleanSingleWithStats_MultiTrackTier1RedundantNoFiles_UnmonitorsAll()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var multiTrackSingle = Album(200, "Multi-Track Single", "Single");
        var albumService = new RecordingAlbumService(album, multiTrackSingle);

        // Multiple tracks with exact MBID matches but no files
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Track A", 180000, "mbid-a", fileId: 11),
                Track("Track B", 200000, "mbid-b", fileId: 12))
            .WithTracks(multiTrackSingle.Id,
                Track("Track A", 180000, "mbid-a", fileId: 0),
                Track("Track B", 200000, "mbid-b", fileId: 0));

        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, multiTrackSingle, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned);
        Assert.Equal(0, result.Skipped);
        Assert.Contains((multiTrackSingle.Id, false), albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void CheckAndCleanSingleWithStats_PartialTier1MatchNoFiles_Skips()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var singleWithNoFiles = Album(200, "Partial Match Single", "Single");
        var albumService = new RecordingAlbumService(album, singleWithNoFiles);

        // One track matches MBID, one doesn't
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Track A", 180000, "mbid-a", fileId: 11))
            .WithTracks(singleWithNoFiles.Id,
                Track("Track A", 180000, "mbid-a", fileId: 0), // Match
                Track("Track B", 200000, "mbid-b", fileId: 0)); // No match

        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.CleanupSingleSelfCheckWithOptions(artist, singleWithNoFiles, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped); // Not all tracks match
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_Tier1RedundantNoFiles_UnmonitorsInScan()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var tier1Single = Album(200, "Tier-1 Redundant", "Single");
        var uniqueSingle = Album(300, "Unique Single", "Single");
        var albumService = new RecordingAlbumService(album, tier1Single, uniqueSingle);

        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "exact-mbid", fileId: 11))
            .WithTracks(tier1Single.Id, Track("Song", 180000, "exact-mbid", fileId: 0)) // No file
            .WithTracks(uniqueSingle.Id, Track("Different", 180000, "different-mbid", fileId: 0));

        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(2, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned); // Only tier1Single should be unmonitored
        Assert.Equal(1, result.Skipped); // uniqueSingle should be skipped
        Assert.Contains((tier1Single.Id, false), albumService.SetMonitoredCalls);
        Assert.DoesNotContain((uniqueSingle.Id, false), albumService.SetMonitoredCalls);
    }

    // ============================================================
    // Tier-2 unmonitor for file-less singles in scan/import (same rule as the eager path)
    // ============================================================

    private static SingleCleanupOptions AlbumOptions(bool eager = true) =>
        new(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly,
            eagerUnmonitorRedundantSingles: eager);

    [Fact]
    public void ScanArtistWithOptions_Tier2RedundantNoFiles_UnmonitorsWithoutDeleting()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Pre-existing Single", "Single");
        var albumService = new RecordingAlbumService(album, single);

        // Different recording MBIDs (e.g. a different mastering), same title, 1.5 s apart.
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "album-recording", fileId: 11))
            .WithTracks(single.Id, Track("Song", 181500, "single-recording", fileId: 0));

        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        var result = service.ScanArtistWithOptions(artist, AlbumOptions());

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned);
        Assert.Equal(0, result.Skipped);
        Assert.Contains((single.Id, false), albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_Tier2RedundantNoFiles_EagerSettingOff_Skips()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Pre-existing Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "album-recording", fileId: 11))
            .WithTracks(single.Id, Track("Song", 181500, "single-recording", fileId: 0));
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles());

        var result = service.ScanArtistWithOptions(artist, AlbumOptions(eager: false));

        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void ScanArtistWithOptions_TitleOnlyMatchNoFiles_NeverUnmonitors()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Radio Edit", "Single");
        var albumService = new RecordingAlbumService(album, single);

        // Same title but 40 s shorter: Tier 3 (title-only), which must never unmonitor.
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 220000, "album-recording", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "single-recording", fileId: 0));
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles());

        var result = service.ScanArtistWithOptions(artist, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void ScanArtistWithOptions_Tier2PlusExclusiveTrackNoFiles_KeepsSingle()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "A-side + B-side", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("A-side", 180000, "album-recording", fileId: 11))
            .WithTracks(single.Id,
                Track("A-side", 181000, "single-recording", fileId: 0),
                Track("B-side", 150000, "b-side-recording", fileId: 0));
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles());

        var result = service.ScanArtistWithOptions(artist, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void ScanArtistWithOptions_Tier2MatchAgainstUndownloadedAlbumNoFiles_KeepsSingle()
    {
        var artist = Artist();
        var album = Album(100, "Missing Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);

        // The album is monitored but not downloaded yet: the single may be the only way to get
        // the song, so it stays wanted (only downloaded tracks are comparison sources).
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "album-recording", fileId: 0))
            .WithTracks(single.Id, Track("Song", 181000, "single-recording", fileId: 0));
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles());

        var result = service.ScanArtistWithOptions(artist, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void CleanupWithOptions_AlbumImport_Tier2RedundantNoFilesSingle_Unmonitors()
    {
        var artist = Artist();
        var importedAlbum = Album(100, "Just Imported", "Album");
        var single = Album(200, "Single From Before", "Single");
        var albumService = new RecordingAlbumService(importedAlbum, single);
        var trackService = new RecordingTrackService()
            .WithTracks(importedAlbum.Id, Track("Song", 180000, "album-recording", fileId: 11))
            .WithTracks(single.Id, Track("Song", 179000, "single-recording", fileId: 0));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, new RecordingMediaFileService(), deleteMediaFiles);

        var result = service.CleanupWithOptions(artist, importedAlbum, AlbumOptions());

        Assert.Equal(1, result.Cleaned);
        Assert.Contains((single.Id, false), albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void LegacyCleanupSinglesForArtist_Tier1RedundantNoFiles_UnmonitorsOnly()
    {
        var artist = Artist();
        var importedAlbum = Album(100, "Imported", "Album");
        var tier1Single = Album(200, "Tier-1 Single", "Single");
        var albumService = new RecordingAlbumService(importedAlbum, tier1Single);

        // Album has files, single has exact MBID match but no files
        var trackService = new RecordingTrackService()
            .WithTracks(importedAlbum.Id, Track("Song", 180000, "exact-mbid", fileId: 11))
            .WithTracks(tier1Single.Id, Track("Song", 180000, "exact-mbid", fileId: 0));

        var mediaFileService = new RecordingMediaFileService();
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        service.CleanupSinglesForArtist(artist, importedAlbum);

        Assert.Contains((tier1Single.Id, false), albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles); // No files to delete
    }

    // ============================================================
    // "Single" as a comparison type
    // ============================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cleanup_SingleComparisonType_DoesNotMatchSingleAgainstItself(bool viaImport)
    {
        var artist = Artist();
        var single = Album(200, "Only Single", "Single");
        var imported = Album(100, "Imported Album", "Album");
        var albumService = viaImport ? new RecordingAlbumService(imported, single) : new RecordingAlbumService(single);

        var trackService = new RecordingTrackService()
            .WithTracks(single.Id, Track("Song", 180000, "single-mbid", fileId: 21));

        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(21, single.Id, "/music/single/song.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP", "Single" }, Tier3Action.FlagOnly);

        var result = viaImport
            ? service.CleanupWithOptions(artist, imported, options)
            : service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cleanup_SingleComparisonType_KeepsOneOfTwoIdenticalSingles(bool viaImport)
    {
        var artist = Artist();
        var first = Album(200, "Song", "Single");
        var second = Album(300, "Song", "Single");
        var imported = Album(100, "Imported Album", "Album");
        var albumService = viaImport ? new RecordingAlbumService(imported, first, second) : new RecordingAlbumService(first, second);

        var trackService = new RecordingTrackService()
            .WithTracks(first.Id, Track("Song", 180000, "shared-mbid", fileId: 21))
            .WithTracks(second.Id, Track("Song", 180000, "shared-mbid", fileId: 31));

        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(first.Id, File(21, first.Id, "/music/first/song.flac"))
            .WithFiles(second.Id, File(31, second.Id, "/music/second/song.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP", "Single" }, Tier3Action.FlagOnly);

        var result = viaImport
            ? service.CleanupWithOptions(artist, imported, options)
            : service.ScanArtistWithOptions(artist, options);

        Assert.Equal(2, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned);
        Assert.Equal(0, result.Skipped); // the kept twin now reports keepExclusive, not skipped
        Assert.Equal(1, result.KeepExclusive);
        Assert.Single(albumService.SetMonitoredCalls);
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_NoFiles_CanUseConfiguredSingleAsTier1Source()
    {
        var artist = Artist();
        var candidate = Album(200, "Not Downloaded", "Single");
        var downloaded = Album(300, "Downloaded Single", "Single");
        var albumService = new RecordingAlbumService(candidate, downloaded);
        var trackService = new RecordingTrackService()
            .WithTracks(candidate.Id, Track("Song", 180000, "shared-mbid", fileId: 0))
            .WithTracks(downloaded.Id, Track("Song", 180000, "shared-mbid", fileId: 31));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, new RecordingMediaFileService(), deleteMediaFiles);
        var options = new SingleCleanupOptions(3000,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Single" }, Tier3Action.FlagOnly);

        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.Cleaned);
        Assert.Contains((candidate.Id, false), albumService.SetMonitoredCalls);
        Assert.True(downloaded.Monitored);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    // ============================================================
    // Secondary album types
    // ============================================================

    [Theory]
    [InlineData("Live", false, false)]
    [InlineData("Live", false, true)]
    [InlineData("Remix", false, false)]
    [InlineData("Remix", false, true)]
    [InlineData("DJ-mix", false, false)]
    [InlineData("DJ-mix", false, true)]
    [InlineData("Demo", false, false)]
    [InlineData("Demo", false, true)]
    [InlineData("Live", true, false)]
    [InlineData("Live", true, true)]
    [InlineData("Remix", true, false)]
    [InlineData("Remix", true, true)]
    [InlineData("DJ-mix", true, false)]
    [InlineData("DJ-mix", true, true)]
    [InlineData("Demo", true, false)]
    [InlineData("Demo", true, true)]
    public void Cleanup_ExcludedSecondaryTypeMatch_DoesNotCleanSingle(string secondaryType, bool viaImport, bool exactMbid)
    {
        var artist = Artist();
        var liveAlbum = Album(100, "Live at the Venue", "Album");
        liveAlbum.SecondaryTypes = new List<SecondaryAlbumType> { (SecondaryAlbumType)secondaryType };
        var single = Album(200, "Song", "Single");
        var albumService = new RecordingAlbumService(liveAlbum, single);

        // Exact recording IDs are deliberately excluded too, alongside title/duration matches.
        var trackService = new RecordingTrackService()
            .WithTracks(liveAlbum.Id, Track("Song", 181000, exactMbid ? "studio-mbid" : "live-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "studio-mbid", fileId: 21));

        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(21, single.Id, "/music/single/song.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);

        var result = viaImport
            ? service.CleanupWithOptions(artist, liveAlbum, options)
            : service.ScanArtistWithOptions(artist, options);

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cleanup_CompilationAlbumMbidMatch_StillCleansSingle(bool viaImport)
    {
        var artist = Artist();
        var compilation = Album(100, "Greatest Hits", "Album");
        compilation.SecondaryTypes = new List<SecondaryAlbumType> { SecondaryAlbumType.Compilation };
        var single = Album(200, "Song", "Single");
        var albumService = new RecordingAlbumService(compilation, single);

        var trackService = new RecordingTrackService()
            .WithTracks(compilation.Id, Track("Song", 180000, "shared-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "shared-mbid", fileId: 21));

        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(21, single.Id, "/music/single/song.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album", "EP" }, Tier3Action.FlagOnly);

        var result = viaImport
            ? service.CleanupWithOptions(artist, compilation, options)
            : service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.Cleaned);
        Assert.Contains((single.Id, false), albumService.SetMonitoredCalls);
    }

    // ============================================================
    // Lidarr History audit rows (unmonitor actions)
    // ============================================================

    [Fact]
    public void ScanArtistWithOptions_UnmonitorSuccess_RecordsHistoryAuditRow()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 181000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var historyRecorder = new RecordingHistoryRecorder();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, historyRecorder: historyRecorder);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.Cleaned);
        var auditRow = Assert.Single(historyRecorder.Unmonitors);
        Assert.Equal((artist.Id, single.Id), (auditRow.ArtistId, auditRow.AlbumId));
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void ScanArtistWithOptions_UnmonitorFailure_DoesNotRecordHistory()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single) { ThrowOnSetAlbumMonitored = true };
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 181000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var historyRecorder = new RecordingHistoryRecorder();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, historyRecorder: historyRecorder);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.UnmonitorFailures);
        Assert.Empty(historyRecorder.Unmonitors);
    }

    [Fact]
    public void ScanArtistWithOptions_HistoryRecorderFailure_DoesNotBreakCleanup()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 181000, "single-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var historyRecorder = new RecordingHistoryRecorder { ThrowOnRecord = true };
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, historyRecorder: historyRecorder);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var exception = Record.Exception(() => service.ScanArtistWithOptions(artist, options));

        Assert.Null(exception);
        Assert.False(single.Monitored);
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    // ============================================================
    // Summary counters vs per-release outcome lines (match-decision releases only)
    // ============================================================

    [Fact]
    public void ScanArtistWithOptions_MatchDecisionReleases_OutcomeLinesAgreeWithCounters()
    {
        var artist = Artist();
        var album = Album(100, "Album", "Album");
        var redundantSingle = Album(200, "Hit", "Single");
        var reviewSingle = Album(201, "Maybe Different Version", "Single");
        var exclusiveSingle = Album(202, "Exclusive", "Single");
        var albumService = new RecordingAlbumService(album, redundantSingle, reviewSingle, exclusiveSingle);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Hit", 180000, "album-hit", fileId: 11),
                Track("Song", 220000, "album-song", fileId: 12))
            .WithTracks(redundantSingle.Id, Track("Hit", 181000, "single-hit", fileId: 21))
            .WithTracks(reviewSingle.Id, Track("Song", 180000, "single-song", fileId: 22))
            .WithTracks(exclusiveSingle.Id, Track("Exclusive B Side", 190000, "single-b", fileId: 23));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(redundantSingle.Id, File(901, redundantSingle.Id, "/music/hit.flac"))
            .WithFiles(reviewSingle.Id, File(902, reviewSingle.Id, "/music/review.flac"))
            .WithFiles(exclusiveSingle.Id, File(903, exclusiveSingle.Id, "/music/exclusive.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = service.ScanArtistWithOptions(artist, options);

        // Counters: one cleaned, one review, one exclusive keep.
        Assert.Equal(3, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned);
        Assert.Equal(1, result.ReviewNeeded);
        Assert.Equal(1, result.KeepExclusive);
        Assert.Equal(1, result.Skipped); // only the review-needed release remains in skipped
        // Every release here has downloaded files and reaches the match decision, so its outcome=
        // line agrees with the counters. This is not a general invariant: file-less unmonitors,
        // the exact-audio report-only skip, and failures after approval are exceptions (see
        // CleanupResult.KeepExclusive).
        Assert.Equal(result.Cleaned, logger.InfoMessages.Count(m => m.Contains("outcome=cleanup-approved")));
        Assert.Equal(result.ReviewNeeded, logger.InfoMessages.Count(m => m.Contains("outcome=unresolved-review")));
        Assert.Equal(result.KeepExclusive, logger.DebugMessages.Count(m => m.Contains("outcome=keep-exclusive")));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("outcome=keep-exclusive"));
    }

    // ============================================================
    // Whole-release protection over undownloaded catalog tracks (#17)
    // ============================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cleanup_DownloadedRedundantASideWithUndownloadedExclusiveBSide_KeepsRelease(bool viaImport)
    {
        var artist = Artist();
        var imported = Album(100, "Imported Album", "Album");
        var single = Album(200, "Hit Single", "Single");
        var albumService = new RecordingAlbumService(imported, single);
        var logger = new RecordingLogger();
        var trackService = new RecordingTrackService()
            .WithTracks(imported.Id,
                Track("A Side", 180000, "album-a", fileId: 11))
            .WithTracks(single.Id,
                Track("A Side", 180000, "single-a", fileId: 21),          // Downloaded, Tier-2 redundant
                Track("Exclusive B Side", 190000, "single-b", fileId: 0)); // Undownloaded, no match → exclusive
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/a-side.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = viaImport
            ? service.CleanupWithOptions(artist, imported, options)
            : service.ScanArtistWithOptions(artist, options);

        // The undownloaded exclusive B-side protects the whole release: keep-exclusive,
        // no unmonitor, no deletion — same strict rule as the exact-audio path.
        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);
        Assert.Equal(1, result.KeepExclusive);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.True(single.Monitored);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.DebugMessages, m => m.Contains("outcome=keep-exclusive") && m.Contains("singleId=200"));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("outcome=keep-exclusive"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cleanup_AllCatalogTracksRedundantIncludingUndownloaded_CleansRelease(bool viaImport)
    {
        var artist = Artist();
        var imported = Album(100, "Imported Album", "Album");
        var single = Album(200, "Hit Single", "Single");
        var albumService = new RecordingAlbumService(imported, single);
        var trackService = new RecordingTrackService()
            .WithTracks(imported.Id,
                Track("A Side", 180000, "album-a", fileId: 11),
                Track("B Side", 200000, "album-b", fileId: 12))
            .WithTracks(single.Id,
                Track("A Side", 181000, "single-a", fileId: 21), // Downloaded, Tier-2 redundant
                Track("B Side", 201000, "single-b", fileId: 0)); // Undownloaded, but Tier-2 redundant
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/a-side.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);
        var options = new SingleCleanupOptions(3000, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" }, Tier3Action.FlagOnly);

        var result = viaImport
            ? service.CleanupWithOptions(artist, imported, options)
            : service.ScanArtistWithOptions(artist, options);

        // Full-catalog redundancy: cleanup behavior is unchanged by the whole-release rule.
        Assert.Equal(1, result.CandidatesChecked);
        Assert.Equal(1, result.Cleaned);
        Assert.Equal(0, result.Skipped);
        Assert.Equal(0, result.KeepExclusive);
        Assert.Contains((single.Id, false), albumService.SetMonitoredCalls);
        Assert.False(single.Monitored);
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void LegacyCleanupSinglesForArtist_UndownloadedExclusiveTrack_DoesNotUnmonitorOrDelete()
    {
        var artist = Artist();
        var importedAlbum = Album(100, "Imported", "Album");
        var single = Album(200, "Hit Single", "Single");
        var albumService = new RecordingAlbumService(importedAlbum, single);
        var trackService = new RecordingTrackService()
            .WithTracks(importedAlbum.Id,
                Track("A Side", 180000, "album-a", fileId: 11))
            .WithTracks(single.Id,
                Track("A Side", 180000, "single-a", fileId: 21),          // Downloaded, Tier-2 redundant
                Track("Exclusive B Side", 190000, "single-b", fileId: 0)); // Undownloaded, no match → exclusive
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(single.Id, File(901, single.Id, "/music/a-side.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles);

        service.CleanupSinglesForArtist(artist, importedAlbum);

        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.True(single.Monitored);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }
}
