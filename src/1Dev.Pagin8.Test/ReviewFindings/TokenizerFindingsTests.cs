using System.ComponentModel.DataAnnotations;
using _1Dev.Pagin8.Input;
using _1Dev.Pagin8.Internal;
using _1Dev.Pagin8.Internal.Configuration;
using _1Dev.Pagin8.Internal.DateProcessor;
using _1Dev.Pagin8.Internal.Exceptions.Base;
using _1Dev.Pagin8.Internal.Metadata;
using _1Dev.Pagin8.Internal.Metadata.Models;
using _1Dev.Pagin8.Internal.Tokenizer;
using _1Dev.Pagin8.Internal.Tokenizer.Tokens;
using _1Dev.Pagin8.Internal.Visitors;
using _1Dev.Pagin8.Test.SqlQueryBuilderTests.Internal;
using FluentAssertions;

namespace _1Dev.Pagin8.Test.ReviewFindings;

/// <summary>
/// Permanent regression tests for Phase 1 (v1.8.1) tokenizer security & hardening fixes.
/// </summary>
[Trait("Category", "Regression")]
[Trait("Phase", "1.8.1")]
public class TokenizerFindingsTests
{
    public TokenizerFindingsTests()
    {
        PostgreSqlTestBootstrap.Init();
    }

    // S5: URL-encoded '&' and '=' inside a filter value must NOT inject a second top-level token (like paging=).
    [Fact]
    public void S5_EncodedAmpersandAndEquals_MustNotInjectPagingOrExtraFilter()
    {
        var tokens = new Tokenizer().Tokenize("name=cs.foo%26paging%3D(limit.5000)");

        tokens.Should().ContainSingle()
            .Which.Should().BeOfType<ComparisonToken>()
            .Which.Value.Should().Be("foo&paging=(limit.5000)");
    }

    // S5 round-trip: Meta.SanitizedQuery must re-encode '&', '+', '%' so replaying it produces identical tokens.
    [Theory]
    [InlineData("name=cs.M%26S", "M&S")]
    [InlineData("name=cs.C%2B%2B", "C++")]
    [InlineData("name=cs.100%2520", "100%20")]
    public void S5_SanitizedQuery_RoundTrip_MustPreserveAmpersandPlusAndPercent(string query, string expectedValue)
    {
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var service = new TokenizationService(new Tokenizer(), new PassThroughContextValidator(), metadata);

        var first = service.Tokenize<TokenizerEntity>(QueryInputParameters.Create("SELECT * FROM t", query, string.Empty, false));
        var second = service.Tokenize<TokenizerEntity>(QueryInputParameters.Create("SELECT * FROM t", first.SanitizedQuery, string.Empty, false));

        second.Tokens.OfType<ComparisonToken>().Should().ContainSingle()
            .Which.Value.Should().Be(expectedValue);
    }

    // M1: Empty comparison value must throw Pagin8Exception (not NullReferenceException in PostgreSQL/DuckDB).
    [Fact]
    public void M1_EmptyComparisonValue_MustThrowPagin8Exception()
    {
        var act = () => BuildSql("name=cs.");

        act.Should().Throw<Pagin8Exception>();
    }

    // M1: Empty group or nested filter must throw Pagin8Exception instead of emitting invalid SQL `AND ()`.
    [Theory]
    [InlineData("and=()")]
    [InlineData("or=( )")]
    [InlineData("child.with=()")]
    public void M1_EmptyGroupOrNestedFilter_MustThrowPagin8Exception(string query)
    {
        var act = () => BuildSql(query);

        act.Should().Throw<Pagin8Exception>();
    }

    // S6: Level-1 literal '(' (not encoded by browser encodeURIComponent) works in values and NEVER swallows `&paging=`.
    [Fact]
    public void S6_Level1UnclosedParenInValue_PreservesValueAndDoesNotSwallowPaging()
    {
        var single = new Tokenizer().Tokenize("name=cs.(abc");
        single.Should().ContainSingle()
            .Which.Should().BeOfType<ComparisonToken>()
            .Which.Value.Should().Be("(abc");

        var withPaging = new Tokenizer().Tokenize("name=cs.(abc&paging=(limit.10)");
        withPaging.Should().HaveCount(2);
        withPaging.OfType<ComparisonToken>().Should().ContainSingle().Which.Value.Should().Be("(abc");
        withPaging.OfType<PagingToken>().Should().ContainSingle().Which.Limit!.Value.Should().Be(10);
    }

    // S6/M1: Unbalanced opening parenthesis inside a group (level >= 2) must throw Pagin8Exception.
    [Fact]
    public void S6_UnbalancedOpenParenInGroup_MustThrowPagin8Exception()
    {
        var act = () => new Tokenizer().Tokenize("and=(name.cs.(abc,id.eq.1)");

        act.Should().Throw<Pagin8Exception>();
    }

    // S6/M1: Duplicate paging= or select= parameter must throw Pagin8Exception instead of InvalidOperationException / silent drift.
    [Theory]
    [InlineData("paging=(limit.10)&paging=(limit.20)")]
    [InlineData("select=id&select=name")]
    public void S6_DuplicatePagingOrSelectParam_MustThrowPagin8Exception(string query)
    {
        var act = () => BuildSql(query);

        act.Should().Throw<Pagin8Exception>();
    }

    // M1: Huge DateRange number or Arabic-Indic digit must throw Pagin8Exception, not OverflowException/FormatException.
    [Theory]
    [InlineData("createdAt=ago.99999999999d")]
    [InlineData("createdAt=ago.\u0663d")]
    public void M1_InvalidDateRangeDigits_MustThrowPagin8Exception(string query)
    {
        var act = () => new Tokenizer().Tokenize(query);

        act.Should().Throw<Pagin8Exception>();
    }

    // M2: Oversized query string (> MaxQueryLength, default 64 KB) must be rejected with Pagin8Exception.
    [Fact]
    public void M2_OversizedQueryString_MustThrowPagin8Exception()
    {
        var hugeQuery = "name=cs." + new string('a', 70_000);
        var act = () => new Tokenizer().Tokenize(hugeQuery);

        act.Should().Throw<Pagin8Exception>();
    }

    // Tokenizer jsonPath overload must not double-decode when nestingLevel > 1.
    [Fact]
    public void Tokenizer_JsonPathOverload_MustNotDoubleDecodeAtNestedLevel()
    {
        var tokens = new Tokenizer().Tokenize("tag.cs.100%2520", "meta", nestingLevel: 2);

        tokens.Should().ContainSingle()
            .Which.Should().BeOfType<ComparisonToken>()
            .Which.Value.Should().Be("100%2520");
    }

    // ArrayTokenizationStrategy jsonPath overload used InPattern instead of ArrayPattern.
    [Fact]
    public void ArrayTokenizationStrategy_JsonPathOverload_MustParseIncl()
    {
        var tokens = new Tokenizer().Tokenize("tags=incl(a,b)", "meta", nestingLevel: 1);

        var arrayToken = tokens.Should().ContainSingle()
            .Which.Should().BeOfType<ArrayOperationToken>().Subject;
        arrayToken.JsonPath.Should().Be("meta");
        arrayToken.Values.Should().BeEquivalentTo(["a", "b"]);
    }

    // LINQ invalid enum value must throw Pagin8Exception instead of ArgumentException.
    [Fact]
    public void M1_LinqInvalidEnum_MustThrowPagin8Exception()
    {
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var visitor = new LinqTokenVisitor<TokenizerEntity>(metadata, new DateProcessor());
        var token = (ComparisonToken)new Tokenizer().Tokenize("status=eq.NotARealStatus").Single();
        var data = new[] { new TokenizerEntity { Id = 1, Status = SampleStatus.Active } }.AsQueryable();

        var act = () => visitor.Visit(token, data).ToList();

        act.Should().Throw<Pagin8Exception>();
    }

    // LINQ DateRange on DateTimeOffset / DateTimeOffset? must work without Expression type mismatch.
    [Fact]
    public void Linq_DateRangeOnDateTimeOffset_MustFilterCorrectly()
    {
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var visitor = new LinqTokenVisitor<TokenizerEntity>(metadata, new DateProcessor());
        var token = (DateRangeToken)new Tokenizer().Tokenize("createdOffset=ago.7d").Single();
        var recent = new TokenizerEntity { Id = 1, CreatedOffset = DateTimeOffset.Now.AddDays(-2) };
        var old = new TokenizerEntity { Id = 2, CreatedOffset = DateTimeOffset.Now.AddDays(-30) };

        var rows = visitor.Visit(token, new[] { recent, old }.AsQueryable()).ToList();

        rows.Select(r => r.Id).Should().Equal(1);
    }

    private static QueryBuilderResult BuildSql(string query)
    {
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var service = new TokenizationService(new Tokenizer(), new PassThroughContextValidator(), metadata);
        var visitor = new NpgsqlTokenVisitor(metadata, new DateProcessor());
        var builder = new SqlQueryBuilder(service, visitor);

        return builder.BuildSqlQuery<TokenizerEntity>(new QueryBuilderParameters
        {
            InputParameters = QueryInputParameters.Create("SELECT * FROM t", query, string.Empty, ignoreLimit: false)
        });
    }

    private enum SampleStatus { Active, Inactive }

    private sealed class NestedChild
    {
        public string Tag { get; set; } = string.Empty;
    }

    private sealed class TokenizerEntity
    {
        [Key]
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public DateTime CreatedAt { get; set; }
        public DateTimeOffset? CreatedOffset { get; set; }
        public SampleStatus Status { get; set; }
        public NestedChild Child { get; set; } = new();
    }
}
