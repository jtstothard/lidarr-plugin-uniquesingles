using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.Music;
using NzbDrone.Core.Plugins;
using Xunit;

namespace UniqueSingles.Test;

/// <summary>
/// Log-level split for issue #64: routine scan decisions and skips log at Debug so Lidarr's
/// default Info log stays quiet during full-library scans, while actionable outcomes, state
/// and filesystem mutations, protection decisions, and scan summaries stay at Info.
/// </summary>
public partial class SingleCleanupServiceTests
{
    [Fact]
    public void ScanArtistWithOptions_RoutineDecisionsAndSkips_LogAtDebugOnly()
    {
        var artist = Artist();
        var album = Album(100, "Studio Album", "Album");
        var exclusiveSingle = Album(200, "Exclusive Single", "Single");
        var tier3SkipSingle = Album(201, "Tier 3 Skip Single", "Single");
        var userUnmonitoredSingle = Album(202, "User Unmonitored Single", "Single", monitored: false);
        var pluginUnmonitoredNoFilesSingle = Album(203, "Plugin Unmonitored Empty Single", "Single", monitored: false);
        var filelessSingle = Album(204, "Fileless Exclusive Single", "Single");
        var liveSingle = Album(205, "Live Single", "Single");
        liveSingle.SecondaryTypes = new List<SecondaryAlbumType> { SecondaryAlbumType.Live };
        var unknownSecondarySingle = Album(206, "Unknown Secondary Single", "Single");
        unknownSecondarySingle.SecondaryTypes = null!;

        var albums = new RecordingAlbumService(
            album,
            exclusiveSingle,
            tier3SkipSingle,
            userUnmonitoredSingle,
            pluginUnmonitoredNoFilesSingle,
            filelessSingle,
            liveSingle,
            unknownSecondarySingle);

        var tracks = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Hit Song", 180000, "album-hit", fileId: 11),
                Track("Different Length Song", 240000, "album-diff", fileId: 12))
            .WithTracks(exclusiveSingle.Id,
                Track("Hit Song", 180500, "single-hit", fileId: 21),
                Track("Exclusive B-Side", 195000, "single-b", fileId: 22))
            .WithTracks(tier3SkipSingle.Id,
                Track("Different Length Song", 180000, "single-diff", fileId: 23))
            .WithTracks(pluginUnmonitoredNoFilesSingle.Id,
                Track("Hit Song", 180000, "album-hit", fileId: 0))
            .WithTracks(filelessSingle.Id,
                Track("Unmatched Fileless Track", 200000, "fileless-mbid", fileId: 0))
            .WithTracks(liveSingle.Id,
                Track("Hit Song", 180000, "album-hit", fileId: 24))
            .WithTracks(unknownSecondarySingle.Id,
                Track("Hit Song", 180000, "album-hit", fileId: 25));

        var mediaFiles = new RecordingMediaFileService()
            .WithFiles(exclusiveSingle.Id,
                File(21, exclusiveSingle.Id, "/music/exclusive/hit.flac"),
                File(22, exclusiveSingle.Id, "/music/exclusive/bside.flac"))
            .WithFiles(tier3SkipSingle.Id,
                File(23, tier3SkipSingle.Id, "/music/tier3/song.flac"))
            .WithFiles(liveSingle.Id,
                File(24, liveSingle.Id, "/music/live/hit.flac"))
            .WithFiles(unknownSecondarySingle.Id,
                File(25, unknownSecondarySingle.Id, "/music/unknown/hit.flac"));

        var history = new RecordingHistoryRecorder();
        history.Provenance[pluginUnmonitoredNoFilesSingle.Id] = UnmonitorProvenance.PluginUnmonitored;

        using var logger = new RecordingLogger();
        var service = Service(albums, tracks, mediaFiles, new RecordingDeleteMediaFiles(), logger, history);
        var options = new SingleCleanupOptions(
            3000,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" },
            Tier3Action.Skip,
            eagerUnmonitorRedundantSingles: true);

        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(7, result.CandidatesChecked);
        Assert.Equal(0, result.Cleaned);
        Assert.Equal(1, result.KeepExclusive);
        Assert.Equal(6, result.Skipped);
        Assert.Equal(0, result.ReviewNeeded);

        // A routine artist scan emits zero Info lines.
        Assert.Empty(logger.InfoMessages);

        // Every routine line is preserved at Debug.
        Assert.Contains(logger.DebugMessages, m => m.Contains("UniqueSingles scan start:", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("outcome=keep-exclusive", StringComparison.Ordinal) && m.Contains("singleId=200", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("UniqueSingles track-evidence:", StringComparison.Ordinal) && m.Contains("singleId=200", StringComparison.Ordinal) && m.Contains("Exclusive B-Side", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("outcome=cleanup-skipped", StringComparison.Ordinal) && m.Contains("singleId=201", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("UniqueSingles track-evidence:", StringComparison.Ordinal) && m.Contains("singleId=201", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=already-unmonitored", StringComparison.Ordinal) && m.Contains("singleId=202", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=already-unmonitored", StringComparison.Ordinal) && m.Contains("singleId=203", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=no-downloaded-single-tracks-not-tier1-or-tier2", StringComparison.Ordinal) && m.Contains("singleId=204", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=candidate-excluded-secondary-type", StringComparison.Ordinal) && m.Contains("singleId=205", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=candidate-secondary-types-unknown", StringComparison.Ordinal) && m.Contains("singleId=206", StringComparison.Ordinal));
    }

    [Fact]
    public void ScanArtistWithOptions_ActionableOutcomesAndMutations_LogAtInfo_WhileRoutineStaysAtDebug()
    {
        var artist = Artist();
        var album = Album(100, "Studio Album", "Album");
        var cleanableSingle = Album(200, "Cleanable Single", "Single");
        var reviewSingle = Album(201, "Review Single", "Single");
        var tier1FilelessSingle = Album(202, "Tier 1 Fileless Single", "Single");
        var tier2FilelessSingle = Album(203, "Tier 2 Fileless Single", "Single");
        var inFlightSingle = Album(204, "In-Flight Single", "Single");
        var remonitoredSingle = Album(205, "User Remonitored Single", "Single");
        var leakCleanSingle = Album(206, "Leaked Race Single", "Single", monitored: false);
        var leakKeepSingle = Album(207, "User Fetched After Unmonitor", "Single", monitored: false);
        var exclusiveSingle = Album(208, "Routine Exclusive Single", "Single");
        var unmonitoredSingle = Album(209, "Routine Already Unmonitored", "Single", monitored: false);

        var albums = new RecordingAlbumService(
            album,
            cleanableSingle,
            reviewSingle,
            tier1FilelessSingle,
            tier2FilelessSingle,
            inFlightSingle,
            remonitoredSingle,
            leakCleanSingle,
            leakKeepSingle,
            exclusiveSingle,
            unmonitoredSingle);

        var tracks = new RecordingTrackService()
            .WithTracks(album.Id,
                Track("Hit Song", 180000, "album-hit-mbid", fileId: 11),
                Track("Long Song", 240000, "album-long-mbid", fileId: 12))
            .WithTracks(cleanableSingle.Id,
                Track("Hit Song", 180500, "single-clean-mbid", fileId: 21))
            .WithTracks(reviewSingle.Id,
                Track("Long Song", 180000, "single-review-mbid", fileId: 22))
            .WithTracks(tier1FilelessSingle.Id,
                Track("Hit Song", 180000, "album-hit-mbid", fileId: 0))
            .WithTracks(tier2FilelessSingle.Id,
                Track("Hit Song", 180500, "single-tier2-mbid", fileId: 0))
            .WithTracks(inFlightSingle.Id,
                Track("Hit Song", 180500, "single-inflight-mbid", fileId: 0))
            .WithTracks(remonitoredSingle.Id,
                Track("Hit Song", 180500, "single-remon-mbid", fileId: 23))
            .WithTracks(leakCleanSingle.Id,
                Track("Hit Song", 180500, "single-leak-clean-mbid", fileId: 24))
            .WithTracks(leakKeepSingle.Id,
                Track("Hit Song", 180500, "single-leak-keep-mbid", fileId: 25))
            .WithTracks(exclusiveSingle.Id,
                Track("Exclusive Only", 190000, "single-excl-mbid", fileId: 26));

        var mediaFiles = new RecordingMediaFileService()
            .WithFiles(cleanableSingle.Id, File(21, cleanableSingle.Id, "/music/clean/hit.flac"))
            .WithFiles(reviewSingle.Id, File(22, reviewSingle.Id, "/music/review/long.flac"))
            .WithFiles(remonitoredSingle.Id, File(23, remonitoredSingle.Id, "/music/remon/hit.flac"))
            .WithFiles(leakCleanSingle.Id, File(24, leakCleanSingle.Id, "/music/leak-clean/hit.flac"))
            .WithFiles(leakKeepSingle.Id, File(25, leakKeepSingle.Id, "/music/leak-keep/hit.flac"))
            .WithFiles(exclusiveSingle.Id, File(26, exclusiveSingle.Id, "/music/excl/only.flac"));

        var history = new RecordingHistoryRecorder();
        history.Provenance[remonitoredSingle.Id] = UnmonitorProvenance.UserRemonitored;
        history.Provenance[leakCleanSingle.Id] = UnmonitorProvenance.PluginUnmonitored;
        history.CleanableGrabAlbumIds.Add(leakCleanSingle.Id);
        history.Provenance[leakKeepSingle.Id] = UnmonitorProvenance.PluginUnmonitored;

        var probe = new StubInFlightProbe();
        probe.InFlightAlbumIds.Add(inFlightSingle.Id);

        using var logger = new RecordingLogger();
        var service = Service(albums, tracks, mediaFiles, new RecordingDeleteMediaFiles(), logger, history, probe);
        var options = new SingleCleanupOptions(
            3000,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Album" },
            Tier3Action.FlagOnly,
            eagerUnmonitorRedundantSingles: true);

        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(10, result.CandidatesChecked);
        Assert.Equal(4, result.Cleaned);
        Assert.Equal(1, result.ReviewNeeded);
        Assert.Equal(1, result.KeepExclusive);
        Assert.Equal(5, result.Skipped);

        // Actionable outcomes, track evidence, mutations, and #71 protection decisions stay at Info.
        Assert.Contains(logger.InfoMessages, m => m.Contains("outcome=cleanup-approved", StringComparison.Ordinal) && m.Contains("singleId=200", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("UniqueSingles track-evidence:", StringComparison.Ordinal) && m.Contains("singleId=200", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("UniqueSingles unmonitor success:", StringComparison.Ordinal) && m.Contains("singleId=200", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("UniqueSingles delete success:", StringComparison.Ordinal) && m.Contains("singleId=200", StringComparison.Ordinal));

        Assert.Contains(logger.InfoMessages, m => m.Contains("outcome=unresolved-review", StringComparison.Ordinal) && m.Contains("singleId=201", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("UniqueSingles track-evidence:", StringComparison.Ordinal) && m.Contains("singleId=201", StringComparison.Ordinal));

        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=tier1-mbid-matches-no-files", StringComparison.Ordinal) && m.Contains("singleId=202", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=tier2-matches-no-files", StringComparison.Ordinal) && m.Contains("singleId=203", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=download-in-flight", StringComparison.Ordinal) && m.Contains("singleId=204", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=user-remonitored", StringComparison.Ordinal) && m.Contains("singleId=205", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=plugin-unmonitored-has-files", StringComparison.Ordinal) && m.Contains("singleId=206", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("UniqueSingles delete success:", StringComparison.Ordinal) && m.Contains("singleId=206", StringComparison.Ordinal));
        Assert.Contains(logger.InfoMessages, m => m.Contains("reason=leak-backstop-not-race", StringComparison.Ordinal) && m.Contains("singleId=207", StringComparison.Ordinal));

        // Routine lines in the same scan stay at Debug and do not appear at Info.
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("UniqueSingles scan start:", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("outcome=keep-exclusive", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("singleId=208", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.InfoMessages, m => m.Contains("reason=already-unmonitored", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("UniqueSingles scan start:", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("outcome=keep-exclusive", StringComparison.Ordinal) && m.Contains("singleId=208", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("UniqueSingles track-evidence:", StringComparison.Ordinal) && m.Contains("singleId=208", StringComparison.Ordinal));
        Assert.Contains(logger.DebugMessages, m => m.Contains("reason=already-unmonitored", StringComparison.Ordinal) && m.Contains("singleId=209", StringComparison.Ordinal));
    }

    [Fact]
    public void ExactAudio_RoutineKeepLogsAtDebug_WhileReviewAndCompleteReportLogAtInfo()
    {
        var artist = Artist();
        var source = Album(100, "Retained Album", "Album");
        var routineKeep = Album(200, "Routine Exclusive Single", "Single");
        var reviewDiff = Album(201, "Review Different Audio Single", "Single");
        var completeMatch = Album(202, "Exact Duplicate Single", "Single");

        var sourceTrack = Track("Song", 900000, "source-mbid", 11);
        sourceTrack.Id = 1;

        var keepTrack = Track("Song", 100000, "keep-a", 21);
        keepTrack.Id = 10;
        var keepExclusive = Track("Exclusive B-Side", 100000, "keep-b", 22);
        keepExclusive.Id = 11;

        var reviewTrack = Track("Song", 100000, "review-a", 23);
        reviewTrack.Id = 20;

        var matchTrack = Track("Song", 100000, "match-a", 24);
        matchTrack.Id = 30;

        var albums = new RecordingAlbumService(source, routineKeep, reviewDiff, completeMatch);
        var tracks = new RecordingTrackService()
            .WithTracks(source.Id, sourceTrack)
            .WithTracks(routineKeep.Id, keepTrack, keepExclusive)
            .WithTracks(reviewDiff.Id, reviewTrack)
            .WithTracks(completeMatch.Id, matchTrack);
        var files = new RecordingMediaFileService()
            .WithFiles(source.Id, File(11, source.Id, AudioFixture("same-tags.flac")))
            .WithFiles(routineKeep.Id,
                File(21, routineKeep.Id, AudioFixture("late-sample.flac")),
                File(22, routineKeep.Id, AudioFixture("late-sample.flac")))
            .WithFiles(reviewDiff.Id, File(23, reviewDiff.Id, AudioFixture("late-sample.flac")))
            .WithFiles(completeMatch.Id, File(24, completeMatch.Id, AudioFixture("original.flac")));

        using var log = new RecordingLogger();
        var service = Service(albums, tracks, files, new RecordingDeleteMediaFiles(), log);
        var options = new UniqueSinglesSettings { ExactAudioAnalysis = true }.ToCleanupOptions();

        var result = service.ScanArtistWithOptions(artist, options);

        Assert.Equal(1, result.KeepExclusive);
        Assert.Equal(1, result.ReviewNeeded);
        Assert.Equal(1, result.ExactAudioReports);

        // Routine keep-exclusive exact-audio lines go to Debug only.
        Assert.DoesNotContain(log.InfoMessages, m => m.Contains("candidateReleaseId=200", StringComparison.Ordinal));
        Assert.Contains(log.DebugMessages, m => m.Contains("UniqueSingles exact-audio:", StringComparison.Ordinal) && m.Contains("candidateReleaseId=200", StringComparison.Ordinal));
        Assert.Contains(log.DebugMessages, m => m.Contains("UniqueSingles exact-audio release:", StringComparison.Ordinal) && m.Contains("candidateReleaseId=200", StringComparison.Ordinal) && m.Contains("decision=unresolved-audio", StringComparison.Ordinal));

        // Review-needed exact-audio lines stay at Info.
        Assert.Contains(log.InfoMessages, m => m.Contains("UniqueSingles exact-audio:", StringComparison.Ordinal) && m.Contains("candidateReleaseId=201", StringComparison.Ordinal) && m.Contains("status=Different", StringComparison.Ordinal));
        Assert.Contains(log.InfoMessages, m => m.Contains("UniqueSingles exact-audio release:", StringComparison.Ordinal) && m.Contains("candidateReleaseId=201", StringComparison.Ordinal) && m.Contains("decision=unresolved-audio", StringComparison.Ordinal) && m.Contains("reviewPriority=True", StringComparison.Ordinal));

        // Report-only exact-audio duplicate lines stay at Info.
        Assert.Contains(log.InfoMessages, m => m.Contains("UniqueSingles exact-audio:", StringComparison.Ordinal) && m.Contains("candidateReleaseId=202", StringComparison.Ordinal) && m.Contains("status=VerifiedExact", StringComparison.Ordinal));
        Assert.Contains(log.InfoMessages, m => m.Contains("UniqueSingles exact-audio release:", StringComparison.Ordinal) && m.Contains("candidateReleaseId=202", StringComparison.Ordinal) && m.Contains("decision=report-only-exact-duplicate", StringComparison.Ordinal));
    }
}
