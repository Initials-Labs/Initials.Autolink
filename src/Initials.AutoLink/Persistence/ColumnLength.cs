namespace Initials.AutoLink.Persistence;

/// <summary>
/// Column widths shared by the table definitions and the API checks that keep a request inside them.
/// </summary>
internal static class ColumnLength
{
    public const int Keyword = 255;

    public const int Culture = 20;

    public const int ExternalUrl = 2048;

    public const int Label = 255;

    public const int UserName = 255;
}
