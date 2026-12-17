namespace Initials.AutoLink.Api.Models;

/// <summary>
/// The pages to scan again.
/// </summary>
public sealed class ScanPagesRequestModel
{
    /// <summary>Keys of the pages to scan. Duplicates are ignored.</summary>
    public IReadOnlyList<Guid> PageKeys { get; init; } = [];
}
