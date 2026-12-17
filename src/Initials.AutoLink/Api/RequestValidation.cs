using System.Security.Claims;
using Initials.AutoLink.Persistence;
using Umbraco.Cms.Core.Services;

namespace Initials.AutoLink.Api;

/// <summary>
/// Checks shared by the endpoints that write a keyword decision.
/// </summary>
internal static class RequestValidation
{
    /// <summary>The problem with a keyword, or null when it can be stored.</summary>
    public static string? KeywordProblem(string? keyword, string missing)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return missing;
        }

        return keyword.Trim().Length > ColumnLength.Keyword
            ? $"A keyword cannot be longer than {ColumnLength.Keyword} characters."
            : null;
    }

    /// <summary>
    /// The problem with a culture, or null when it is empty (every culture) or one of the site's languages.
    /// </summary>
    public static async Task<string?> CultureProblemAsync(ILanguageService languages, string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return null;
        }

        string trimmed = culture.Trim();

        if (trimmed.Length > ColumnLength.Culture)
        {
            return $"A culture cannot be longer than {ColumnLength.Culture} characters.";
        }

        IEnumerable<string> known = (await languages.GetAllAsync()).Select(language => language.IsoCode);

        return known.Contains(trimmed, StringComparer.OrdinalIgnoreCase)
            ? null
            : $"\"{trimmed}\" is not one of this site's languages.";
    }

    /// <summary>Who made the change, cut to fit the column rather than failing the save over an audit label.</summary>
    public static string? Author(ClaimsPrincipal user) =>
        user.Identity?.Name is { Length: > ColumnLength.UserName } name ? name[..ColumnLength.UserName] : user.Identity?.Name;
}
