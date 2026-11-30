using System.ComponentModel.DataAnnotations;
using System.Globalization;
using _1Dev.Pagin8.Input;
using _1Dev.Pagin8.Internal;
using _1Dev.Pagin8.Internal.Attributes;
using _1Dev.Pagin8.Internal.Configuration;
using _1Dev.Pagin8.Internal.DateProcessor;
using _1Dev.Pagin8.Internal.Exceptions.Base;
using _1Dev.Pagin8.Internal.Metadata;
using _1Dev.Pagin8.Internal.Metadata.Models;
using _1Dev.Pagin8.Internal.Tokenizer;
using _1Dev.Pagin8.Internal.Tokenizer.Contracts;
using _1Dev.Pagin8.Internal.Tokenizer.Operators;
using _1Dev.Pagin8.Internal.Visitors;
using _1Dev.Pagin8.Test.SqlQueryBuilderTests.Internal;
using FluentAssertions;

namespace _1Dev.Pagin8.Test.ReviewFindings;

/// <summary>
/// Regression tests for Phase 1 (v1.8.1) SQL emission fixes (Category=Regression) and
/// open Phase 2 (v1.9.0) findings (Category=ReviewFinding). No Docker needed.
/// </summary>
public class SqlEmissionFindingsTests
{
    // --- Phase 1 (v1.8.1 — fixed, Category=Regression) ---

    // H2: Under sr-Latn-RS (decimal comma), decimal IN must NEVER emit `IN (1,5,2,5)`.
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.SqlServer)]
    public void H2_DecimalInList_UnderSerbianLocale_MustNotCorruptWithDecimalComma(DatabaseType database)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("sr-Latn-RS");
        try
        {
            var built = BuildSql(database, "price=in.(1.5,2.5)").Builder!.Build();

            built.Sql.Should().NotContain("(1,5,2,5)", "decimal comma turns two decimals into four integers");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // H2: Non-finite doubles (NaN, Infinity) must be rejected with Pagin8Exception, not emitted into SQL.
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData("ratio=in.(NaN)")]
    [InlineData("ratio=in.(1e400)")]
    public void H2_NonFiniteDoubleInList_MustThrowPagin8Exception(string query)
    {
        var act = () => BuildSql(DatabaseType.PostgreSql, query);

        act.Should().Throw<Pagin8Exception>();
    }

    // H3: UTC ISO cursor (`Z`) must preserve DateTimeKind.Utc and exact UTC time, not convert to local time.
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.SqlServer)]
    public void H3_UtcCursorDate_MustPreserveUtcKind(DatabaseType database)
    {
        var built = BuildSql(database, "paging=(sort(createdAt.asc.2026-06-15T10:30:00Z,$key.1),limit.10)").Builder!.Build();

        var dateParam = built.SqlParameters
            .Select(p => p.Argument)
            .OfType<DateTime>()
            .First();

        dateParam.Kind.Should().Be(DateTimeKind.Utc);
        dateParam.Hour.Should().Be(10);
        dateParam.Minute.Should().Be(30);
    }

    // H5: DateProcessor on first day of week (Monday in sr-Latn-RS) must not fail on `for.0w` or end 7 days early on `for.1w`.
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public void H5_DateProcessor_WeekRangeOnMonday_MustCoverFullTargetWeek()
    {
        InitConfig(DatabaseType.PostgreSql);
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("sr-Latn-RS"); // FirstDayOfWeek = Monday
        try
        {
            var processor = new DateProcessor();
            var monday = new DateTime(2026, 11, 30, 10, 0, 0); // Monday

            var actZeroWeeks = () => processor.GetStartAndEndOfRelativeDate(monday, 0, DateRange.Week, goBackwards: false);
            actZeroWeeks.Should().NotThrow("for.0w on Monday should cover the rest of the current week");

            var (_, endNextWeek) = processor.GetStartAndEndOfRelativeDate(monday, 1, DateRange.Week, goBackwards: false);
            endNextWeek.Date.Should().Be(new DateTime(2026, 12, 13), "for.1w from Monday Nov 30 should end on Sunday Dec 13, not Dec 6");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // H7: PostgreSQL JSON filters for long/double must NOT cast to 32-bit `::int`.
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData("meta.with=(bigCount.eq.9000000000)", "::int")]
    [InlineData("meta.with=(score.eq.1.5)", "::int")]
    public void H7_PostgresJsonNumericCasts_MustNotTruncateLongOrDoubleToInt32(string query, string forbiddenCast)
    {
        var built = BuildSql(DatabaseType.PostgreSql, query).Builder!.Build();

        built.Sql.Should().NotContain(forbiddenCast);
    }

    // S7: Negated JSON ComparisonToken must check the JSON expression for NULL, not a bare top-level column.
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public void S7_NegatedJsonComparison_MustCheckJsonExpressionForNullNotBareColumn()
    {
        var built = BuildSql(DatabaseType.PostgreSql, "meta.with=(tag.not.eq.foo)").Builder!.Build();

        built.Sql.Should().NotContain("OR tag IS NULL", "bare `tag` is not the JSON expression and references an outer/non-existent column");
    }

    // M1: DateRange on a non-date column must throw Pagin8Exception instead of generating invalid SQL.
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.SqlServer)]
    public void M1_DateRangeOnStringColumn_MustThrowPagin8Exception(DatabaseType database)
    {
        var act = () => BuildSql(database, "code=ago.5d");

        act.Should().Throw<Pagin8Exception>();
    }

    // DateRange must continue to accept DateTimeOffset properties.
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.SqlServer)]
    public void DateRange_OnDateTimeOffsetColumn_MustRemainSupported(DatabaseType database)
    {
        var act = () => BuildSql(database, "createdOffset=ago.7d");

        act.Should().NotThrow();
    }

    // M1: [CompareTime] with 9999-12-31 must throw Pagin8Exception instead of ArgumentOutOfRangeException.
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public void M1_CompareTimeMaxDate_MustThrowPagin8Exception()
    {
        var act = () => BuildSql(DatabaseType.PostgreSql, "exactTime=eq.9999-12-31");

        act.Should().Throw<Pagin8Exception>();
    }

    // M1: NestedFilterToken on a C# array property (`JsonMeta[]`) must not throw IndexOutOfRangeException.
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public void M1_NestedFilterOnClrArrayProperty_MustNotThrowIndexOutOfRange()
    {
        var act = () => BuildSql(DatabaseType.PostgreSql, "metaArray.with=(tag.eq.foo)");

        act.Should().NotThrow();
    }

    // R5: Unknown field with permissive validator must throw Pagin8Exception, not NullReferenceException.
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData(DatabaseType.PostgreSql)]
    [InlineData(DatabaseType.SqlServer)]
    public void R5_UnknownFieldWithPermissiveValidator_MustThrowPagin8Exception(DatabaseType database)
    {
        var act = () => BuildSql(database, "doesNotExist=eq.1");

        act.Should().Throw<Pagin8Exception>();
    }

    // Turkish locale: TryFormatColumnName must still quote reserved word `limit` under tr-TR.
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public void TryFormatColumnName_UnderTurkishLocale_MustQuoteLimit()
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("tr-TR");
        try
        {
            var built = BuildSql(DatabaseType.PostgreSql, "limit=eq.10").Builder!.Build();

            built.Sql.Should().Contain("\"limit\"");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // SQL Server complex array cast must use NVARCHAR(MAX), not NVARCHAR (which silently truncates at 30 chars).
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public void SqlServer_ArrayCast_MustUseNvarcharMaxInsteadOfBareNvarchar()
    {
        var built = BuildSql(DatabaseType.SqlServer, "tags=incl(a_very_long_tag_name_exceeding_thirty_characters)").Builder!.Build();

        built.Sql.Should().NotContain("AS NVARCHAR)", "bare NVARCHAR defaults to NVARCHAR(30) in SQL Server");
    }

    // --- Phase 2 (v1.9.0 — deferred until Phase 2 implementation) ---
    /*
    // S1: `eq.%` and `in.(%)` must escape wildcards when using ILIKE/LIKE so '%' cannot match every row.
    [Theory]
    [Trait("Category", "ReviewFinding")]
    [Trait("Phase", "1.9.0")]
    [InlineData(DatabaseType.PostgreSql, "code=eq.%")]
    [InlineData(DatabaseType.SqlServer, "code=eq.%")]
    [InlineData(DatabaseType.PostgreSql, "code=in.(%)")]
    public void S1_EqualsAndIn_MustEscapeLikeWildcards(DatabaseType database, string query)
    {
        var built = BuildSql(database, query).Builder!.Build();

        var isLiteralEquality = !built.Sql.Contains("LIKE", StringComparison.OrdinalIgnoreCase);
        var hasEscapedWildcard = built.SqlParameters.Any(p => p.Argument is string s && s.Contains(@"\%"));

        (isLiteralEquality || hasEscapedWildcard)
            .Should().BeTrue($"un-escaped '%' in `{query}` acts as a wildcard matching all non-null rows (SQL: {built.Sql})");
    }

    // Plain-column Cyrillic & Serbian diacritics (2c): SQL must include literal lowercase value alongside transliterated form.
    [Theory]
    [Trait("Category", "ReviewFinding")]
    [Trait("Phase", "1.9.0")]
    [InlineData("code=in.(4/\u043f)", "4/\u043f")]
    [InlineData("code=eq.\u010ca\u010dak", "\u010da\u010dak")]
    public void PlainColumn_CyrillicAndDiacritics_MustIncludeLiteralLowercaseForm(string query, string expectedLiteral)
    {
        var built = BuildSql(DatabaseType.PostgreSql, query).Builder!.Build();

        built.SqlParameters.Select(p => p.Argument).Should().Contain(expectedLiteral);
    }
    */

    private static void InitConfig(DatabaseType database)
    {
        global::Internal.Configuration.Pagin8Runtime.Initialize(new ServiceConfiguration
        {
            MaxNestingLevel = 5,
            MaxRelativeDateYears = 20,
            PagingSettings = new PagingSettings
            {
                DefaultPerPage = 50,
                MaxItemsPerPage = 5000,
                MaxSafeItemCount = 1_000_000
            },
            DatabaseType = database
        });
    }

    private static QueryBuilderResult BuildSql(DatabaseType database, string query)
    {
        InitConfig(database);

        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var service = new TokenizationService(new Tokenizer(), new PassThroughContextValidator(), metadata);
        var dateProcessor = new DateProcessor();
        ISqlTokenVisitor visitor = database == DatabaseType.PostgreSql
            ? new NpgsqlTokenVisitor(metadata, dateProcessor)
            : new SqlServerTokenVisitor(metadata, dateProcessor);

        var builder = new SqlQueryBuilder(service, visitor);
        return builder.BuildSqlQuery<EmissionEntity>(new QueryBuilderParameters
        {
            InputParameters = QueryInputParameters.Create("SELECT * FROM emission_entity", query, string.Empty, ignoreLimit: false)
        });
    }

    private sealed class JsonMeta
    {
        [Key]
        public int Id { get; set; }
        public string Tag { get; set; } = string.Empty;
        public long BigCount { get; set; }
        public double Score { get; set; }
    }

    private sealed class EmissionEntity
    {
        [Key]
        public int Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string[] Tags { get; set; } = [];
        public decimal Price { get; set; }
        public double Ratio { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTimeOffset CreatedOffset { get; set; }

        [CompareTime]
        public DateTime ExactTime { get; set; }

        public JsonMeta Meta { get; set; } = new();
        public JsonMeta[] MetaArray { get; set; } = [];
        public int Limit { get; set; }
    }
}
