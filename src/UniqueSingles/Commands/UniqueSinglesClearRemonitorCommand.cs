using System.Collections.Generic;
using NzbDrone.Core.Messaging.Commands;

namespace NzbDrone.Core.Plugins;

/// <summary>
/// Manual Lidarr command (<c>POST /api/v1/command</c> with <c>name: "UniqueSinglesClearRemonitor"</c>)
/// to clear UniqueSingles user-remonitor protection (#78).
///
/// Append-only and safe by default: requires an explicit <see cref="AlbumId"/>,
/// <see cref="AlbumIds"/>, or <see cref="ClearAll"/> = <c>true</c>; writes a
/// <c>UserRemonitorCleared</c> History row only for releases currently protected by
/// <see cref="UnmonitorProvenance.UserRemonitored"/> or a monitored release with standing
/// <see cref="UnmonitorProvenance.PluginUnmonitored"/> provenance; and never unmonitors releases
/// or deletes files directly.
/// </summary>
public class UniqueSinglesClearRemonitorCommand : Command
{
    private string _resultMessage;

    public UniqueSinglesClearRemonitorCommand()
    {
        SendUpdatesToClient = true;
        _resultMessage = string.Empty;
    }

    /// <summary>
    /// Optional single album ID to clear protection for (must be greater than 0).
    /// </summary>
    public int? AlbumId { get; set; }

    /// <summary>
    /// Optional list of album IDs to clear protection for.
    /// </summary>
    public List<int>? AlbumIds { get; set; }

    /// <summary>
    /// When true, inspects all albums in the library and clears protection for every
    /// protected release. Defaults to false so an empty request is always a safe no-op.
    /// </summary>
    public bool ClearAll { get; set; } = false;

    /// <summary>
    /// Mutable result message populated by the executor after command completion.
    /// Read by <see cref="CompletionMessage"/> to display as a toast in the Lidarr UI.
    /// </summary>
    public string ResultMessage
    {
        get => _resultMessage;
        set => _resultMessage = value;
    }

    /// <summary>
    /// Override that returns the command result summary for toast display.
    /// </summary>
    public override string CompletionMessage => _resultMessage;
}
