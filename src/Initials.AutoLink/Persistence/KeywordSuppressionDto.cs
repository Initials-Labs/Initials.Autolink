using NPoco;
using Umbraco.Cms.Infrastructure.Persistence.DatabaseAnnotations;

namespace Initials.AutoLink.Persistence;

/// <summary>
/// A decision that a keyword should not be linked, either on one page or anywhere.
/// </summary>
[TableName(TableName)]
[PrimaryKey("id", AutoIncrement = true)]
[ExplicitColumns]
internal sealed class KeywordSuppressionDto
{
    public const string TableName = "initialsAutoLinkSuppression";
    public const string IndexName = "IX_" + TableName + "_keywordKey_pageKey_culture";
    public const string LegacyIndexName = "IX_" + TableName + "_keywordKey_pageKey";

    [Column("id")]
    [PrimaryKeyColumn(AutoIncrement = true)]
    public int Id { get; set; }

    [Column("keywordKey")]
    [Length(ColumnLength.Keyword)]
    [Index(IndexTypes.UniqueNonClustered, Name = IndexName, ForColumns = "keywordKey,pageKey,culture")]
    public string KeywordKey { get; set; } = string.Empty;

    /// <summary>Culture the suppression applies to, or empty for every culture.</summary>
    [Column("culture")]
    [Length(ColumnLength.Culture)]
    public string Culture { get; set; } = string.Empty;

    [Column("keyword")]
    [Length(ColumnLength.Keyword)]
    public string Keyword { get; set; } = string.Empty;

    /// <summary>Page the suppression applies to, or <see cref="Guid.Empty"/> for every page.</summary>
    [Column("pageKey")]
    public Guid PageKey { get; set; }

    [Column("createDate")]
    public DateTime CreateDate { get; set; }

    [Column("createdBy")]
    [NullSetting(NullSetting = NullSettings.Null)]
    [Length(ColumnLength.UserName)]
    public string? CreatedBy { get; set; }
}
