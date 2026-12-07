using System;
using System.Collections.Generic;
using System.Linq;
using DryIoc;
using DryIoc.Microsoft.DependencyInjection;
using NLog;
using NLog.Config;
using NLog.Targets;
using NzbDrone.Common.Composition.Extensions;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Extras.Metadata;
using NzbDrone.Core.History;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;
using NzbDrone.Core.Music.Events;
using NzbDrone.Core.Notifications;
using NzbDrone.Core.Plugins;
using Xunit;

namespace UniqueSingles.Test;

/// <summary>
/// Unit and integration tests for <see cref="UniqueSinglesClearRemonitorCommand"/> and
/// <see cref="UniqueSinglesClearRemonitorCommandService"/> (#78).
/// </summary>
public class UniqueSinglesClearRemonitorCommandTests
{
    [Fact]
    public void Execute_NullCommand_ThrowsArgumentNullException()
    {
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(
            new StubAlbumService(),
            new StubArtistService(),
            new StubHistoryRecorder(),
            logger.Logger);

        Assert.Throws<ArgumentNullException>(() => service.Execute(null!));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    public void Execute_NoTargetAndClearAllFalse_IsSafeNoOp(int? albumId, bool clearAll)
    {
        var protectedSingle = Single(200, "Protected", monitored: true);
        var albumService = new StubAlbumService(protectedSingle);
        var history = new StubHistoryRecorder();
        history.Provenance[protectedSingle.Id] = UnmonitorProvenance.UserRemonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand
        {
            AlbumId = albumId,
            AlbumIds = new List<int>(),
            ClearAll = clearAll,
        };

        service.Execute(command);

        Assert.Empty(history.Cleared);
        Assert.Empty(albumService.GetAlbumCalls);
        Assert.Equal(0, albumService.GetAllAlbumsCalls);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.True(protectedSingle.Monitored);
        Assert.Equal(UnmonitorProvenance.UserRemonitored, history.GetProvenance(protectedSingle.Id));
        Assert.Contains("No target specified", command.CompletionMessage, StringComparison.OrdinalIgnoreCase);
        Assert.True(logger.HasLogAtLevel("Warn", "reason=no-target-specified"));
    }

    [Fact]
    public void Execute_SingleAlbumId_ClearsUserRemonitoredWithoutMutatingMonitoredState()
    {
        var artist = Artist(42, "Artist");
        var single = Single(200, "Protected Single", monitored: true, artist: artist);
        var albumService = new StubAlbumService(single);
        var history = new StubHistoryRecorder();
        history.Provenance[single.Id] = UnmonitorProvenance.UserRemonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand { AlbumId = single.Id };

        service.Execute(command);

        var cleared = Assert.Single(history.Cleared);
        Assert.Equal(single.Id, cleared.AlbumId);
        Assert.Equal(artist.Id, cleared.Artist?.Id);
        Assert.Equal(UnmonitorProvenance.None, history.GetProvenance(single.Id));
        // Never unmonitors directly.
        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Contains("Cleared UniqueSingles protection for 1 release(s) (0 skipped, 0 failed).", command.CompletionMessage);
        Assert.True(logger.HasLogAtLevel("Info", "cleared=1 skipped=0 failed=0"));
    }

    [Fact]
    public void Execute_SingleAlbumId_ClearsMonitoredAlbumWithStandingPluginUnmonitoredProvenance()
    {
        var artist = Artist(42, "Artist");
        var single = Single(200, "Standing Protected", monitored: true, artist: artist);
        var albumService = new StubAlbumService(single);
        var history = new StubHistoryRecorder();
        history.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand { AlbumId = single.Id };

        service.Execute(command);

        Assert.Single(history.Cleared);
        Assert.Equal(UnmonitorProvenance.None, history.GetProvenance(single.Id));
        Assert.True(single.Monitored);
        Assert.Empty(albumService.SetMonitoredCalls);
    }

    [Fact]
    public void Execute_UnmonitoredAlbumWithPluginUnmonitoredProvenance_IsSkippedToPreserveLeakBackstop()
    {
        var single = Single(200, "Unmonitored By Plugin", monitored: false);
        var albumService = new StubAlbumService(single);
        var history = new StubHistoryRecorder();
        history.Provenance[single.Id] = UnmonitorProvenance.PluginUnmonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand { AlbumId = single.Id };

        service.Execute(command);

        Assert.Empty(history.Cleared);
        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, history.GetProvenance(single.Id));
        Assert.Contains("0 release(s) (1 skipped, 0 failed)", command.CompletionMessage);
    }

    [Fact]
    public void Execute_MultipleAlbumIds_ClearsOnlyProtectedDeduplicatesAndHandlesMissingIds()
    {
        var artist = Artist(42, "Artist");
        var userRemonitored = Single(200, "User Remonitored", monitored: true, artist: artist);
        var standingMonitored = Single(201, "Standing Monitored", monitored: true, artist: artist);
        var unprotected = Single(202, "Normal Single", monitored: true, artist: artist);
        var pluginUnmonitored = Single(203, "Plugin Unmonitored", monitored: false, artist: artist);
        var albumService = new StubAlbumService(userRemonitored, standingMonitored, unprotected, pluginUnmonitored);
        var history = new StubHistoryRecorder();
        history.Provenance[userRemonitored.Id] = UnmonitorProvenance.UserRemonitored;
        history.Provenance[standingMonitored.Id] = UnmonitorProvenance.PluginUnmonitored;
        history.Provenance[unprotected.Id] = UnmonitorProvenance.None;
        history.Provenance[pluginUnmonitored.Id] = UnmonitorProvenance.PluginUnmonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand
        {
            AlbumId = 200, // duplicated in AlbumIds below
            AlbumIds = new List<int> { 200, 201, 202, 203, 999, 0, -2 },
        };

        service.Execute(command);

        Assert.Equal(new[] { 200, 201 }, history.Cleared.Select(c => c.AlbumId).ToArray());
        Assert.Equal(UnmonitorProvenance.None, history.GetProvenance(200));
        Assert.Equal(UnmonitorProvenance.None, history.GetProvenance(201));
        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, history.GetProvenance(203));
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.Contains("2 release(s) (3 skipped, 0 failed)", command.CompletionMessage);
        Assert.True(logger.HasLogAtLevel("Info", "scope=targeted cleared=2 skipped=3 failed=0"));
    }

    [Fact]
    public void Execute_MissingAlbumThrowsModelNotFoundException_CountsAsSkippedAndContinues()
    {
        var artist = Artist(42, "Artist");
        var protectedSingle = Single(200, "Protected", monitored: true, artist: artist);
        var albumService = new StubAlbumService(protectedSingle) { ThrowModelNotFoundOnMissing = true };
        var history = new StubHistoryRecorder();
        history.Provenance[protectedSingle.Id] = UnmonitorProvenance.UserRemonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand
        {
            AlbumIds = new List<int> { 999, 200 },
        };

        service.Execute(command);

        Assert.Equal(new[] { 200 }, history.Cleared.Select(c => c.AlbumId).ToArray());
        Assert.Contains("1 release(s) (1 skipped, 0 failed)", command.CompletionMessage);
    }

    [Fact]
    public void Execute_ClearAllTrue_ClearsAllProtectedAlbumsAcrossLibraryAndSkipsUnprotected()
    {
        var artist = Artist(42, "Artist");
        var protected1 = Single(200, "User Remonitored Monitored", monitored: true, artist: artist);
        var protected2 = Single(201, "User Remonitored Unmonitored", monitored: false, artist: artist);
        var protected3 = Single(202, "Standing Monitored", monitored: true, artist: artist);
        var unprotected1 = Single(203, "No Row", monitored: true, artist: artist);
        var unprotected2 = Single(204, "Plugin Unmonitored", monitored: false, artist: artist);
        var albumService = new StubAlbumService(protected1, protected2, protected3, unprotected1, unprotected2);
        var history = new StubHistoryRecorder();
        history.Provenance[200] = UnmonitorProvenance.UserRemonitored;
        history.Provenance[201] = UnmonitorProvenance.UserRemonitored;
        history.Provenance[202] = UnmonitorProvenance.PluginUnmonitored;
        history.Provenance[203] = UnmonitorProvenance.None;
        history.Provenance[204] = UnmonitorProvenance.PluginUnmonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand { ClearAll = true };

        service.Execute(command);

        Assert.Equal(1, albumService.GetAllAlbumsCalls);
        Assert.Equal(new[] { 200, 201, 202 }, history.Cleared.Select(c => c.AlbumId).ToArray());
        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, history.GetProvenance(204));
        Assert.Empty(albumService.SetMonitoredCalls);
        Assert.True(protected1.Monitored);
        Assert.False(protected2.Monitored);
        Assert.True(protected3.Monitored);
        Assert.Contains("3 release(s) (2 skipped, 0 failed)", command.CompletionMessage);
        Assert.True(logger.HasLogAtLevel("Info", "scope=clear-all cleared=3 skipped=2 failed=0"));
    }

    [Fact]
    public void Execute_ClearAll_SkipsNonSinglesWithoutQueryingHistory()
    {
        var artist = Artist(42, "Artist");
        var studioAlbum = new Album { Id = 100, Title = "LP", AlbumType = "Album", Monitored = true, Artist = artist };
        var ep = new Album { Id = 101, Title = "EP", AlbumType = "EP", Monitored = true, Artist = artist };
        var protectedSingle = Single(200, "Protected Single", monitored: true, artist: artist);
        var albumService = new StubAlbumService(studioAlbum, ep, protectedSingle);
        var history = new StubHistoryRecorder();
        history.Provenance[100] = UnmonitorProvenance.UserRemonitored;
        history.Provenance[200] = UnmonitorProvenance.UserRemonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand { ClearAll = true };

        service.Execute(command);

        Assert.Equal(new[] { 200 }, history.Cleared.Select(c => c.AlbumId).ToArray());
        Assert.Contains("1 release(s) (0 skipped, 0 failed)", command.CompletionMessage);
    }

    [Fact]
    public void Execute_ClearAll_AbortsEarlyAfterConsecutiveUnknownFailures()
    {
        var artist = Artist(42, "Artist");
        var singles = Enumerable.Range(200, 8)
            .Select(id => Single(id, $"Single {id}", monitored: true, artist: artist))
            .ToArray();
        var albumService = new StubAlbumService(singles);
        var history = new StubHistoryRecorder();
        foreach (var s in singles)
        {
            history.Provenance[s.Id] = UnmonitorProvenance.Unknown;
        }

        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand { ClearAll = true };

        service.Execute(command);

        Assert.Empty(history.Cleared);
        Assert.Contains("Aborted clear-remonitor early", command.CompletionMessage);
        Assert.Contains("5 failed", command.CompletionMessage);
        Assert.True(logger.HasLogAtLevel("Warn", "reason=consecutive-unknown-abort"));
        Assert.True(logger.HasLogAtLevel("Info", "abortedEarly=True"));
    }

    [Fact]
    public void Execute_UnknownProvenance_NeverOverwritesAndRecordsFailure()
    {
        var artist = Artist(42, "Artist");
        var unknownAlbum = Single(200, "Unreadable History", monitored: true, artist: artist);
        var protectedAlbum = Single(201, "Readable Protected", monitored: true, artist: artist);
        var albumService = new StubAlbumService(unknownAlbum, protectedAlbum);
        var history = new StubHistoryRecorder();
        history.Provenance[200] = UnmonitorProvenance.Unknown;
        history.Provenance[201] = UnmonitorProvenance.UserRemonitored;
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand
        {
            AlbumIds = new List<int> { 200, 201 },
        };

        service.Execute(command);

        Assert.Equal(new[] { 201 }, history.Cleared.Select(c => c.AlbumId).ToArray());
        Assert.Equal(UnmonitorProvenance.Unknown, history.GetProvenance(200));
        Assert.Equal(UnmonitorProvenance.None, history.GetProvenance(201));
        Assert.Contains("1 release(s) (0 skipped, 1 failed)", command.CompletionMessage);
        Assert.True(logger.HasLogAtLevel("Warn", "reason=provenance-unknown"));
    }

    [Fact]
    public void Execute_HistoryWriteFailure_RecordsFailureAndContinuesRemainingAlbums()
    {
        var artist = Artist(42, "Artist");
        var failing = Single(200, "Failing Write", monitored: true, artist: artist);
        var succeeding = Single(201, "Succeeding Write", monitored: true, artist: artist);
        var albumService = new StubAlbumService(failing, succeeding);
        var history = new StubHistoryRecorder();
        history.Provenance[200] = UnmonitorProvenance.UserRemonitored;
        history.Provenance[201] = UnmonitorProvenance.UserRemonitored;
        history.FailClearForAlbumIds.Add(200);
        using var logger = new TestLogger();
        var service = new UniqueSinglesClearRemonitorCommandService(albumService, new StubArtistService(artist), history, logger.Logger);
        var command = new UniqueSinglesClearRemonitorCommand
        {
            AlbumIds = new List<int> { 200, 201 },
        };

        service.Execute(command);

        Assert.Equal(new[] { 201 }, history.Cleared.Select(c => c.AlbumId).ToArray());
        Assert.Equal(UnmonitorProvenance.UserRemonitored, history.GetProvenance(200));
        Assert.Equal(UnmonitorProvenance.None, history.GetProvenance(201));
        Assert.Contains("1 release(s) (0 skipped, 1 failed)", command.CompletionMessage);
        Assert.True(logger.HasLogAtLevel("Warn", "reason=history-write-failed"));
    }

    [Fact]
    public void EndToEnd_ClearRemonitorCommand_AllowsSubsequentEagerUnmonitorAndPreservesHistoryAudit()
    {
        var artist = Artist(42, "Jeff Rosenstock");
        var album = new Album { Id = 100, Title = "HELLMODE", AlbumType = "Album", Monitored = true, Artist = artist };
        var single = Single(200, "HEALMODE", monitored: true, artist: artist);
        var albumService = new StubAlbumService(album, single);
        var artistService = new StubArtistService(artist);
        var trackService = new StubTrackService()
            .WithTracks(album.Id, new Track { Title = "HEALMODE", Duration = 180000, ForeignRecordingId = "shared-mbid", TrackFileId = 11 })
            .WithTracks(single.Id, new Track { Title = "HEALMODE", Duration = 180000, ForeignRecordingId = "shared-mbid", TrackFileId = 0 });
        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        using var logger = new TestLogger();
        var historyRecorder = new UniqueSinglesHistoryRecorder(repository.AsRepository(), logger.Logger);

        var metadataFactory = System.Reflection.DispatchProxy.Create<IMetadataFactory, EagerSingleUnmonitorServiceTests.MetadataFactoryProxy>();
        var eager = new EagerSingleUnmonitorService(
            albumService,
            trackService,
            artistService,
            historyRecorder,
            new SingleCleanupServiceTests.StubInFlightProbe(),
            new Lazy<INotificationFactory>(() => new EmptyNotificationFactory()),
            new Lazy<IMetadataFactory>(() => metadataFactory),
            logger.Logger);
        var clearService = new UniqueSinglesClearRemonitorCommandService(albumService, artistService, historyRecorder, logger.Logger);

        // 1. Plugin eagerly unmonitors the redundant single.
        eager.Handle(new AlbumUpdatedEvent(single));
        Assert.False(single.Monitored);
        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, historyRecorder.GetProvenance(single.Id));

        // 2. User re-monitors the single -> UserRemonitor row protects it.
        single.Monitored = true;
        eager.Handle(new AlbumEditedEvent(single, single));
        Assert.Equal(UnmonitorProvenance.UserRemonitored, historyRecorder.GetProvenance(single.Id));
        eager.Handle(new AlbumUpdatedEvent(single));
        Assert.True(single.Monitored);

        // 3. User runs UniqueSinglesClearRemonitor escape hatch -> protection cleared, still monitored for now.
        var clearCmd = new UniqueSinglesClearRemonitorCommand { AlbumId = single.Id };
        clearService.Execute(clearCmd);
        Assert.Equal(UnmonitorProvenance.None, historyRecorder.GetProvenance(single.Id));
        Assert.True(single.Monitored);

        // 4. Next lifecycle event evaluates normally and unmonitors the redundant single again.
        eager.Handle(new AlbumUpdatedEvent(single));
        Assert.False(single.Monitored);
        Assert.Equal(UnmonitorProvenance.PluginUnmonitored, historyRecorder.GetProvenance(single.Id));

        // Full append-only History trail preserved: Unmonitor -> UserRemonitor -> UserRemonitorCleared -> Unmonitor.
        Assert.Equal(
            new[]
            {
                UniqueSinglesHistoryRecorder.UnmonitorAction,
                UniqueSinglesHistoryRecorder.UserRemonitorAction,
                UniqueSinglesHistoryRecorder.UserRemonitorClearedAction,
                UniqueSinglesHistoryRecorder.UnmonitorAction,
            },
            repository.Rows.Select(r => r.Data[UniqueSinglesHistoryRecorder.ActionKey]).ToArray());
    }

    [Fact]
    public void DryIocContainer_ResolvesClearRemonitorCommandExecutorCleanly()
    {
        using var container = new Container(rules => rules.WithNzbDroneRules());
        var types = new[]
        {
            typeof(UniqueSinglesClearRemonitorCommandService),
            typeof(UniqueSinglesHistoryRecorder),
        };
        container.RegisterMany(types, serviceTypeCondition: t => t.IsInterface && !t.FullName!.StartsWith("System"), reuse: Reuse.Singleton);
        container.RegisterMany(types, serviceTypeCondition: t => !t.IsInterface && !t.FullName!.StartsWith("System"), reuse: Reuse.Transient);

        var repository = ExactAudioFollowupsTests.HistoryRepositoryProxy.Create();
        using var logger = new TestLogger();
        container.RegisterInstance<IAlbumService>(new StubAlbumService());
        container.RegisterInstance<IArtistService>(new StubArtistService());
        container.RegisterInstance<IHistoryRepository>(repository.AsRepository());
        container.RegisterInstance(logger.Logger);

        var services = new NzbDrone.Common.ServiceFactory(container.GetServiceProvider());
        var executors = services.BuildAll<IExecute<UniqueSinglesClearRemonitorCommand>>().ToList();

        var executor = Assert.Single(executors);
        Assert.IsType<UniqueSinglesClearRemonitorCommandService>(executor);
    }

    private static Artist Artist(int id, string name) => new() { Id = id, Name = name, Monitored = true };

    private static Album Single(int id, string title, bool monitored, Artist? artist = null)
    {
        var album = new Album
        {
            Id = id,
            Title = title,
            AlbumType = "Single",
            Monitored = monitored,
        };
        if (artist != null)
        {
            album.Artist = artist;
        }

        return album;
    }

    private sealed class StubAlbumService : IAlbumService
    {
        private readonly List<Album> _albums;

        public StubAlbumService(params Album[] albums) => _albums = albums.ToList();

        public bool ThrowModelNotFoundOnMissing { get; set; }
        public List<int> GetAlbumCalls { get; } = new();
        public int GetAllAlbumsCalls { get; private set; }
        public List<(int AlbumId, bool Monitored)> SetMonitoredCalls { get; } = new();

        public Album GetAlbum(int albumId)
        {
            GetAlbumCalls.Add(albumId);
            var album = _albums.FirstOrDefault(a => a.Id == albumId);
            if (album == null && ThrowModelNotFoundOnMissing)
            {
                throw new ModelNotFoundException(typeof(Album), albumId);
            }

            return album!;
        }

        public List<Album> GetAllAlbums()
        {
            GetAllAlbumsCalls++;
            return _albums.ToList();
        }

        public List<Album> GetAlbumsByArtist(int artistId) => _albums.ToList();
        public List<Album> GetAlbums(IEnumerable<int> albumIds) => _albums.Where(a => albumIds.Contains(a.Id)).ToList();

        public void SetAlbumMonitored(int albumId, bool monitored)
        {
            SetMonitoredCalls.Add((albumId, monitored));
            var album = _albums.FirstOrDefault(a => a.Id == albumId);
            if (album != null)
            {
                album.Monitored = monitored;
            }
        }

        public void SetMonitored(IEnumerable<int> ids, bool monitored) { foreach (var id in ids) SetAlbumMonitored(id, monitored); }
        public List<Album> GetArtistAlbumsWithFiles(Artist artist) => _albums.ToList();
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
        public PagingSpec<Album> AlbumsWithoutFiles(PagingSpec<Album> pagingSpec) => throw new NotSupportedException();
        public List<Album> AlbumsBetweenDates(DateTime start, DateTime end, bool includeUnmonitored) => throw new NotSupportedException();
        public List<Album> ArtistAlbumsBetweenDates(Artist artist, DateTime start, DateTime end, bool includeUnmonitored) => throw new NotSupportedException();
        public void InsertMany(List<Album> albums) => throw new NotSupportedException();
        public void UpdateMany(List<Album> albums) => throw new NotSupportedException();
        public void DeleteMany(List<Album> albums) => throw new NotSupportedException();
        public void SetAddOptions(IEnumerable<Album> albums) => throw new NotSupportedException();
        public Album FindAlbumByRelease(string albumReleaseId) => throw new NotSupportedException();
        public Album FindAlbumByTrackId(int trackId) => throw new NotSupportedException();
    }

    private sealed class StubArtistService : IArtistService
    {
        private readonly Dictionary<int, Artist> _artists;

        public StubArtistService(params Artist[] artists) => _artists = artists.ToDictionary(a => a.Id);

        public Artist GetArtist(int artistId) => _artists.TryGetValue(artistId, out var artist) ? artist : throw new ModelNotFoundException(typeof(Artist), artistId);
        public Artist GetArtistByMetadataId(int artistMetadataId) => _artists.Values.First();
        public List<Artist> GetAllArtists() => _artists.Values.ToList();
        public List<Artist> GetArtists(IEnumerable<int> artistIds) => throw new NotSupportedException();
        public Artist AddArtist(Artist newArtist, bool doRefresh) => throw new NotSupportedException();
        public List<Artist> AddArtists(List<Artist> newArtists, bool doRefresh) => throw new NotSupportedException();
        public Artist FindById(string foreignArtistId) => throw new NotSupportedException();
        public Artist FindByName(string title) => throw new NotSupportedException();
        public Artist FindByNameInexact(string title) => throw new NotSupportedException();
        public List<Artist> GetCandidates(string title) => throw new NotSupportedException();
        public void DeleteArtist(int artistId, bool deleteFiles, bool addImportListExclusion = false) => throw new NotSupportedException();
        public void DeleteArtists(List<int> artistIds, bool deleteFiles, bool addImportListExclusion = false) => throw new NotSupportedException();
        public Dictionary<int, List<int>> GetAllArtistsTags() => throw new NotSupportedException();
        public List<Artist> AllForTag(int tagId) => throw new NotSupportedException();
        public Artist UpdateArtist(Artist artist, bool publishUpdatedEvent = true) => throw new NotSupportedException();
        public List<Artist> UpdateArtists(List<Artist> artist, bool useExistingRelativeFolder) => throw new NotSupportedException();
        public Dictionary<int, string> AllArtistPaths() => throw new NotSupportedException();
        public bool ArtistPathExists(string folder) => throw new NotSupportedException();
        public void RemoveAddOptions(Artist artist) => throw new NotSupportedException();
    }

    private sealed class StubTrackService : ITrackService
    {
        private readonly Dictionary<int, List<Track>> _tracks = new();

        public StubTrackService WithTracks(int albumId, params Track[] tracks)
        {
            _tracks[albumId] = tracks.ToList();
            return this;
        }

        public List<Track> GetTracksByAlbum(int albumId) => _tracks.TryGetValue(albumId, out var tracks) ? tracks : new List<Track>();
        public Track GetTrack(int id) => throw new NotSupportedException();
        public List<Track> GetTracks(IEnumerable<int> ids) => throw new NotSupportedException();
        public List<Track> GetTracksByArtist(int artistId) => throw new NotSupportedException();
        public List<Track> GetTracksByRelease(int albumReleaseId) => throw new NotSupportedException();
        public List<Track> GetTracksByReleases(List<int> albumReleaseIds) => throw new NotSupportedException();
        public List<Track> GetTracksForRefresh(int albumReleaseId, List<string> foreignTrackIds) => throw new NotSupportedException();
        public List<Track> TracksWithFiles(int artistId) => throw new NotSupportedException();
        public List<Track> TracksWithoutFiles(int albumId) => throw new NotSupportedException();
        public List<Track> GetTracksByFileId(int trackFileId) => throw new NotSupportedException();
        public List<Track> GetTracksByFileId(IEnumerable<int> trackFileIds) => throw new NotSupportedException();
        public void UpdateTrack(Track track) => throw new NotSupportedException();
        public void InsertMany(List<Track> tracks) => throw new NotSupportedException();
        public void UpdateMany(List<Track> tracks) => throw new NotSupportedException();
        public void DeleteMany(List<Track> tracks) => throw new NotSupportedException();
        public void SetFileIds(List<Track> tracks) => throw new NotSupportedException();
    }

    private sealed class StubHistoryRecorder : ICleanupHistoryRecorder
    {
        public Dictionary<int, UnmonitorProvenance> Provenance { get; } = new();
        public HashSet<int> FailClearForAlbumIds { get; } = new();
        public List<(Artist? Artist, int AlbumId, string Reason)> Cleared { get; } = new();

        public UnmonitorProvenance GetProvenance(int albumId) =>
            Provenance.TryGetValue(albumId, out var p) ? p : UnmonitorProvenance.None;

        public bool RecordProtectionCleared(Artist? artist, Album single, string reason)
        {
            if (FailClearForAlbumIds.Contains(single.Id))
            {
                return false;
            }

            Cleared.Add((artist, single.Id, reason));
            Provenance[single.Id] = UnmonitorProvenance.None;
            return true;
        }

        public bool RecordUnmonitor(Artist artist, Album single, string reason) => true;
        public bool RecordUnmonitorReverted(Artist artist, Album single) => true;
        public bool RecordUserRemonitor(Artist? artist, Album single) => true;
        public bool FilesCameFromCleanableGrab(int albumId, IReadOnlyCollection<int> trackFileIds, out string detail)
        {
            detail = "not-used";
            return false;
        }
    }

    private sealed class EmptyNotificationFactory : INotificationFactory
    {
        public List<NotificationDefinition> All() => new();
        public List<INotification> GetAvailableProviders() => throw new NotSupportedException();
        public bool Exists(int id) => throw new NotSupportedException();
        public NotificationDefinition Find(int id) => throw new NotSupportedException();
        public NotificationDefinition Get(int id) => throw new NotSupportedException();
        public IEnumerable<NotificationDefinition> Get(IEnumerable<int> ids) => throw new NotSupportedException();
        public NotificationDefinition Create(NotificationDefinition definition) => throw new NotSupportedException();
        public void Update(NotificationDefinition definition) => throw new NotSupportedException();
        public IEnumerable<NotificationDefinition> Update(IEnumerable<NotificationDefinition> definitions) => throw new NotSupportedException();
        public void Delete(int id) => throw new NotSupportedException();
        public void Delete(IEnumerable<int> ids) => throw new NotSupportedException();
        public IEnumerable<NotificationDefinition> GetDefaultDefinitions() => throw new NotSupportedException();
        public IEnumerable<NotificationDefinition> GetPresetDefinitions(NotificationDefinition providerDefinition) => throw new NotSupportedException();
        public void SetProviderCharacteristics(NotificationDefinition definition) => throw new NotSupportedException();
        public void SetProviderCharacteristics(INotification provider, NotificationDefinition definition) => throw new NotSupportedException();
        public INotification GetInstance(NotificationDefinition definition) => throw new NotSupportedException();
        public FluentValidation.Results.ValidationResult Test(NotificationDefinition definition) => throw new NotSupportedException();
        public object RequestAction(NotificationDefinition definition, string action, IDictionary<string, string> query) => throw new NotSupportedException();
        public List<NotificationDefinition> AllForTag(int tagId) => throw new NotSupportedException();
        public List<INotification> OnGrabEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnReleaseImportEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnUpgradeEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnRenameEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnArtistAddEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnArtistDeleteEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnAlbumDeleteEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnHealthIssueEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnHealthRestoredEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnDownloadFailureEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnImportFailureEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnTrackRetagEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
        public List<INotification> OnApplicationUpdateEnabled(bool filterBlockedNotifications = true) => throw new NotSupportedException();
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
