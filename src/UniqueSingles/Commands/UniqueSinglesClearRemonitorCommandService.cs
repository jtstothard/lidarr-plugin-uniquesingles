using System;
using System.Collections.Generic;
using NLog;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Music;

namespace NzbDrone.Core.Plugins;

/// <summary>
/// Executes <see cref="UniqueSinglesClearRemonitorCommand"/> to hand protected releases back to
/// normal UniqueSingles evaluation (#78).
///
/// Registered via Lidarr's plugin assembly scan as <see cref="IExecute{TCommand}"/> without
/// implementing <c>IProvideScheduledTask</c>, so it is discoverable via <c>POST /api/v1/command</c>
/// and never scheduled automatically.
/// </summary>
public class UniqueSinglesClearRemonitorCommandService : IExecute<UniqueSinglesClearRemonitorCommand>
{
    private const int MaxConsecutiveUnknownFailures = 5;

    private readonly IAlbumService _albumService;
    private readonly IArtistService _artistService;
    private readonly ICleanupHistoryRecorder _historyRecorder;
    private readonly Logger _logger;

    public UniqueSinglesClearRemonitorCommandService(
        IAlbumService albumService,
        IArtistService artistService,
        ICleanupHistoryRecorder historyRecorder,
        Logger logger)
    {
        _albumService = albumService ?? throw new ArgumentNullException(nameof(albumService));
        _artistService = artistService ?? throw new ArgumentNullException(nameof(artistService));
        _historyRecorder = historyRecorder ?? throw new ArgumentNullException(nameof(historyRecorder));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public void Execute(UniqueSinglesClearRemonitorCommand command)
    {
        if (command == null)
        {
            throw new ArgumentNullException(nameof(command));
        }

        var targetIds = CollectTargetAlbumIds(command);
        if (targetIds.Count == 0 && !command.ClearAll)
        {
            _logger.Warn(
                "UniqueSingles clear-remonitor skipped: no target specified; provide albumId (>0), albumIds (non-empty), or clearAll=true. reason=no-target-specified");
            command.ResultMessage = "No target specified; provide albumId, albumIds, or clearAll=true. No protection rows were cleared.";
            return;
        }

        var scope = command.ClearAll ? "clear-all" : "targeted";
        var cleared = 0;
        var skipped = 0;
        var failed = 0;

        var abortedEarly = false;

        if (command.ClearAll)
        {
            List<Album> allAlbums;
            try
            {
                allAlbums = _albumService.GetAllAlbums() ?? new List<Album>();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "UniqueSingles clear-remonitor failed: could not load albums for clearAll.");
                command.ResultMessage = "Clear remonitor protection failed: could not load albums.";
                throw;
            }

            var consecutiveUnknowns = 0;
            foreach (var album in allAlbums)
            {
                if (album == null || !IsSingle(album))
                {
                    continue;
                }

                var wasUnknown = ProcessAlbum(album, scope, ref cleared, ref skipped, ref failed);
                if (wasUnknown)
                {
                    consecutiveUnknowns++;
                    if (consecutiveUnknowns >= MaxConsecutiveUnknownFailures)
                    {
                        abortedEarly = true;
                        _logger.Warn(
                            "UniqueSingles clear-remonitor aborted early: {0} consecutive Unknown provenance lookups in clearAll; History table may be unavailable. cleared={1} skipped={2} failed={3} reason=consecutive-unknown-abort",
                            consecutiveUnknowns,
                            cleared,
                            skipped,
                            failed);
                        break;
                    }
                }
                else
                {
                    consecutiveUnknowns = 0;
                }
            }
        }
        else
        {
            foreach (var albumId in targetIds)
            {
                Album? album;
                try
                {
                    album = _albumService.GetAlbum(albumId);
                }
                catch (ModelNotFoundException ex)
                {
                    skipped++;
                    _logger.Info(
                        ex,
                        "UniqueSingles clear-remonitor skip: album not found. albumId={0} reason=album-not-found",
                        albumId);
                    continue;
                }
                catch (Exception ex)
                {
                    failed++;
                    _logger.Warn(
                        ex,
                        "UniqueSingles clear-remonitor failed: album lookup threw. albumId={0} reason=album-lookup-failed",
                        albumId);
                    continue;
                }

                if (album == null)
                {
                    skipped++;
                    _logger.Info(
                        "UniqueSingles clear-remonitor skip: album not found. albumId={0} reason=album-not-found",
                        albumId);
                    continue;
                }

                ProcessAlbum(album, scope, ref cleared, ref skipped, ref failed);
            }
        }

        _logger.Info(
            "UniqueSingles clear-remonitor complete: scope={0} cleared={1} skipped={2} failed={3} abortedEarly={4}",
            scope,
            cleared,
            skipped,
            failed,
            abortedEarly);

        command.ResultMessage = abortedEarly
            ? string.Format(
                "Aborted clear-remonitor early after repeated History lookup failures: cleared {0} release(s) ({1} skipped, {2} failed).",
                cleared,
                skipped,
                failed)
            : string.Format(
                "Cleared UniqueSingles protection for {0} release(s) ({1} skipped, {2} failed).",
                cleared,
                skipped,
                failed);
    }

    /// <summary>Returns true when provenance was Unknown (or lookup threw), so clearAll can circuit-break.</summary>
    private bool ProcessAlbum(Album album, string scope, ref int cleared, ref int skipped, ref int failed)
    {
        UnmonitorProvenance provenance;
        try
        {
            provenance = _historyRecorder.GetProvenance(album.Id);
        }
        catch (Exception ex)
        {
            failed++;
            _logger.Warn(
                ex,
                "UniqueSingles clear-remonitor failed: provenance lookup threw; leaving release untouched. albumId={0} album='{1}' reason=provenance-lookup-failed",
                album.Id,
                album.Title);
            return true;
        }

        if (provenance == UnmonitorProvenance.Unknown)
        {
            failed++;
            _logger.Warn(
                "UniqueSingles clear-remonitor failed: provenance is Unknown (History lookup failed); refusing to overwrite protection state. albumId={0} album='{1}' reason=provenance-unknown",
                album.Id,
                album.Title);
            return true;
        }

        if (!IsProtectedForClear(provenance, album.Monitored))
        {
            skipped++;
            _logger.Debug(
                "UniqueSingles clear-remonitor skip: release is not currently protected. albumId={0} album='{1}' provenance={2} monitored={3} reason=not-protected",
                album.Id,
                album.Title,
                provenance,
                album.Monitored);
            return false;
        }

        var artist = ResolveArtist(album);
        var reason = $"Protection cleared via UniqueSinglesClearRemonitor (previousProvenance={provenance}, scope={scope}); release returned to normal UniqueSingles evaluation.";

        bool recorded;
        try
        {
            recorded = _historyRecorder.RecordProtectionCleared(artist, album, reason);
        }
        catch (Exception ex)
        {
            _logger.Warn(
                ex,
                "UniqueSingles clear-remonitor failed: history recorder threw while clearing protection. artistId={0} albumId={1} album='{2}' previousProvenance={3} reason=history-recorder-threw",
                artist?.Id,
                album.Id,
                album.Title,
                provenance);
            recorded = false;
        }

        if (!recorded)
        {
            failed++;
            _logger.Warn(
                "UniqueSingles clear-remonitor failed: could not record UserRemonitorCleared row. artistId={0} albumId={1} album='{2}' previousProvenance={3} reason=history-write-failed",
                artist?.Id,
                album.Id,
                album.Title,
                provenance);
            return false;
        }

        cleared++;
        _logger.Info(
            "UniqueSingles clear-remonitor cleared: artistId={0} artist='{1}' albumId={2} album='{3}' previousProvenance={4} monitored={5} scope={6}",
            artist?.Id,
            artist?.Name,
            album.Id,
            album.Title,
            provenance,
            album.Monitored,
            scope);
        return false;
    }

    private static bool IsSingle(Album album)
    {
        return string.Equals(album.AlbumType, "Single", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProtectedForClear(UnmonitorProvenance provenance, bool monitored)
    {
        return provenance == UnmonitorProvenance.UserRemonitored
            || (monitored && provenance == UnmonitorProvenance.PluginUnmonitored);
    }

    private static List<int> CollectTargetAlbumIds(UniqueSinglesClearRemonitorCommand command)
    {
        var ids = new List<int>();
        var seen = new HashSet<int>();

        if (command.AlbumId.HasValue && command.AlbumId.Value > 0 && seen.Add(command.AlbumId.Value))
        {
            ids.Add(command.AlbumId.Value);
        }

        if (command.AlbumIds != null)
        {
            foreach (var id in command.AlbumIds)
            {
                if (id > 0 && seen.Add(id))
                {
                    ids.Add(id);
                }
            }
        }

        return ids;
    }

    private Artist? ResolveArtist(Album album)
    {
        try
        {
            var artistId = album.ArtistId;
            if (artistId > 0)
            {
                return _artistService.GetArtist(artistId);
            }

            if (album.ArtistMetadataId > 0)
            {
                return _artistService.GetArtistByMetadataId(album.ArtistMetadataId);
            }

            var lazyArtist = album.Artist?.Value;
            return lazyArtist != null && lazyArtist.Id > 0 ? lazyArtist : null;
        }
        catch (Exception ex)
        {
            _logger.Debug(
                ex,
                "UniqueSingles clear-remonitor: could not resolve artist; recording protection clear by album. albumId={0} album='{1}'",
                album.Id,
                album.Title);
            return null;
        }
    }
}
