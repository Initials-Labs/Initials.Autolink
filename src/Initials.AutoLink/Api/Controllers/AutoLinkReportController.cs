using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Initials.AutoLink.Api.Models;
using Initials.AutoLink.Caching;
using Initials.AutoLink.Persistence;
using Initials.AutoLink.Relations;
using Initials.AutoLink.Scanning;
using Umbraco.Cms.Core.Services;

namespace Initials.AutoLink.Api.Controllers;

/// <summary>
/// The audit half of the section: which pages would carry auto-links, and switching individual ones off.
/// </summary>
public sealed class AutoLinkReportController : AutoLinkControllerBase
{
    private readonly IAutoLinkScanner _scanner;
    private readonly IKeywordSuppressionStore _suppressions;
    private readonly IAutoLinkRelationWriter _relations;
    private readonly ILanguageService _languages;
    private readonly ILogger<AutoLinkReportController> _logger;

    public AutoLinkReportController(
        IAutoLinkScanner scanner,
        IKeywordSuppressionStore suppressions,
        IAutoLinkRelationWriter relations,
        ILanguageService languages,
        ILogger<AutoLinkReportController> logger)
    {
        _scanner = scanner;
        _suppressions = suppressions;
        _relations = relations;
        _languages = languages;
        _logger = logger;
    }

    /// <summary>
    /// Runs the linker across published content in dry-run mode and reports what it would link.
    /// </summary>
    /// <remarks>
    /// Reconciling the relations here, off the back of a read, is deliberate but worth being honest about. A scan is
    /// the only thing that knows which pages carry which links, and it already walks every published page — so the
    /// alternative is either a second walk somewhere else or relations that go stale until somebody remembers to
    /// rebuild them. Stale relations mean a delete warning that lies, which is worse than a GET with a side effect.
    /// The write is idempotent and cheap next to the scan itself.
    /// </remarks>
    [HttpGet("scan")]
    [ProducesResponseType(typeof(AutoLinkScanReport), StatusCodes.Status200OK)]
    public async Task<IActionResult> Scan(CancellationToken cancellationToken)
    {
        AutoLinkScanReport report = await _scanner.ScanAsync(cancellationToken);

        Reconcile(report);

        return Ok(report);
    }

    /// <summary>
    /// Runs the same dry run over the given pages only, and reconciles only their relations.
    /// </summary>
    [HttpPost("scan/pages")]
    [ProducesResponseType(typeof(AutoLinkScanReport), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ScanPages(ScanPagesRequestModel model, CancellationToken cancellationToken)
    {
        if (model.PageKeys is not { Count: > 0 })
        {
            return BadRequest("Name at least one page to scan.");
        }

        AutoLinkScanReport report = await _scanner.ScanPagesAsync(model.PageKeys, cancellationToken);

        Reconcile(report);

        return Ok(report);
    }

    /// <summary>
    /// Stops a keyword being linked, on one page or everywhere.
    /// </summary>
    [HttpPut("suppression")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Suppress(SaveKeywordSuppressionRequestModel model)
    {
        if (RequestValidation.KeywordProblem(model.Keyword, "A suppression needs a keyword.") is { } keywordProblem)
        {
            return BadRequest(keywordProblem);
        }

        if (await RequestValidation.CultureProblemAsync(_languages, model.Culture) is { } cultureProblem)
        {
            return BadRequest(cultureProblem);
        }

        _suppressions.Suppress(
            model.Keyword, model.PageKey, RequestValidation.Author(User), model.Culture ?? string.Empty);

        return Ok();
    }

    /// <summary>
    /// Lifts a suppression, letting the keyword link again.
    /// </summary>
    /// <remarks>
    /// Idempotent: lifting a suppression that is not there returns success, because the state the caller asked for
    /// is the state that already holds. Returning 404 made a scope mismatch look like an error the editor could not
    /// clear, when the honest answer was that there was nothing to clear.
    /// </remarks>
    [HttpDelete("suppression")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public IActionResult Allow([FromQuery] string keyword, [FromQuery] Guid pageKey, [FromQuery] string? culture)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return BadRequest("A suppression needs a keyword.");
        }

        bool removed = _suppressions.Allow(keyword, pageKey, culture ?? string.Empty);

        return Ok(new { removed });
    }

    private void Reconcile(AutoLinkScanReport report)
    {
        try
        {
            _relations.Reconcile(report);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The scan succeeded but the auto-link relations could not be reconciled.");
        }
    }
}
