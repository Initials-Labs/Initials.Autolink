namespace Initials.AutoLink.Registry;

/// <summary>
/// Holds the compiled keyword set. Singleton, rebuilt lazily after invalidation.
/// </summary>
public interface IKeywordRegistry
{
    /// <summary>
    /// The current snapshot, rebuilding first if the registry has been invalidated since the last read, and waiting
    /// for a rebuild already in progress. Front-end renders do not read this, so they never wait.
    /// </summary>
    KeywordSnapshot Current { get; }

    /// <summary>
    /// Marks the registry stale. The next read rebuilds.
    /// </summary>
    void Invalidate();
}
