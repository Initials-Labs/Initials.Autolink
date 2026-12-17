using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Initials.AutoLink.Api.Controllers;
using Initials.AutoLink.Api.Models;
using Initials.AutoLink.Models;
using Initials.AutoLink.Persistence;
using Initials.AutoLink.Registry;
using Initials.AutoLink.Relations;
using Initials.AutoLink.Scanning;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services;

namespace Initials.AutoLink.Tests;

/// <summary>
/// Scans walk the whole site and reconciles rewrite the relation table, so neither may overlap with itself.
/// </summary>
public class ConcurrencyTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Two_scans_never_run_at_the_same_time()
    {
        int running = 0;
        int mostAtOnce = 0;

        var registry = Substitute.For<IKeywordRegistry>();
        registry.Current.Returns(_ =>
        {
            int now = Interlocked.Increment(ref running);
            InterlockedMax(ref mostAtOnce, now);
            Thread.Sleep(100);
            Interlocked.Decrement(ref running);
            return KeywordSnapshot.Empty;
        });

        AutoLinkScanner scanner = Scanner(registry);

        Task first = Task.Run(() => scanner.ScanAsync());
        Task second = Task.Run(() => scanner.ScanAsync());

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => first);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => second);

        _ = registry.Received(2).Current;
        Assert.Equal(1, mostAtOnce);
    }

    [Fact]
    public async Task A_scan_waiting_its_turn_can_be_cancelled_without_running()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();

        var registry = Substitute.For<IKeywordRegistry>();
        registry.Current.Returns(_ =>
        {
            entered.Set();
            release.Wait(Patience);
            return KeywordSnapshot.Empty;
        });

        AutoLinkScanner scanner = Scanner(registry);

        Task first = Task.Run(() => scanner.ScanAsync());
        Assert.True(entered.Wait(Patience));

        using var cancel = new CancellationTokenSource();
        Task waiting = scanner.ScanAsync(cancel.Token);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        release.Set();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => first);

        _ = registry.Received(1).Current;
    }

    [Fact]
    public async Task Two_reconciles_of_the_same_report_relate_a_pair_once()
    {
        Guid mentioning = Guid.NewGuid();
        Guid target = Guid.NewGuid();

        var type = new RelationType(
            AutoLinkRelation.Name,
            AutoLinkRelation.Alias,
            isBidrectional: false,
            parentObjectType: Constants.ObjectTypes.Document,
            childObjectType: Constants.ObjectTypes.Document,
            isDependency: true,
            key: null)
        {
            Id = 7,
        };

        var stored = new List<IRelation>();
        using var bothReading = new CountdownEvent(2);

        var service = Substitute.For<IRelationService>();
        service.GetRelationTypeByAlias(AutoLinkRelation.Alias).Returns(type);
        service.GetAllRelationsByRelationType(type.Id).Returns(_ =>
        {
            bothReading.Signal();
            bothReading.Wait(TimeSpan.FromMilliseconds(300));

            lock (stored)
            {
                return stored.ToList();
            }
        });
        service.Relate(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<IRelationType>()).Returns(call =>
        {
            var relation = Substitute.For<IRelation>();
            relation.ParentId.Returns(call.ArgAt<int>(0));
            relation.ChildId.Returns(call.ArgAt<int>(1));

            lock (stored)
            {
                stored.Add(relation);
            }

            return relation;
        });

        var ids = Substitute.For<IIdKeyMap>();
        ids.GetIdForKey(mentioning, UmbracoObjectTypes.Document).Returns(Attempt.Succeed(1));
        ids.GetIdForKey(target, UmbracoObjectTypes.Document).Returns(Attempt.Succeed(2));

        var writer = new AutoLinkRelationWriter(service, ids, NullLogger<AutoLinkRelationWriter>.Instance);
        var report = new AutoLinkScanReport(
            "test",
            1,
            0,
            [
                new ScannedPage(
                    mentioning,
                    "Page",
                    "/page/",
                    "en-GB",
                    [new AutoLinkPlacement("Umbraco", "Umbraco", target, "Target", "/target/", null, null, null)]),
            ],
            []);

        await Task.WhenAll(Task.Run(() => writer.Reconcile(report)), Task.Run(() => writer.Reconcile(report)));

        service.Received(1).Relate(1, 2, type);
    }

    [Fact]
    public async Task A_suppression_for_a_culture_the_site_does_not_have_is_rejected()
    {
        var store = Substitute.For<IKeywordSuppressionStore>();
        AutoLinkReportController controller = ReportController(store);

        IActionResult result = await controller.Suppress(new SaveKeywordSuppressionRequestModel
        {
            Keyword = "Umbraco",
            Culture = "fr-FR",
        });

        Assert.IsType<BadRequestObjectResult>(result);
        store.DidNotReceiveWithAnyArgs().Suppress(default!, default, default, default!);
    }

    [Fact]
    public async Task A_suppression_keyword_longer_than_the_column_is_rejected()
    {
        var store = Substitute.For<IKeywordSuppressionStore>();
        AutoLinkReportController controller = ReportController(store);

        IActionResult result = await controller.Suppress(new SaveKeywordSuppressionRequestModel
        {
            Keyword = new string('k', 256),
        });

        Assert.IsType<BadRequestObjectResult>(result);
        store.DidNotReceiveWithAnyArgs().Suppress(default!, default, default, default!);
    }

    [Fact]
    public async Task A_valid_suppression_is_saved()
    {
        var store = Substitute.For<IKeywordSuppressionStore>();
        AutoLinkReportController controller = ReportController(store);

        IActionResult result = await controller.Suppress(new SaveKeywordSuppressionRequestModel
        {
            Keyword = "Umbraco",
            Culture = "en-GB",
        });

        Assert.IsType<OkResult>(result);
        store.Received(1).Suppress("Umbraco", Guid.Empty, Arg.Any<string?>(), "en-GB");
    }

    private static AutoLinkReportController ReportController(IKeywordSuppressionStore store) =>
        new(
            Substitute.For<IAutoLinkScanner>(),
            store,
            Substitute.For<IAutoLinkRelationWriter>(),
            KeywordMappingControllerTests.Languages("en-GB"),
            NullLogger<AutoLinkReportController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    /// <summary>
    /// A scanner whose walk fails straight after reading the registry, because the scope provides nothing. That is
    /// enough to see how many scans reach the registry at once.
    /// </summary>
    private static AutoLinkScanner Scanner(IKeywordRegistry registry)
    {
        var options = Substitute.For<IOptionsMonitor<AutoLinkOptions>>();
        options.CurrentValue.Returns(new AutoLinkOptions());

        return new AutoLinkScanner(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            registry,
            TestLinker.Create(CultureKeywordSet.Empty),
            Substitute.For<IVariationContextAccessor>(),
            options,
            NullLogger<AutoLinkScanner>.Instance);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;

        do
        {
            current = Volatile.Read(ref target);
        }
        while (value > current && Interlocked.CompareExchange(ref target, value, current) != current);
    }
}
