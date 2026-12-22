using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Initials.AutoLink.Api.Controllers;
using Initials.AutoLink.Api.Models;
using Initials.AutoLink.Persistence;
using Initials.AutoLink.Registry;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;

namespace Initials.AutoLink.Tests;

/// <summary>
/// The validation at the API boundary: the first editor-typed strings the package puts in an href.
/// </summary>
public class KeywordMappingControllerTests
{
    private static readonly Guid Page = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private readonly IKeywordMappingStore _store = Substitute.For<IKeywordMappingStore>();
    private readonly KeywordMappingController _controller;

    public KeywordMappingControllerTests()
    {
        _controller = new KeywordMappingController(
            Substitute.For<IKeywordRegistry>(), _store, Languages("en-GB", "en-US"))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    internal static ILanguageService Languages(params string[] isoCodes)
    {
        var languages = Substitute.For<ILanguageService>();

        languages.GetAllAsync().Returns(Task.FromResult(isoCodes.Select(isoCode =>
        {
            var language = Substitute.For<ILanguage>();
            language.IsoCode.Returns(isoCode);
            return language;
        })));

        return languages;
    }

    [Theory]
    [InlineData("en-GB")]
    [InlineData("en-gb")]
    [InlineData("")]
    public async Task A_culture_the_site_has_or_none_is_accepted(string culture)
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            TargetKey = Page,
            Culture = culture,
        });

        Assert.IsType<OkResult>(result);
    }

    [Theory]
    [InlineData("fr-FR")]
    [InlineData("en-GBX")]
    [InlineData("a-culture-far-longer-than-the-column-allows")]
    public async Task A_culture_the_site_does_not_have_is_rejected(string culture)
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            TargetKey = Page,
            Culture = culture,
        });

        Assert.IsType<BadRequestObjectResult>(result);
        _store.DidNotReceiveWithAnyArgs().Save(default!, default!, default, default!);
    }

    [Fact]
    public async Task An_external_url_longer_than_the_column_is_rejected()
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            ExternalUrl = "https://umbraco.com/" + new string('p', 2048),
        });

        Assert.IsType<BadRequestObjectResult>(result);
        _store.DidNotReceiveWithAnyArgs().Save(default!, default!, default, default!);
    }

    [Fact]
    public async Task A_label_longer_than_the_column_is_rejected()
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            ExternalUrl = "https://umbraco.com",
            Label = new string('l', 256),
        });

        Assert.IsType<BadRequestObjectResult>(result);
        _store.DidNotReceiveWithAnyArgs().Save(default!, default!, default, default!);
    }

    [Fact]
    public async Task A_label_that_fits_once_trimmed_is_accepted()
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            ExternalUrl = "https://umbraco.com",
            Label = "  " + new string('l', 255) + "  ",
        });

        Assert.IsType<OkResult>(result);
    }

    [Fact]
    public async Task A_page_destination_is_saved()
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            TargetKey = Page,
        });

        Assert.IsType<OkResult>(result);
        _store.Received(1).Save("Umbraco", Arg.Is<KeywordDestination>(d => d.TargetKey == Page && !d.IsExternal), Arg.Any<string?>(), "");
    }

    [Fact]
    public async Task An_external_destination_is_saved_normalised()
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            ExternalUrl = "  https://umbraco.com  ",
            Label = " Umbraco HQ ",
            Nofollow = false,
            Culture = "en-GB",
        });

        Assert.IsType<OkResult>(result);
        _store.Received(1).Save(
            "Umbraco",
            Arg.Is<KeywordDestination>(d => d.ExternalUrl == "https://umbraco.com" && d.Label == "Umbraco HQ" && d.Nofollow == false),
            Arg.Any<string?>(),
            "en-GB");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_keyword_is_rejected(string keyword)
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel { Keyword = keyword, TargetKey = Page });

        Assert.IsType<BadRequestObjectResult>(result);
        _store.DidNotReceiveWithAnyArgs().Save(default!, default!, default, default!);
    }

    [Fact]
    public async Task A_keyword_longer_than_the_column_is_rejected()
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = new string('k', 256),
            TargetKey = Page,
        });

        Assert.IsType<BadRequestObjectResult>(result);
        _store.DidNotReceiveWithAnyArgs().Save(default!, default!, default, default!);
    }

    [Fact]
    public async Task A_keyword_with_both_a_page_and_a_url_is_rejected()
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            TargetKey = Page,
            ExternalUrl = "https://umbraco.com",
        });

        Assert.IsType<BadRequestObjectResult>(result);
        _store.DidNotReceiveWithAnyArgs().Save(default!, default!, default, default!);
    }

    [Fact]
    public async Task A_keyword_with_neither_a_page_nor_a_url_is_rejected()
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel { Keyword = "Umbraco" });

        Assert.IsType<BadRequestObjectResult>(result);
        _store.DidNotReceiveWithAnyArgs().Save(default!, default!, default, default!);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("/relative/path")]
    [InlineData("umbraco.com")]
    public async Task A_url_that_is_not_absolute_http_is_rejected(string url)
    {
        IActionResult result = await _controller.Save(new SaveKeywordMappingRequestModel
        {
            Keyword = "Umbraco",
            ExternalUrl = url,
        });

        Assert.IsType<BadRequestObjectResult>(result);
        _store.DidNotReceiveWithAnyArgs().Save(default!, default!, default, default!);
    }
}
