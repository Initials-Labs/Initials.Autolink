using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;
using Initials.AutoLink.Persistence;
using Initials.AutoLink.Registry;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;

namespace Initials.AutoLink.Tests;

/// <summary>
/// What a rebuild of the real registry hands to the renderer after a keyword row changes.
/// </summary>
/// <remarks>
/// External rows almost everywhere, so resolution needs no URL provider or content service behind it.
/// </remarks>
public class RegistryTests
{
    private const string Keyword = "Initials CX";
    private const string Url = "https://initials.co.uk";
    private static readonly Guid PageKey = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly AsyncLocal<string?> Ambient = new();

    private readonly IKeywordMappingStore _mappings = Substitute.For<IKeywordMappingStore>();
    private readonly IPublishedUrlProvider _urls = Substitute.For<IPublishedUrlProvider>();
    private readonly ManualTime _time = new();
    private readonly KeywordRegistry _registry;

    public RegistryTests()
    {
        var suppressions = Substitute.For<IKeywordSuppressionStore>();
        suppressions.GetAll().Returns([]);

        var languages = Substitute.For<ILanguageService>();
        languages.GetAllAsync().Returns(Task.FromResult<IEnumerable<ILanguage>>([]));

        ServiceProvider services = new ServiceCollection()
            .AddSingleton(_mappings)
            .AddSingleton(suppressions)
            .AddSingleton(languages)
            .AddSingleton(Substitute.For<IUmbracoContextFactory>())
            .AddSingleton(_urls)
            .AddSingleton(Substitute.For<IContentService>())
            .BuildServiceProvider();

        var options = Substitute.For<IOptionsMonitor<AutoLinkOptions>>();
        options.CurrentValue.Returns(new AutoLinkOptions());

        _registry = new KeywordRegistry(
            services.GetRequiredService<IServiceScopeFactory>(),
            options,
            NullLogger<KeywordRegistry>.Instance,
            _time);
    }

    private void Stored(string? label = null, bool? nofollow = null, bool newWindow = false) =>
        _mappings.Configure().GetAll().Returns([new KeywordMapping(Keyword, Guid.Empty, Url, label, nofollow, DateTime.UtcNow, "test", "")
        {
            OpenInNewWindow = newWindow,
        }]);

    private Models.KeywordTarget Target() => _registry.Current.For(null).Targets[Keyword];

    [Fact]
    public void A_nofollow_change_reaches_the_renderer()
    {
        Stored(nofollow: null);
        Assert.Equal("nofollow", Target().Rel);

        Stored(nofollow: false);
        _registry.Invalidate();

        Assert.Null(Target().Rel);
    }

    [Fact]
    public void A_label_change_reaches_the_renderer()
    {
        Stored(label: "Initials");
        Assert.Equal("Initials", Target().TargetName);

        Stored(label: "Initials CX Ltd");
        _registry.Invalidate();

        Assert.Equal("Initials CX Ltd", Target().TargetName);
    }

    [Fact]
    public void An_unchanged_rebuild_keeps_the_same_stamp()
    {
        Stored();
        string before = _registry.Current.Stamp;

        _registry.Invalidate();

        Assert.Equal(before, _registry.Current.Stamp);
    }

    [Fact]
    public void A_failed_rebuild_keeps_the_last_good_keywords()
    {
        Stored();
        Assert.True(_registry.Current.For(null).Targets.ContainsKey(Keyword));

        _mappings.GetAll().Throws(new InvalidOperationException("database unavailable"));
        _registry.Invalidate();

        Assert.True(_registry.Current.For(null).Targets.ContainsKey(Keyword));
    }

    [Fact]
    public void A_failed_rebuild_waits_before_trying_again()
    {
        _mappings.GetAll().Throws(new InvalidOperationException("database unavailable"));

        _ = _registry.Current;
        _ = _registry.Current;
        _ = _registry.Current;

        _mappings.Received(1).GetAll();
    }

    [Fact]
    public void A_failed_rebuild_recovers_once_the_wait_is_over()
    {
        _mappings.GetAll().Throws(new InvalidOperationException("database unavailable"));
        Assert.True(_registry.Current.IsEmpty);

        Stored();
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.True(_registry.Current.For(null).Targets.ContainsKey(Keyword));
    }

    [Fact]
    public void An_invalidation_during_a_rebuild_is_not_lost()
    {
        int reads = 0;
        _mappings.Configure().GetAll().Returns(_ =>
        {
            reads++;
            if (reads == 1)
            {
                _registry.Invalidate();
            }

            string label = reads == 1 ? "Before" : "After";
            return [new KeywordMapping(Keyword, Guid.Empty, Url, label, null, DateTime.UtcNow, "test", "")];
        });

        Assert.Equal("Before", Target().TargetName);
        Assert.Equal("After", Target().TargetName);
    }

    [Fact]
    public void A_render_before_the_first_build_gets_no_keywords_and_starts_one()
    {
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        BlockedRead(reading, release, label: null);

        try
        {
            Assert.True(_registry.Latest.IsEmpty);
            Assert.True(reading.Wait(TimeSpan.FromSeconds(5)), "A render did not start the first build.");
        }
        finally
        {
            release.Set();
        }

        Assert.True(_registry.Current.For(null).Targets.ContainsKey(Keyword));
    }

    [Fact]
    public void A_render_during_a_rebuild_takes_the_previous_keywords()
    {
        Stored(label: "Before");
        Assert.Equal("Before", Target().TargetName);

        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        BlockedRead(reading, release, label: "After");
        _registry.Invalidate();

        try
        {
            Assert.Equal("Before", _registry.Latest.For(null).Targets[Keyword].TargetName);
            Assert.True(reading.Wait(TimeSpan.FromSeconds(5)), "A render did not start the rebuild.");

            _registry.Invalidate();
            Assert.Equal("Before", _registry.Latest.For(null).Targets[Keyword].TargetName);
        }
        finally
        {
            release.Set();
        }

        Assert.Equal("After", Target().TargetName);
    }

    [Fact]
    public void Renders_start_one_rebuild_however_many_ask()
    {
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        BlockedRead(reading, release, label: null);

        try
        {
            Parallel.For(0, 50, i => _ = _registry.Latest);
            Assert.True(reading.Wait(TimeSpan.FromSeconds(5)));
            Parallel.For(0, 50, i => _ = _registry.Latest);
        }
        finally
        {
            release.Set();
        }

        _ = _registry.Current;
        _mappings.Received(1).GetAll();
    }

    [Fact]
    public void The_backoffice_waits_for_a_build_in_progress_rather_than_seeing_no_keywords()
    {
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        BlockedRead(reading, release, label: null);

        _ = _registry.Latest;
        Assert.True(reading.Wait(TimeSpan.FromSeconds(5)));

        Task<Registry.KeywordSnapshot> backoffice = Task.Run(() => _registry.Current);

        try
        {
            Assert.False(backoffice.Wait(TimeSpan.FromMilliseconds(250)), "The backoffice read did not wait.");
        }
        finally
        {
            release.Set();
        }

        Assert.True(backoffice.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(backoffice.Result.For(null).Targets.ContainsKey(Keyword));
    }

    [Fact]
    public void The_backoffice_waits_for_a_rebuild_under_way_rather_than_taking_the_old_keywords()
    {
        Stored(label: "Before");
        Assert.Equal("Before", Target().TargetName);

        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var calling = new ManualResetEventSlim();
        BlockedRead(reading, release, label: "After");
        _registry.Invalidate();

        _ = _registry.Latest;
        Assert.True(reading.Wait(TimeSpan.FromSeconds(5)), "A render did not start the rebuild.");

        Registry.KeywordSnapshot? seen = null;
        var backoffice = new Thread(() =>
        {
            calling.Set();
            seen = _registry.Current;
        });

        try
        {
            backoffice.Start();
            Assert.True(calling.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(backoffice.Join(TimeSpan.FromMilliseconds(250)), "The backoffice read took the old keywords.");

            Assert.Equal("Before", _registry.Latest.For(null).Targets[Keyword].TargetName);
        }
        finally
        {
            release.Set();
        }

        Assert.True(backoffice.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal("After", seen!.For(null).Targets[Keyword].TargetName);
        _mappings.Received(2).GetAll();
    }

    [Fact]
    public void A_background_rebuild_does_not_carry_the_render_async_context()
    {
        using var read = new ManualResetEventSlim();
        string? seen = "not read";
        _mappings.Configure().GetAll().Returns(_ =>
        {
            seen = Ambient.Value;
            read.Set();
            return [];
        });

        Ambient.Value = "render";
        _ = _registry.Latest;
        Ambient.Value = null;

        Assert.True(read.Wait(TimeSpan.FromSeconds(5)));
        Assert.Null(seen);
    }

    [Fact]
    public void Renders_do_not_retry_a_failed_build_before_the_wait_is_over()
    {
        _mappings.GetAll().Throws(new InvalidOperationException("database unavailable"));

        _ = _registry.Latest;
        _ = _registry.Current;
        _ = _registry.Latest;
        _ = _registry.Latest;
        _ = _registry.Current;

        _mappings.Received(1).GetAll();
    }

    [Fact]
    public void Synonyms_for_one_page_resolve_its_url_once_per_culture()
    {
        _urls.GetUrl(PageKey, UrlMode.Relative, null).Returns("/page/");
        _mappings.Configure().GetAll().Returns(
        [
            new KeywordMapping("widget", PageKey, null, null, null, DateTime.UtcNow, "test", ""),
            new KeywordMapping("widgets", PageKey, null, null, null, DateTime.UtcNow, "test", ""),
        ]);

        Registry.CultureKeywordSet set = _registry.Current.For(null);

        Assert.Equal("/page/", set.Targets["widget"].Url);
        Assert.Equal("/page/", set.Targets["widgets"].Url);
        _urls.Received(1).GetUrl(PageKey, UrlMode.Relative, null);
    }

    private void BlockedRead(ManualResetEventSlim reading, ManualResetEventSlim release, string? label) =>
        _mappings.Configure().GetAll().Returns(_ =>
        {
            reading.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return [new KeywordMapping(Keyword, Guid.Empty, Url, label, null, DateTime.UtcNow, "test", "")];
        });

    [Fact]
    public void A_new_window_link_adds_noopener_to_the_configured_rel()
    {
        Stored(newWindow: true);

        Assert.True(Target().OpenInNewWindow);
        Assert.Equal("nofollow noopener", Target().Rel);
    }

    [Fact]
    public void A_new_window_link_without_nofollow_still_carries_noopener()
    {
        Stored(nofollow: false, newWindow: true);

        Assert.Equal("noopener", Target().Rel);
    }

    [Fact]
    public void A_new_window_change_reaches_the_renderer()
    {
        Stored(newWindow: false);
        Assert.False(Target().OpenInNewWindow);

        Stored(newWindow: true);
        _registry.Invalidate();

        Assert.True(Target().OpenInNewWindow);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 9, 24, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
