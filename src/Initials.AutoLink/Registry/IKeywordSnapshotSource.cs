namespace Initials.AutoLink.Registry;

/// <summary>
/// The keyword snapshot the renderer reads: the latest one built, never waiting for a build.
/// </summary>
internal interface IKeywordSnapshotSource
{
    /// <summary>
    /// The latest built snapshot, or the empty one before the first build has finished. When the registry has
    /// been invalidated, starts a rebuild in the background and returns straight away.
    /// </summary>
    KeywordSnapshot Latest { get; }
}
