using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;
using Initials.AutoLink.Persistence;
using Initials.AutoLink.Registry;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Web;

namespace Initials.AutoLink.Tests;

/// <summary>
/// What a rebuild of the real registry hands to the renderer after a keyword row changes.
/// </summary>
/// <remarks>
/// External rows only, so resolution needs no URL provider or content service behind it.
/// </remarks>
public class RegistryTests
{
    private const string Keyword = "Initials CX";
    private const string Url = "https://initials.co.uk";

    private readonly IKeywordMappingStore _mappings = Substitute.For<IKeywordMappingStore>();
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
            .AddSingleton(Substitute.For<IPublishedUrlProvider>())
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
    public void A_render_during_the_first_build_does_not_wait_for_it()
    {
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _mappings.Configure().GetAll().Returns(_ =>
        {
            reading.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return [new KeywordMapping(Keyword, Guid.Empty, Url, null, null, DateTime.UtcNow, "test", "")];
        });

        Task<Registry.KeywordSnapshot> building = Task.Run(() => _registry.Current);
        Assert.True(reading.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            Task<Registry.KeywordSnapshot> render = Task.Run(() => _registry.Current);

            Assert.True(render.Wait(TimeSpan.FromSeconds(5)), "A render queued behind the first build.");
            Assert.True(render.Result.IsEmpty);
        }
        finally
        {
            release.Set();
        }

        Assert.True(building.Result.For(null).Targets.ContainsKey(Keyword));
    }

    [Fact]
    public void A_render_during_a_rebuild_takes_the_previous_keywords_without_waiting()
    {
        Stored(label: "Before");
        Assert.Equal("Before", Target().TargetName);

        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _mappings.Configure().GetAll().Returns(_ =>
        {
            reading.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return [new KeywordMapping(Keyword, Guid.Empty, Url, "After", null, DateTime.UtcNow, "test", "")];
        });
        _registry.Invalidate();

        Task<Registry.KeywordSnapshot> building = Task.Run(() => _registry.Current);
        Assert.True(reading.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            _registry.Invalidate();
            Task<Registry.KeywordSnapshot> render = Task.Run(() => _registry.Current);

            Assert.True(render.Wait(TimeSpan.FromSeconds(5)), "A render queued behind the rebuild.");
            Assert.Equal("Before", render.Result.For(null).Targets[Keyword].TargetName);
        }
        finally
        {
            release.Set();
        }

        Assert.Equal("After", building.Result.For(null).Targets[Keyword].TargetName);
    }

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
