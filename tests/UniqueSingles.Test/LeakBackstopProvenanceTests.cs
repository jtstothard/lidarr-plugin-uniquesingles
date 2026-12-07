using NzbDrone.Core.History;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Music;
using NzbDrone.Core.Plugins;
using Xunit;

namespace UniqueSingles.Test;

/// <summary>
/// The leak backstop classifies files by the ReleaseSource of the grab they trace to
/// (TrackFileImported → Grabbed by DownloadId). Automatic grabs (Rss, Search, ReleasePush,
/// Unknown, missing or unrecognised) are cleaned whenever they ran: Lidarr searches long after an
/// unmonitor. User grabs (InteractiveSearch, UserInvokedSearch) are kept when they postdate the
/// plugin's latest Unmonitor row and cleaned when they predate it. An import without a grab and
/// anything whose origin is unknown are kept.
/// History rows are built in the form Lidarr reads them back from the database: Data keys are
/// camelCased by its JSON dictionary-key policy.
/// </summary>
public partial class SingleCleanupServiceTests
{
    private static readonly DateTime UnmonitoredAt = new(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc);

    // ── End to end: SingleCleanupService + UniqueSinglesHistoryRecorder ──────

    [Theory]
    [InlineData(-60, "Rss", true)]                    // race: RSS grab before the unmonitor
    [InlineData(-60, "Search", true)]                 // race: automatic search before the unmonitor
    [InlineData(-60, null, true)]                     // grab row without a ReleaseSource key
    [InlineData(0, "Rss", true)]                      // contemporaneous
    [InlineData(3, "Rss", true)]
    [InlineData(2880, "Rss", true)]                   // automatic grabs are cleaned whenever they ran
    [InlineData(2880, "Search", true)]                // post-refresh, Missing or failed-download re-search
    [InlineData(2880, "ReleasePush", true)]
    [InlineData(2880, "Unknown", true)]
    [InlineData(2880, null, true)]
    [InlineData(2880, "SomethingNew", true)]          // unrecognised values count as automatic
    [InlineData(2880, "InteractiveSearch", false)]    // user grab from interactive search
    [InlineData(2880, "UserInvokedSearch", false)]    // user clicked Search on the single
    [InlineData(2880, "interactiveSearch", false)]    // matched case-insensitively
    [InlineData(10, "InteractiveSearch", false)]      // just past the tolerance
    [InlineData(3, "InteractiveSearch", true)]        // within the grab/unmonitor tolerance
    [InlineData(-60, "InteractiveSearch", true)]      // user grab before the unmonitor raced it
    [InlineData(-60, "UserInvokedSearch", true)]
    public void LeakBackstop_ClassifiesFilesByTheirGrabsReleaseSource(int grabMinutesAfterUnmonitor, string? releaseSource, bool expectCleaned)
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(grabMinutesAfterUnmonitor), "dl-1", releaseSource));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddMinutes(grabMinutesAfterUnmonitor + 30), fileId: 21, downloadId: "dl-1"));
        var (single, deleteMediaFiles, logger, service) = BackstopScenario(repository);

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        if (expectCleaned)
        {
            Assert.Equal(1, result.Cleaned);
            Assert.Single(deleteMediaFiles.DeletedFiles);
            Assert.Contains(logger.InfoMessages, m => m.Contains("reason=plugin-unmonitored-has-files", StringComparison.Ordinal));
        }
        else
        {
            Assert.Equal(0, result.Cleaned);
            Assert.Equal(1, result.Skipped);
            Assert.Empty(deleteMediaFiles.DeletedFiles);
            Assert.Contains(logger.InfoMessages, m => m.Contains("reason=leak-backstop-not-race", StringComparison.Ordinal));
        }

        Assert.False(single.Monitored);
    }

    [Fact]
    public void LeakBackstop_ManualImportWithoutDownload_KeepsFiles()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        // An earlier automatic grab exists, but the files on disk came from a manual import.
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(-60), "dl-1", "Rss"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddDays(1), fileId: 21, downloadId: null));
        var (single, deleteMediaFiles, logger, service) = BackstopScenario(repository);

        var result = service.ScanArtistWithOptions(Artist(), AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.InfoMessages, m => m.Contains("imported-without-download", StringComparison.Ordinal));
    }

    [Fact]
    public void LeakBackstop_FilesWithoutImportHistory_KeepsFiles()
    {
        // Disk-scan imports (files placed in the artist folder) leave no TrackFileImported row.
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(-60), "dl-1", "Rss"));
        var (single, deleteMediaFiles, _, service) = BackstopScenario(repository);

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void LeakBackstop_ImportWithoutMatchingGrabRow_KeepsFiles()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(-60), "dl-other", "Rss"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddMinutes(30), fileId: 21, downloadId: "dl-1"));
        var (single, deleteMediaFiles, _, service) = BackstopScenario(repository);

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void LeakBackstop_OneFileFromAUserGrab_KeepsTheWholeRelease()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(-60), "dl-race", "Rss"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddMinutes(10), fileId: 21, downloadId: "dl-race"));
        repository.Rows.Add(GrabRow(4, 200, UnmonitoredAt.AddDays(2), "dl-user", "InteractiveSearch"));
        repository.Rows.Add(ImportRow(5, 200, UnmonitoredAt.AddDays(2).AddMinutes(10), fileId: 22, downloadId: "dl-user"));
        var (single, deleteMediaFiles, _, service) = BackstopScenario(repository, twoTracks: true);

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
    }

    [Fact]
    public void LeakBackstop_AutomaticSearchGrabAfterTheUnmonitor_IsCleaned()
    {
        // Lidarr's post-refresh AlbumSearchCommand runs for album ids captured while the single
        // was monitored, after the plugin unmonitored it, and searches skip the monitored check.
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(40), "dl-1", "Search"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddMinutes(55), fileId: 21, downloadId: "dl-1"));
        var (single, deleteMediaFiles, _, service) = BackstopScenario(repository);

        var result = service.ScanArtistWithOptions(Artist(), AlbumOptions());

        Assert.Equal(1, result.Cleaned);
        Assert.Equal(new[] { 21 }, deleteMediaFiles.DeletedFiles.Select(d => d.TrackFile.Id));
        Assert.False(single.Monitored);
    }

    [Fact]
    public void LeakBackstop_InteractiveGrabAfterTheUnmonitor_IsKept()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(40), "dl-1", "InteractiveSearch"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddMinutes(55), fileId: 21, downloadId: "dl-1"));
        var (_, deleteMediaFiles, logger, service) = BackstopScenario(repository);

        var result = service.ScanArtistWithOptions(Artist(), AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.InfoMessages, m => m.Contains("user-grab-after-unmonitor", StringComparison.Ordinal));
    }

    [Fact]
    public void LeakBackstop_AutomaticGrabBeforeTheUnmonitor_IsCleaned()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(-20), "dl-1", "Rss"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddMinutes(15), fileId: 21, downloadId: "dl-1"));
        var (_, deleteMediaFiles, _, service) = BackstopScenario(repository);

        var result = service.ScanArtistWithOptions(Artist(), AlbumOptions());

        Assert.Equal(1, result.Cleaned);
        Assert.Single(deleteMediaFiles.DeletedFiles);
    }

    [Theory]
    [InlineData("InteractiveSearch", true)]
    [InlineData("UserInvokedSearch", true)]
    [InlineData("userinvokedsearch", true)]
    [InlineData(" InteractiveSearch ", true)]
    [InlineData("Rss", false)]
    [InlineData("Search", false)]
    [InlineData("ReleasePush", false)]
    [InlineData("Unknown", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void HistoryRecorder_OnlyInteractiveAndUserInvokedSearchesAreUserSources(string? releaseSource, bool expectUser)
    {
        Assert.Equal(expectUser, UniqueSinglesHistoryRecorder.IsUserReleaseSource(releaseSource));
    }

    // ── Protected state: monitored, but the latest plugin row is an Unmonitor ──

    [Fact]
    public void MonitoredSingleWithStandingPluginUnmonitorRow_IsProtectedFromCleanup()
    {
        // The user re-monitored the single, but the UserRemonitor row was never written (the
        // insert failed, the artist lookup threw, or housekeeping removed a row keyed to no
        // artist). The latest plugin row is still the Unmonitor.
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(-60), "dl-1", "Rss"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddMinutes(10), fileId: 21, downloadId: "dl-1"));
        repository.ThrowOnInsert = true;
        var (single, deleteMediaFiles, logger, service) = BackstopScenario(repository);
        single.Monitored = true;
        using var recorderLogger = new RecordingLogger();
        Assert.False(new UniqueSinglesHistoryRecorder(repository.AsRepository(), recorderLogger.Logger)
            .RecordUserRemonitor(Artist(), single));

        var scan = service.ScanArtistWithOptions(Artist(), AlbumOptions());
        var selfCheck = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        Assert.Equal(0, scan.Cleaned);
        Assert.Equal(0, selfCheck.Cleaned);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.True(single.Monitored);
        Assert.Contains(logger.InfoMessages, m => m.Contains("provenance=PluginUnmonitored monitored=True reason=user-remonitored", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(UnmonitorProvenance.PluginUnmonitored, true, true)]
    [InlineData(UnmonitorProvenance.PluginUnmonitored, false, false)]
    [InlineData(UnmonitorProvenance.UserRemonitored, false, true)]
    [InlineData(UnmonitorProvenance.UserRemonitored, true, true)]
    [InlineData(UnmonitorProvenance.Unknown, true, true)]
    [InlineData(UnmonitorProvenance.None, true, false)]
    [InlineData(UnmonitorProvenance.None, false, false)]
    public void Provenance_ProtectsRelease(UnmonitorProvenance provenance, bool monitored, bool expectProtected)
    {
        Assert.Equal(expectProtected, provenance.ProtectsRelease(monitored));
    }

    [Fact]
    public void HistoryRecorder_RecordUserRemonitor_ArtistLazyLoadThrows_ReturnsFalse()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);
        var single = Album(200, "Single", "Single");
        single.Artist = new ThrowingLazyArtist();

        Assert.False(recorder.RecordUserRemonitor(null, single));
        Assert.Empty(repository.Rows);
    }

    // ── Recheck immediately before deletion ─────────────────────────────

    [Fact]
    public void LeakBackstop_UserRemonitorsDuringEvaluation_DeleteAborts()
    {
        var (single, albumService, deleteMediaFiles, history, logger, service) = RecheckScenario();
        // The user's re-monitor lands after the backstop's first provenance read, while the
        // release is being matched/analysed.
        history.OnGrabCheck = call =>
        {
            if (call == 1)
            {
                history.Provenance[single.Id] = UnmonitorProvenance.UserRemonitored;
            }
        };

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=backstop-state-changed", StringComparison.Ordinal)
            && m.Contains("provenance=UserRemonitored", StringComparison.Ordinal));
    }

    [Fact]
    public void LeakBackstop_ReleaseMonitoredAgainDuringEvaluation_DeleteAborts()
    {
        // A re-monitor whose UserRemonitor row could not be written still stops the delete.
        var (single, _, deleteMediaFiles, history, logger, service) = RecheckScenario();
        history.OnGrabCheck = call =>
        {
            if (call == 1)
            {
                single.Monitored = true;
            }
        };

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Contains(logger.InfoMessages, m => m.Contains("release-monitored-again", StringComparison.Ordinal));
    }

    [Fact]
    public void LeakBackstop_UserFetchReplacesFilesDuringEvaluation_DeleteAborts()
    {
        var (single, _, deleteMediaFiles, history, _, service) = RecheckScenario();
        history.OnGrabCheck = call =>
        {
            if (call == 1)
            {
                history.CleanableGrabAlbumIds.Remove(single.Id);
            }
        };

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Equal(2, history.GrabChecks.Count);
    }

    [Fact]
    public void LeakBackstop_NothingChangesDuringEvaluation_RecheckPassesAndDeletes()
    {
        var (single, _, deleteMediaFiles, history, _, service) = RecheckScenario();

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), single, AlbumOptions());

        Assert.Equal(1, result.Cleaned);
        Assert.Single(deleteMediaFiles.DeletedFiles);
        Assert.Equal(2, history.GrabChecks.Count);
    }

    // ── File-less unmonitor writes its History row first ─────────────────

    [Fact]
    public void FilelessUnmonitor_HistoryWriteFails_SingleStaysMonitored()
    {
        // Without the row a download landing later in the unmonitored release could never be
        // cleaned, so the unmonitor is skipped (the next scan retries).
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "album-recording", fileId: 11))
            .WithTracks(single.Id, Track("Song", 181500, "single-recording", fileId: 0));
        var logger = new RecordingLogger();
        var history = new RecordingHistoryRecorder { FailRecord = true };
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles(), logger, history);

        var result = service.ScanArtistWithOptions(Artist(), AlbumOptions());

        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.UnmonitorFailures);
        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Contains(logger.WarnMessages, m => m.Contains("reason=unmonitor-history-write-failed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FilelessTier1Unmonitor_HistoryRecorderThrows_SingleStaysMonitored(bool legacyPath)
    {
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "shared-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "shared-mbid", fileId: 0));
        var history = new RecordingHistoryRecorder { ThrowOnRecord = true };
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles(), historyRecorder: history);

        if (legacyPath)
        {
            service.CleanupSinglesForArtist(Artist(), album);
        }
        else
        {
            service.ScanArtistWithOptions(Artist(), AlbumOptions(eager: false));
        }

        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void FilelessUnmonitor_WritesHistoryRowBeforeUnmonitoring()
    {
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "album-recording", fileId: 11))
            .WithTracks(single.Id, Track("Song", 181500, "single-recording", fileId: 0));
        var sequence = new List<string>();
        var history = new RecordingHistoryRecorder { Sequence = sequence };
        albumService.Sequence = sequence;
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles(), historyRecorder: history);

        var result = service.ScanArtistWithOptions(Artist(), AlbumOptions());

        Assert.Equal(1, result.Cleaned);
        Assert.Equal(new[] { $"history:unmonitor:{single.Id}", $"set-monitored:{single.Id}:False" }, sequence);
        Assert.False(single.Monitored);
    }

    [Fact]
    public void FilelessUnmonitor_UnmonitorFailsAfterRowWritten_RowIsReverted()
    {
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Single", "Single");
        var albumService = new RecordingAlbumService(album, single) { ThrowOnSetAlbumMonitored = true };
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "album-recording", fileId: 11))
            .WithTracks(single.Id, Track("Song", 181500, "single-recording", fileId: 0));
        var history = new RecordingHistoryRecorder();
        var service = Service(albumService, trackService, new RecordingMediaFileService(), new RecordingDeleteMediaFiles(), historyRecorder: history);

        var result = service.ScanArtistWithOptions(Artist(), AlbumOptions());

        Assert.Equal(1, result.UnmonitorFailures);
        Assert.True(single.Monitored);
        Assert.Equal(new[] { single.Id }, history.Reverted);
        Assert.Empty(history.Unmonitors);
    }

    // ── UniqueSinglesHistoryRecorder ─────────────────────────────────────

    [Fact]
    public void HistoryRecorder_ReadsProvenanceFromDatabaseCamelCasedKeys()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, recorder.GetProvenance(200));
    }

    [Fact]
    public void HistoryRecorder_UnmonitorReverted_LeavesNoPluginProvenance()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(PluginRow(2, 200, UnmonitoredAt.AddSeconds(1), "UnmonitorReverted"));
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.Equal(UnmonitorProvenance.None, recorder.GetProvenance(200));
    }

    [Fact]
    public void HistoryRecorder_RecordUnmonitor_ReportsInsertFailure()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.ThrowOnInsert = true;
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.False(recorder.RecordUnmonitor(Artist(), Album(200, "Single", "Single"), "reason"));
    }

    [Fact]
    public void HistoryRecorder_RecordUserRemonitor_WithoutArtist_StillProtectsTheRelease()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.True(recorder.RecordUserRemonitor(null, Album(200, "Single", "Single")));
        Assert.Equal(UnmonitorProvenance.UserRemonitored, recorder.GetProvenance(200));
    }

    [Fact]
    public void HistoryRecorder_GrabProvenanceLookupFailure_KeepsFiles()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.ThrowOnQuery = true;
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.False(recorder.FilesCameFromCleanableGrab(200, new[] { 21 }, out var detail));
        Assert.Equal("lookup-failed", detail);
    }

    [Fact]
    public void HistoryRecorder_GrabProvenance_UsesLatestPluginUnmonitor()
    {
        // Unmonitored, re-monitored by the user, then unmonitored again: a grab between the
        // first unmonitor and the re-monitor predates the latest unmonitor and counts as racing it.
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddDays(1), "dl-1", "Rss"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddDays(4), fileId: 21, downloadId: "dl-1"));
        repository.Rows.Add(PluginRow(4, 200, UnmonitoredAt.AddDays(3), "Unmonitor"));
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.True(recorder.FilesCameFromCleanableGrab(200, new[] { 21 }, out _));
    }

    [Fact]
    public void CleanupSingleSelfCheck_StaleMonitoredInstanceWhenDbUnmonitored_SyncsAndEntersLeakBackstop()
    {
        // Reproduces #76 on the import-time self-check path: DB has Monitored=false with
        // PluginUnmonitored provenance, while AlbumDownloadMessage.Album still carries stale
        // Monitored=true. Self-check must sync from DB and enter the leak backstop rather than
        // falsely logging reason=user-remonitored.
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(GrabRow(2, 200, UnmonitoredAt.AddMinutes(10), "dl-1", "Search"));
        repository.Rows.Add(ImportRow(3, 200, UnmonitoredAt.AddMinutes(20), fileId: 21, downloadId: "dl-1"));
        var (_, deleteMediaFiles, logger, service) = BackstopScenario(repository);
        var staleImportedSingle = Album(200, "Leaked Single", "Single", monitored: true);

        var result = service.CleanupSingleSelfCheckWithOptions(Artist(), staleImportedSingle, AlbumOptions());

        Assert.False(staleImportedSingle.Monitored);
        Assert.Equal(1, result.Cleaned);
        Assert.Single(deleteMediaFiles.DeletedFiles);
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("reason=user-remonitored", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=plugin-unmonitored-has-files", StringComparison.Ordinal));
    }

    [Fact]
    public void ScanArtist_MidScanDbUnmonitorBeforeRemonitorCheck_SyncsAndDoesNotLogFalseUserRemonitor()
    {
        // Snapshot album returned by GetAlbumsByArtist has Monitored=true, but by the time
        // IsUserRemonitored checks provenance (PluginUnmonitored), the persisted album in DB
        // is already Monitored=false. Must not log false user-remonitored or bypass the backstop.
        var album = Album(100, "Album", "Album");
        var snapshotSingle = Album(200, "Single", "Single", monitored: true);
        var persistedUnmonitored = Album(200, "Single", "Single", monitored: false);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "shared-mbid", fileId: 11))
            .WithTracks(snapshotSingle.Id, Track("Song", 180000, "shared-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService()
            .WithFiles(snapshotSingle.Id, File(21, snapshotSingle.Id, "/music/single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var logger = new RecordingLogger();
        var history = new RecordingHistoryRecorder();
        history.Provenance[snapshotSingle.Id] = UnmonitorProvenance.PluginUnmonitored;
        var racingAlbumService = new RacingAlbumService(album, snapshotSingle, persistedUnmonitored);
        var racingService = new SingleCleanupService(
            racingAlbumService,
            trackService,
            mediaFileService,
            deleteMediaFiles,
            history,
            new StubInFlightProbe(),
            new RecordingFolderCleanup(),
            logger.Logger);

        var result = racingService.ScanArtistWithOptions(Artist(), AlbumOptions());

        Assert.False(snapshotSingle.Monitored);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.Skipped);
        Assert.Empty(deleteMediaFiles.DeletedFiles);
        Assert.Empty(racingAlbumService.SetMonitoredCalls);
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("reason=user-remonitored", StringComparison.Ordinal));
    }

    [Fact]
    public void HistoryRecorder_RecordProtectionCleared_SupersedesUserRemonitorAndPreservesAuditTrail()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        repository.Rows.Add(PluginRow(2, 200, UnmonitoredAt.AddMinutes(5), "UserRemonitor"));
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.Equal(UnmonitorProvenance.UserRemonitored, recorder.GetProvenance(200));

        var cleared = recorder.RecordProtectionCleared(Artist(), Album(200, "Single", "Single"), "cleared by test");

        Assert.True(cleared);
        Assert.Equal(UnmonitorProvenance.None, recorder.GetProvenance(200));
        // Append-only: all three rows remain in Lidarr History.
        Assert.Equal(3, repository.Rows.Count);
        Assert.Equal(UniqueSinglesHistoryRecorder.UserRemonitorClearedAction, repository.Rows[2].Data[UniqueSinglesHistoryRecorder.ActionKey]);
        Assert.Contains(logger.InfoMessages, m => m.Contains("UniqueSingles history: action=protection-cleared", StringComparison.Ordinal));
    }

    [Fact]
    public void HistoryRecorder_RecordProtectionCleared_SupersedesStandingPluginUnmonitored()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.Rows.Add(PluginRow(1, 200, UnmonitoredAt, "Unmonitor"));
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, recorder.GetProvenance(200));

        Assert.True(recorder.RecordProtectionCleared(null, Album(200, "Single", "Single"), string.Empty));
        Assert.Equal(UnmonitorProvenance.None, recorder.GetProvenance(200));
        Assert.Equal(2, repository.Rows.Count);
    }

    [Fact]
    public void HistoryRecorder_RecordProtectionCleared_HandlesInsertFailureAndLazyLoadThrowSafely()
    {
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        repository.ThrowOnInsert = true;
        using var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        Assert.False(recorder.RecordProtectionCleared(Artist(), Album(200, "Single", "Single"), "reason"));

        repository.ThrowOnInsert = false;
        var throwingSingle = Album(200, "Single", "Single");
        throwingSingle.Artist = new ThrowingLazyArtist();
        Assert.False(recorder.RecordProtectionCleared(null, throwingSingle, "reason"));
        Assert.Empty(repository.Rows);
    }

    private sealed class RacingAlbumService : IAlbumService
    {
        private readonly Album _comparisonAlbum;
        private readonly Album _snapshotSingle;
        private readonly Album _persistedSingle;

        public RacingAlbumService(Album comparisonAlbum, Album snapshotSingle, Album persistedSingle)
        {
            _comparisonAlbum = comparisonAlbum;
            _snapshotSingle = snapshotSingle;
            _persistedSingle = persistedSingle;
        }

        public List<(int AlbumId, bool Monitored)> SetMonitoredCalls { get; } = new();

        public Album GetAlbum(int albumId) => albumId == _persistedSingle.Id ? _persistedSingle : _comparisonAlbum;
        public List<Album> GetAlbumsByArtist(int artistId) => new() { _comparisonAlbum, _snapshotSingle };
        public List<Album> GetAllAlbums() => new() { _comparisonAlbum, _persistedSingle };
        public List<Album> GetAlbums(IEnumerable<int> albumIds) => new() { _comparisonAlbum, _persistedSingle };
        public void SetAlbumMonitored(int albumId, bool monitored) => SetMonitoredCalls.Add((albumId, monitored));
        public void SetMonitored(IEnumerable<int> ids, bool monitored) { foreach (var id in ids) SetAlbumMonitored(id, monitored); }
        public List<Album> GetArtistAlbumsWithFiles(Artist artist) => new() { _comparisonAlbum, _persistedSingle };
        public List<Album> GetNextAlbumsByArtistMetadataId(IEnumerable<int> artistMetadataIds) => throw new NotSupportedException();
        public List<Album> GetLastAlbumsByArtistMetadataId(IEnumerable<int> artistMetadataIds) => throw new NotSupportedException();
        public List<Album> GetAlbumsByArtistMetadataId(int artistMetadataId) => throw new NotSupportedException();
        public List<Album> GetAlbumsForRefresh(int artistMetadataId, List<string> foreignIds) => throw new NotSupportedException();
        public Album AddAlbum(Album newAlbum, bool doRefresh) => throw new NotSupportedException();
        public Album FindById(string foreignId) => throw new NotSupportedException();
        public Album FindByTitle(int artistMetadataId, string title) => throw new NotSupportedException();
        public Album FindByTitleInexact(int artistMetadataId, string title) => throw new NotSupportedException();
        public List<Album> GetCandidates(int artistMetadataId, string title) => throw new NotSupportedException();
        public void DeleteAlbum(int albumId, bool deleteFiles, bool addImportListExclusion = false) => throw new NotSupportedException();
        public Album UpdateAlbum(Album album) => throw new NotSupportedException();
        public void UpdateLastSearchTime(List<Album> albums) => throw new NotSupportedException();
        public NzbDrone.Core.Datastore.PagingSpec<Album> AlbumsWithoutFiles(NzbDrone.Core.Datastore.PagingSpec<Album> pagingSpec) => throw new NotSupportedException();
        public List<Album> AlbumsBetweenDates(DateTime start, DateTime end, bool includeUnmonitored) => throw new NotSupportedException();
        public List<Album> ArtistAlbumsBetweenDates(Artist artist, DateTime start, DateTime end, bool includeUnmonitored) => throw new NotSupportedException();
        public void InsertMany(List<Album> albums) => throw new NotSupportedException();
        public void UpdateMany(List<Album> albums) => throw new NotSupportedException();
        public void DeleteMany(List<Album> albums) => throw new NotSupportedException();
        public void SetAddOptions(IEnumerable<Album> albums) => throw new NotSupportedException();
        public Album FindAlbumByRelease(string albumReleaseId) => throw new NotSupportedException();
        public Album FindAlbumByTrackId(int trackId) => throw new NotSupportedException();
    }

    // ── helpers ───────────────────────────────────────────────────────────

    /// <summary>An Album.Artist whose lazy load fails, as a database-backed one can.</summary>
    private sealed class ThrowingLazyArtist : NzbDrone.Core.Datastore.LazyLoaded<Artist>
    {
        public override void LazyLoad() => throw new InvalidOperationException("lazy load failed");
    }

    private static (Album Single, RecordingDeleteMediaFiles Delete, RecordingLogger Logger, SingleCleanupService Service) BackstopScenario(
        ExactAudioFollowupsTests.HistoryRepositoryProxy repository,
        bool twoTracks = false)
    {
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Leaked Single", "Single", monitored: false);
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService();
        var mediaFileService = new RecordingMediaFileService();
        if (twoTracks)
        {
            trackService
                .WithTracks(album.Id, Track("Song", 180000, "mbid-1", fileId: 11), Track("Other", 200000, "mbid-2", fileId: 12))
                .WithTracks(single.Id, Track("Song", 180000, "mbid-1", fileId: 21), Track("Other", 200000, "mbid-2", fileId: 22));
            mediaFileService.WithFiles(single.Id, File(21, single.Id, "/music/a.flac"), File(22, single.Id, "/music/b.flac"));
        }
        else
        {
            trackService
                .WithTracks(album.Id, Track("Song", 180000, "shared-mbid", fileId: 11))
                .WithTracks(single.Id, Track("Song", 180000, "shared-mbid", fileId: 21));
            mediaFileService.WithFiles(single.Id, File(21, single.Id, "/music/leaked-single.flac"));
        }

        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var logger = new RecordingLogger();
        var recorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);
        var service = new SingleCleanupService(albumService, trackService, mediaFileService, deleteMediaFiles, recorder, new StubInFlightProbe(), new RecordingFolderCleanup(), logger.Logger);
        return (single, deleteMediaFiles, logger, service);
    }

    private static (Album Single, RecordingAlbumService AlbumService, RecordingDeleteMediaFiles Delete, RecordingHistoryRecorder History, RecordingLogger Logger, SingleCleanupService Service) RecheckScenario()
    {
        var album = Album(100, "Album", "Album");
        var single = Album(200, "Leaked Single", "Single", monitored: false);
        var albumService = new RecordingAlbumService(album, single);
        var trackService = new RecordingTrackService()
            .WithTracks(album.Id, Track("Song", 180000, "shared-mbid", fileId: 11))
            .WithTracks(single.Id, Track("Song", 180000, "shared-mbid", fileId: 21));
        var mediaFileService = new RecordingMediaFileService().WithFiles(single.Id, File(21, single.Id, "/music/leaked-single.flac"));
        var deleteMediaFiles = new RecordingDeleteMediaFiles();
        var logger = new RecordingLogger();
        var history = new RecordingHistoryRecorder();
        history.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;
        history.CleanableGrabAlbumIds.Add(single.Id);
        var service = Service(albumService, trackService, mediaFileService, deleteMediaFiles, logger, history);
        return (single, albumService, deleteMediaFiles, history, logger, service);
    }

    // Lidarr's EmbeddedDocumentConverter serializes History Data with a camelCase
    // dictionary-key policy, so rows read back from the database carry camelCased keys.
    private static EntityHistory PluginRow(int id, int albumId, DateTime date, string action)
    {
        var row = new EntityHistory { Id = id, AlbumId = albumId, Date = date, EventType = EntityHistoryEventType.Unknown };
        row.Data["plugin"] = "UniqueSingles";
        row.Data["action"] = action;
        row.Data["reason"] = "test";
        return row;
    }

    private static EntityHistory GrabRow(int id, int albumId, DateTime date, string downloadId, string? releaseSource)
    {
        var row = new EntityHistory { Id = id, AlbumId = albumId, Date = date, EventType = EntityHistoryEventType.Grabbed, DownloadId = downloadId };
        if (releaseSource != null)
        {
            row.Data["releaseSource"] = releaseSource;
        }

        return row;
    }

    private static EntityHistory ImportRow(int id, int albumId, DateTime date, int fileId, string? downloadId)
    {
        var row = new EntityHistory { Id = id, AlbumId = albumId, Date = date, EventType = EntityHistoryEventType.TrackFileImported, DownloadId = downloadId! };
        row.Data["fileId"] = fileId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return row;
    }
}
