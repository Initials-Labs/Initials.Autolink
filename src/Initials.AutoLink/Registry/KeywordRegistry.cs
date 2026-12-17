using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Initials.AutoLink.Models;
using Initials.AutoLink.Persistence;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;
using Umbraco.Extensions;

namespace Initials.AutoLink.Registry;

/// <inheritdoc />
internal sealed class KeywordRegistry : IKeywordRegistry, IKeywordSnapshotSource
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<AutoLinkOptions> _options;
    private readonly ILogger<KeywordRegistry> _logger;
    private readonly TimeProvider _time;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private volatile KeywordSnapshot? _snapshot;
    private volatile bool _dirty = true;
    private volatile bool _building;
    private long _retryAfterTicks;
    private int _backgroundRebuildQueued;

    public KeywordRegistry(
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<AutoLinkOptions> options,
        ILogger<KeywordRegistry> logger,
        TimeProvider time)
    {
        _scopeFactory = scopeFactory;
        _options = options;
        _logger = logger;
        _time = time;
    }

    /// <inheritdoc />
    public KeywordSnapshot Current
    {
        get
        {
            if (!_dirty && !_building && _snapshot is { } current)
            {
                return current;
            }

            lock (_lock)
            {
                return RebuildIfStale();
            }
        }
    }

    /// <inheritdoc />
    public KeywordSnapshot Latest
    {
        get
        {
            KeywordSnapshot? current = _snapshot;
            if (_dirty)
            {
                StartBackgroundRebuild();
            }

            return current ?? KeywordSnapshot.Empty;
        }
    }

    /// <inheritdoc />
    public void Invalidate() => _dirty = true;

    /// <summary>
    /// Rebuilds when the registry is stale and the retry delay after a failure has passed. Call under the lock.
    /// </summary>
    private KeywordSnapshot RebuildIfStale()
    {
        if (!_dirty && _snapshot is { } built)
        {
            return built;
        }

        if (InRetryDelay())
        {
            return _snapshot ?? KeywordSnapshot.Empty;
        }

        _building = true;
        _dirty = false;

        try
        {
            KeywordSnapshot? rebuilt = Build();

            if (rebuilt is null)
            {
                _dirty = true;
                Volatile.Write(ref _retryAfterTicks, (_time.GetUtcNow() + RetryDelay).UtcTicks);
                return _snapshot ?? KeywordSnapshot.Empty;
            }

            if (!string.Equals(_snapshot?.Stamp, rebuilt.Stamp, StringComparison.Ordinal))
            {
                _logger.LogInformation(
                    "Auto-link keyword registry rebuilt: {Cultures} culture set(s), {Count} keyword(s), stamp {Stamp}.",
                    rebuilt.Cultures.Count,
                    rebuilt.Cultures.Values.Sum(c => c.Targets.Count),
                    rebuilt.Stamp);
            }

            _snapshot = rebuilt;
            return rebuilt;
        }
        finally
        {
            _building = false;
        }
    }

    private bool InRetryDelay() => _time.GetUtcNow().UtcTicks < Volatile.Read(ref _retryAfterTicks);

    /// <summary>
    /// Queues one rebuild on its own thread, unless one is already queued or a failed build is still waiting out
    /// its retry delay.
    /// </summary>
    private void StartBackgroundRebuild()
    {
        if (InRetryDelay() || Interlocked.CompareExchange(ref _backgroundRebuildQueued, 1, 0) != 0)
        {
            return;
        }

        if (ExecutionContext.IsFlowSuppressed())
        {
            QueueBackgroundRebuild();
            return;
        }

        using (ExecutionContext.SuppressFlow())
        {
            QueueBackgroundRebuild();
        }
    }

    private void QueueBackgroundRebuild() =>
        Task.Factory.StartNew(
            RebuildInBackground,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    private void RebuildInBackground()
    {
        try
        {
            lock (_lock)
            {
                RebuildIfStale();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The background rebuild of the auto-link keyword registry failed.");
        }
        finally
        {
            Volatile.Write(ref _backgroundRebuildQueued, 0);
        }
    }

    /// <summary>
    /// Builds every culture's keyword set from the stored keyword rows, or null when that fails.
    /// </summary>
    private KeywordSnapshot? Build()
    {
        AutoLinkOptions options = _options.CurrentValue;
        var sets = new Dictionary<string, CultureKeywordSet>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using IServiceScope scope = _scopeFactory.CreateScope();

            var umbracoContextFactory = scope.ServiceProvider.GetRequiredService<IUmbracoContextFactory>();
            var urlProvider = scope.ServiceProvider.GetRequiredService<IPublishedUrlProvider>();
            var contentService = scope.ServiceProvider.GetRequiredService<IContentService>();
            var languageService = scope.ServiceProvider.GetRequiredService<ILanguageService>();
            var mappingStore = scope.ServiceProvider.GetRequiredService<IKeywordMappingStore>();
            var suppressionStore = scope.ServiceProvider.GetRequiredService<IKeywordSuppressionStore>();

            IReadOnlyList<KeywordMapping> allMappings = mappingStore.GetAll();
            IReadOnlyList<KeywordSuppression> allSuppressions = suppressionStore.GetAll();

            List<string> cultures = languageService
                .GetAllAsync()
                .GetAwaiter()
                .GetResult()
                .Select(language => language.IsoCode)
                .ToList();

            using UmbracoContextReference contextReference = umbracoContextFactory.EnsureUmbracoContext();

            IReadOnlyDictionary<Guid, IContent> pages = FetchPages(contentService, allMappings);
            var urls = new Dictionary<(Guid TargetKey, string Culture), string?>();

            foreach (string culture in cultures.Prepend(KeywordSnapshot.InvariantCulture))
            {
                sets[culture] = BuildSet(culture, options, urlProvider, urls, pages, allMappings, allSuppressions);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to build the auto-link keyword registry. Keeping the last keyword set and retrying in {Delay}.",
                RetryDelay);
            return null;
        }

        return new KeywordSnapshot(sets, ComputeStamp(sets));
    }

    /// <summary>
    /// Every page a keyword row points at, by key. A key with no row here is a page that has been deleted, which
    /// resolves to nothing rather than to a broken link.
    /// </summary>
    private static IReadOnlyDictionary<Guid, IContent> FetchPages(
        IContentService contentService,
        IReadOnlyList<KeywordMapping> allMappings)
    {
        Guid[] keys = allMappings
            .Where(mapping => !mapping.IsExternal && mapping.TargetKey != Guid.Empty)
            .Select(mapping => mapping.TargetKey)
            .Distinct()
            .ToArray();

        if (keys.Length == 0)
        {
            return new Dictionary<Guid, IContent>();
        }

        return contentService.GetByIds(keys).ToDictionary(content => content.Key);
    }

    /// <summary>
    /// Builds one culture's keyword set.
    /// </summary>
    private CultureKeywordSet BuildSet(
        string culture,
        AutoLinkOptions options,
        IPublishedUrlProvider urlProvider,
        Dictionary<(Guid TargetKey, string Culture), string?> urls,
        IReadOnlyDictionary<Guid, IContent> pages,
        IReadOnlyList<KeywordMapping> allMappings,
        IReadOnlyList<KeywordSuppression> allSuppressions)
    {
        var targets = new Dictionary<string, KeywordTarget>(StringComparer.OrdinalIgnoreCase);

        Dictionary<string, KeywordMapping> mappings = KeywordMapping.InForce(allMappings, culture);
        IReadOnlyDictionary<string, IReadOnlyList<KeywordSuppression>> suppressions =
            SuppressionsFor(allSuppressions, culture);

        foreach ((string keyword, KeywordMapping mapping) in mappings)
        {
            KeywordTarget? resolved = Resolve(keyword, mapping, options, urlProvider, urls, pages, culture);

            if (resolved is not null)
            {
                targets[keyword] = resolved;
            }
        }

        return new CultureKeywordSet(culture, targets, suppressions, KeywordMatcher.For(targets.Keys));
    }

    /// <summary>
    /// The suppression rows in force for a culture, grouped by keyword. A row with no culture applies to all of them.
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<KeywordSuppression>> SuppressionsFor(
        IReadOnlyList<KeywordSuppression> allSuppressions,
        string culture) =>
        allSuppressions
            .Where(row => row.IsAllCultures
                          || string.Equals(row.Culture, culture, StringComparison.OrdinalIgnoreCase))
            .GroupBy(row => row.Keyword, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<KeywordSuppression>)group.ToList(),
                StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Turns one stored row into a destination, or nothing when it will not resolve in this culture.
    /// </summary>
    private KeywordTarget? Resolve(
        string keyword,
        KeywordMapping mapping,
        AutoLinkOptions options,
        IPublishedUrlProvider urlProvider,
        Dictionary<(Guid TargetKey, string Culture), string?> urls,
        IReadOnlyDictionary<Guid, IContent> pages,
        string culture)
    {
        if (mapping.IsExternal)
        {
            if (ExternalUrl.TryNormalise(mapping.ExternalUrl, out string? external))
            {
                return new KeywordTarget(
                    keyword,
                    Guid.Empty,
                    external,
                    mapping.Label is { Length: > 0 } label ? label : ExternalUrl.Describe(external),
                    KeywordSource.External,
                    RelFor(mapping.Nofollow, options.ExternalLinkRel, mapping.OpenInNewWindow))
                {
                    OpenInNewWindow = mapping.OpenInNewWindow,
                };
            }

            _logger.LogWarning(
                "Auto-link keyword {Keyword} has an external URL that is not absolute http or https, so it will not link.",
                keyword);

            return null;
        }

        string? culturePart = culture.Length == 0 ? null : culture;

        if (!urls.TryGetValue((mapping.TargetKey, culture), out string? url))
        {
            url = urlProvider.GetUrl(mapping.TargetKey, UrlMode.Relative, culturePart);
            urls[(mapping.TargetKey, culture)] = url;
        }

        if (!IsRoutable(url))
        {
            _logger.LogWarning(
                "Auto-link keyword {Keyword} points at {TargetKey}, which is not a routable published page in culture {Culture}, so it will not link there.",
                keyword,
                mapping.TargetKey,
                culture.Length == 0 ? "(invariant)" : culture);

            return null;
        }

        pages.TryGetValue(mapping.TargetKey, out IContent? page);
        string name = page?.GetCultureName(culturePart) ?? page?.Name ?? string.Empty;

        return new KeywordTarget(
            keyword,
            mapping.TargetKey,
            url!,
            name,
            KeywordSource.Manual,
            VariesByCulture: page?.ContentType.Variations.VariesByCulture() ?? false);
    }

    /// <summary>
    /// The rel attribute for an external link: the configured tokens, with the row's nofollow choice adding or
    /// removing that one token, and noopener added when it opens in a new window. Null when nothing is left.
    /// </summary>
    internal static string? RelFor(bool? nofollow, string configuredRel, bool openInNewWindow = false)
    {
        var tokens = new List<string>(
            configuredRel.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        if (nofollow is { } choice)
        {
            tokens.RemoveAll(token => string.Equals(token, "nofollow", StringComparison.OrdinalIgnoreCase));

            if (choice)
            {
                tokens.Insert(0, "nofollow");
            }
        }

        if (openInNewWindow && !tokens.Contains("noopener", StringComparer.OrdinalIgnoreCase))
        {
            tokens.Add("noopener");
        }

        return tokens.Count == 0 ? null : string.Join(' ', tokens);
    }

    private static bool IsRoutable(string? url) => !string.IsNullOrWhiteSpace(url) && url != "#";

    /// <summary>
    /// Hashes every culture's keywords, URLs and suppressions together, so a typo fix in body copy on a target page
    /// does not move the stamp, while a keyword added in one language does.
    /// </summary>
    internal static string ComputeStamp(IReadOnlyDictionary<string, CultureKeywordSet> sets)
    {
        var builder = new StringBuilder();

        foreach ((string culture, CultureKeywordSet set) in sets.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            builder.Append(culture).Append('\u001A');

            foreach (KeywordTarget target in set.Targets.Values.OrderBy(t => t.Keyword, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append(target.Keyword).Append('\u001F')
                    .Append(target.Url).Append('\u001F')
                    .Append(target.Source).Append('\u001E');
            }

            builder.Append('\u001D');

            foreach ((string keyword, IReadOnlyList<KeywordSuppression> rows) in set.Suppressions
                         .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append(keyword).Append('\u001F');

                foreach (KeywordSuppression row in rows
                             .OrderBy(row => row.PageKey)
                             .ThenBy(row => row.Culture, StringComparer.Ordinal))
                {
                    builder.Append(row.PageKey.ToString("N")).Append(row.Culture).Append('\u001C');
                }

                builder.Append('\u001E');
            }

            builder.Append('\u001A');
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexStringLower(hash)[..16];
    }
}
