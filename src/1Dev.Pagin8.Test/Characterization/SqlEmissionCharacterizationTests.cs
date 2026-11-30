using System.ComponentModel.DataAnnotations;
using _1Dev.Pagin8.Input;
using _1Dev.Pagin8.Internal;
using _1Dev.Pagin8.Internal.Attributes;
using _1Dev.Pagin8.Internal.Configuration;
using _1Dev.Pagin8.Internal.DateProcessor;
using _1Dev.Pagin8.Internal.Metadata;
using _1Dev.Pagin8.Internal.Metadata.Models;
using _1Dev.Pagin8.Internal.Tokenizer;
using _1Dev.Pagin8.Internal.Tokenizer.Contracts;
using _1Dev.Pagin8.Internal.Validators;
using _1Dev.Pagin8.Internal.Visitors;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace _1Dev.Pagin8.Test.Characterization;

/// <summary>
/// Characterization test suite locking exact SQL and parameter output across PostgreSQL,
/// SQL Server, and DuckDB for all valid query shapes. Any refactor (Phases 1 and 2) must
/// keep these byte-identical unless an explicitly documented fix changes a case.
/// </summary>
[Trait("Category", "Characterization")]
public class SqlEmissionCharacterizationTests
{
    public static TheoryData<string, string, object?[]> PostgresCases => new()
    {
        { "name=eq.John", "AND name ILIKE @p0 ORDER BY id ASC LIMIT @p1", ["john", 50] },
        { "name=not.eq.John", "AND ((name NOT ILIKE @p0 ) OR name IS NULL) ORDER BY id ASC LIMIT @p1", ["john", 50] },
        { "name=cs.abc", "AND name ILIKE @p0 ESCAPE '\\' ORDER BY id ASC LIMIT @p1", ["%abc%", 50] },
        { "name=stw.abc", "AND name ILIKE @p0 ESCAPE '\\' ORDER BY id ASC LIMIT @p1", ["abc%", 50] },
        { "name=enw.abc", "AND name ILIKE @p0 ESCAPE '\\' ORDER BY id ASC LIMIT @p1", ["%abc", 50] },
        { "name=cs.a_b%c", "AND name ILIKE @p0 ESCAPE '\\' ORDER BY id ASC LIMIT @p1", ["%a\\_b\\%c%", 50] },
        { "name=in.(Alice,Bob)", "AND name ILIKE ANY(ARRAY[@p0, @p1]) ORDER BY id ASC LIMIT @p2", ["alice", "bob", 50] },
        { "name=not.in.(Alice,Bob)", "AND ((NOT (name ILIKE ANY(ARRAY[@p0, @p1]))) OR name IS NULL) ORDER BY id ASC LIMIT @p2", ["alice", "bob", 50] },
        { "searchName=eq.John", "AND searchName_translit ILIKE @p0 ORDER BY id ASC LIMIT @p1", ["john", 50] },
        { "age=gt.18&age=lte.65", "AND age > @p0 AND age <= @p1 ORDER BY id ASC LIMIT @p2", [18, 65, 50] },
        { "age=in.(1,2,3)", "AND age IN (1,2,3) ORDER BY id ASC LIMIT @p0", [50] },
        { "price=gte.12.50", "AND price >= @p0 ORDER BY id ASC LIMIT @p1", [12.50m, 50] },
        { "isActive=is.true", "AND (isActive IS True) ORDER BY id ASC LIMIT @p0", [50] },
        { "isActive=is.not.false", "AND (isActive IS not False) ORDER BY id ASC LIMIT @p0", [50] },
        { "name=is.$empty", "AND (name IS NULL OR name = '') ORDER BY id ASC LIMIT @p0", [50] },
        { "name=is.not.$empty", "AND (name IS NOT NULL AND name <> '') ORDER BY id ASC LIMIT @p0", [50] },
        { "age=is.$empty", "AND (age IS NULL) ORDER BY id ASC LIMIT @p0", [50] },
        { "or=(name.eq.Alice,age.gt.30)", "AND (name ILIKE @p0 OR age > @p1 ) ORDER BY id ASC LIMIT @p2", ["alice", 30, 50] },
        { "and=(name.stw.A,or(age.eq.20,age.eq.30))", "AND (name ILIKE @p0 ESCAPE '\\' AND (age = @p1 OR age = @p2 )) ORDER BY id ASC LIMIT @p3", ["a%", 20, 30, 50] },
        { "not.or=(name.eq.Alice,name.eq.Bob)", "AND not (name ILIKE @p0 OR name ILIKE @p1 ) ORDER BY id ASC LIMIT @p2", ["alice", "bob", 50] },
        { "createdAt=eq.2026-05-10", "AND DATE(createdAt) = DATE(@p0) ORDER BY id ASC LIMIT @p1", [new DateTime(2026, 5, 10), 50] },
        { "exactTime=eq.2026-05-10T14:30", "AND (exactTime >= @p0 AND exactTime < @p1) ORDER BY id ASC LIMIT @p2", [new DateTime(2026, 5, 10, 14, 30, 0), new DateTime(2026, 5, 10, 14, 31, 0), 50] },
        { "tags=incl(alpha,beta)", "AND tags::text[] @> ARRAY[@p0, @p1]::text[] ORDER BY id ASC LIMIT @p2", ["alpha", "beta", 50] },
        { "tags=excl(alpha)", "AND NOT (tags::text[] && ARRAY[@p0]::text[]) ORDER BY id ASC LIMIT @p1", ["alpha", 50] },
        { "select=id,name&paging=(sort(name.asc,id.asc),limit.25)", "ORDER BY name ASC,id ASC LIMIT @p0", [25] },
        { "paging=(sort(name.asc.Bob,$key.42),limit.10)", "AND (( name > @p0) OR ( name = @p0 AND id > @p1)) ORDER BY name ASC,id ASC LIMIT @p2", ["Bob", 42, 10] },
        { "paging=(sort(nullableName.asc.$null,$key.42),limit.10)", "AND (( (nullableName IS NOT NULL AND nullableName > @p0)) OR ( (nullableName IS NULL OR nullableName = @p0) AND id > @p1)) ORDER BY COALESCE(nullableName, @p0) ASC NULLS FIRST,id ASC LIMIT @p2", ["''", 42, 10] },
    };

    public static TheoryData<string, string, object?[]> SqlServerCases => new()
    {
        { "name=eq.John", "AND name LIKE @p0 ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p1 ROWS ONLY", ["john", 50] },
        { "name=not.eq.John", "AND ((name NOT LIKE @p0 ) OR name IS NULL) ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p1 ROWS ONLY", ["john", 50] },
        { "name=cs.a_b%c[d]", "AND name LIKE @p0 ESCAPE '\\' ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p1 ROWS ONLY", ["%a\\_b\\%c\\[d\\]%", 50] },
        { "name=in.(Alice,Bob)", "AND LOWER(name) IN (@p0, @p1) ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p2 ROWS ONLY", ["alice", "bob", 50] },
        { "name=not.in.(Alice,Bob)", "AND ((LOWER(name) NOT IN (@p0, @p1)) OR name IS NULL) ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p2 ROWS ONLY", ["alice", "bob", 50] },
        { "age=gt.18&age=lte.65", "AND age > @p0 AND age <= @p1 ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p2 ROWS ONLY", [18, 65, 50] },
        { "isActive=is.true", "AND (isActive = @p0) ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p1 ROWS ONLY", [1, 50] },
        { "name=is.$empty", "AND (name IS NULL OR name = '') ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p0 ROWS ONLY", [50] },
        { "createdAt=eq.2026-05-10", "AND CAST(createdAt AS DATE) = CAST(@p0 AS DATE) ORDER BY id ASC OFFSET 0 ROWS FETCH NEXT @p1 ROWS ONLY", [new DateTime(2026, 5, 10), 50] },
        { "paging=(sort(name.asc.Bob,$key.42),limit.10)", "AND (( name > @p0) OR ( name = @p0 AND id > @p1)) ORDER BY name ASC,id ASC OFFSET 0 ROWS FETCH NEXT @p2 ROWS ONLY", ["Bob", 42, 10] },
    };

    public static TheoryData<string, string, object?[]> DuckDbCases => new()
    {
        { "name=eq.123", "AND ((name = @p0)) ORDER BY id ASC LIMIT @p1", ["123", 50] },
        { "name=eq.John", "AND name ILIKE @p0 ORDER BY id ASC LIMIT @p1", ["john", 50] },
        { "name=cs.abc", "AND (contains(lower(name), @p0)) ORDER BY id ASC LIMIT @p1", ["abc", 50] },
        { "name=stw.123", "AND (starts_with(name, @p0)) ORDER BY id ASC LIMIT @p1", ["123", 50] },
        { "name=enw.abc", "AND (ends_with(lower(name), @p0)) ORDER BY id ASC LIMIT @p1", ["abc", 50] },
        { "name=in.(123,abc)", "AND (((name = @p0)) OR name ILIKE @p1 ) ORDER BY id ASC LIMIT @p2", ["123", "abc", 50] },
        { "name=not.in.(123,abc)", "AND ((((not (name = @p0)) OR name IS NULL)) AND ((name NOT ILIKE @p1 ) OR name IS NULL)) ORDER BY id ASC LIMIT @p2", ["123", "abc", 50] },
        { "exactTime=eq.2026-05-10T14:30", "AND (exactTime >= @p0 AND exactTime < @p1) ORDER BY id ASC LIMIT @p2", [new DateTime(2026, 5, 10, 14, 30, 0), new DateTime(2026, 5, 10, 14, 31, 0), 50] },
    };

    [Theory]
    [MemberData(nameof(PostgresCases))]
    public void Postgres_SqlAndParameters_MatchBaseline(string query, string expectedSql, object?[] expectedParams)
    {
        AssertBuiltQuery(DatabaseType.PostgreSql, duckDb: false, query, expectedSql, expectedParams);
    }

    [Theory]
    [MemberData(nameof(SqlServerCases))]
    public void SqlServer_SqlAndParameters_MatchBaseline(string query, string expectedSql, object?[] expectedParams)
    {
        AssertBuiltQuery(DatabaseType.SqlServer, duckDb: false, query, expectedSql, expectedParams);
    }

    [Theory]
    [MemberData(nameof(DuckDbCases))]
    public void DuckDb_SqlAndParameters_MatchBaseline(string query, string expectedSql, object?[] expectedParams)
    {
        AssertBuiltQuery(DatabaseType.PostgreSql, duckDb: true, query, expectedSql, expectedParams);
    }

    private static void AssertBuiltQuery(DatabaseType database, bool duckDb, string query, string expectedSql, object?[] expectedParams)
    {
        var config = new ServiceConfiguration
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
        };
        global::Internal.Configuration.Pagin8Runtime.Initialize(config);
        InterpolatedSql.SqlBuilders.InterpolatedSqlBuilderOptions.DefaultOptions.ReuseIdenticalParameters = true;

        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var validator = new TokenContextValidator(metadata, config, NullLogger<TokenContextValidator>.Instance);
        var service = new TokenizationService(new Tokenizer(), validator, metadata);
        var dateProcessor = new DateProcessor();

        ISqlTokenVisitor visitor = duckDb
            ? new DuckDbTokenVisitor(metadata, dateProcessor)
            : database == DatabaseType.PostgreSql
                ? new NpgsqlTokenVisitor(metadata, dateProcessor)
                : new SqlServerTokenVisitor(metadata, dateProcessor);

        var builder = new SqlQueryBuilder(service, visitor);
        var result = builder.BuildSqlQuery<CharacterizationEntity>(new QueryBuilderParameters
        {
            InputParameters = QueryInputParameters.Create("SELECT * FROM char_entity", query, string.Empty, ignoreLimit: false)
        });

        var built = result.Builder!.Build();
        NormalizeWhitespace(built.Sql).Should().Be(NormalizeWhitespace(expectedSql));
        built.SqlParameters.Select(p => p.Argument).Should().Equal(expectedParams);
    }

    private static string NormalizeWhitespace(string sql)
        => string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private sealed class CharacterizationEntity
    {
        [Key]
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;

        [UseTranslit]
        public string SearchName { get; set; } = string.Empty;

        [NullsAllowed]
        public string? NullableName { get; set; }

        public int Age { get; set; }
        public decimal Price { get; set; }
        public bool IsActive { get; set; }
        public DateTime CreatedAt { get; set; }

        [CompareTime]
        public DateTime ExactTime { get; set; }

        public string[] Tags { get; set; } = [];
    }
}
