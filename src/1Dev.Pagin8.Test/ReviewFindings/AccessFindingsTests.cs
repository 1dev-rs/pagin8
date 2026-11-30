using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using _1Dev.Pagin8.Input;
using _1Dev.Pagin8.Internal;
using _1Dev.Pagin8.Internal.Attributes;
using _1Dev.Pagin8.Internal.Configuration;
using _1Dev.Pagin8.Internal.DateProcessor;
using _1Dev.Pagin8.Internal.Exceptions.Base;
using _1Dev.Pagin8.Internal.Metadata;
using _1Dev.Pagin8.Internal.Metadata.Models;
using _1Dev.Pagin8.Internal.Tokenizer;
using _1Dev.Pagin8.Internal.Tokenizer.Tokens;
using _1Dev.Pagin8.Internal.Validators;
using _1Dev.Pagin8.Internal.Visitors;
using _1Dev.Pagin8.Test.SqlQueryBuilderTests.Internal;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace _1Dev.Pagin8.Test.ReviewFindings;

/// <summary>
/// Regression tests for Phase 1 (v1.8.1) access-control fixes (Category=Regression) and
/// open Phase 2 (v1.9.0) findings (Category=ReviewFinding).
/// </summary>
public class AccessFindingsTests
{
    public AccessFindingsTests()
    {
        PostgreSqlTestBootstrap.Init();
    }

    // --- Phase 1 (v1.8.1 — fixed, Category=Regression) ---

    // S4 / H1: Even with a permissive custom IContextValidator, `select=` must reject SQL expressions.
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData("select=id,pg_sleep(10)")]
    [InlineData("select=id,(SELECT current_user)")]
    public void S4_SelectSqlExpression_MustBeRejectedEvenWithPermissiveValidator(string query)
    {
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var service = new TokenizationService(new Tokenizer(), new PassThroughContextValidator(), metadata);
        var builder = new SqlQueryBuilder(service, new NpgsqlTokenVisitor(metadata, new DateProcessor()));

        var act = () => builder.BuildSqlQuery<AccessEntity>(new QueryBuilderParameters
        {
            InputParameters = QueryInputParameters.Create("SELECT * FROM access_entity", query, string.Empty, ignoreLimit: false)
        });

        act.Should().Throw<Pagin8Exception>("select= must enforce identifier whitelist and metadata lookup even if IContextValidator is permissive");
    }

    // S2: On count-only query (`paging=(count.true)`) with zero user filters, DefaultQuery must still be applied.
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public void S2_CountOnlyQuery_MustNotDropDefaultFilterWhenUserSuppliedNoFilters()
    {
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var service = new TokenizationService(new Tokenizer(), new PassThroughContextValidator(), metadata);

        var input = QueryInputParameters.Create(
            sql: "SELECT COUNT(*) FROM access_entity",
            queryString: "paging=(count.true)",
            defaultQueryString: "isDeleted=eq.false",
            ignoreLimit: true,
            isJson: false,
            ignorePaging: false);

        var response = service.Tokenize<AccessEntity>(input);

        response.Tokens.OfType<ComparisonToken>()
            .Should().Contain(t => t.Field.Equals("isDeleted", StringComparison.OrdinalIgnoreCase),
                "paging=(count.true) has no user filters and should not drop DefaultQuery");
    }

    // N1-warn (Phase 1): Filtering on a [JsonIgnore] property must log a warning.
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public void N1_JsonIgnoreProperty_MustLogWarningWhenFiltered()
    {
        var config = new ServiceConfiguration();
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var logger = new CapturingLogger<TokenContextValidator>();
        var validator = new TokenContextValidator(metadata, config, logger);
        var tokens = new Tokenizer().Tokenize("passwordHash=stw.secret");

        validator.ValidateFilterableTokenFields<AccessEntity>(tokens);

        logger.Warnings.Should().ContainSingle(w => w.Contains("passwordHash", StringComparison.OrdinalIgnoreCase) && w.Contains("JsonIgnore", StringComparison.OrdinalIgnoreCase));
    }

    // --- Phase 2 (v1.9.0 / v2.0 — deferred until Phase 2 implementation) ---
    /*
    // S3 (deferred to v1.9.0 opt-in): MetadataProvider.IsFieldInMeta currently ignores [MetaExclude].
    [Fact]
    [Trait("Category", "ReviewFinding")]
    [Trait("Phase", "1.9.0")]
    public void S3_IsFieldInMeta_MustReturnFalseForMetaExcludedProperty()
    {
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());

        metadata.IsFieldInMeta<AccessEntity>(nameof(AccessEntity.ExcludedFromMeta))
            .Should().BeFalse("property carries [MetaExclude] and is excluded from MetadataProvider.Get");
    }

    // N1: A [JsonIgnore] property (e.g. PasswordHash) is hidden from JSON responses and should not be filterable when protected.
    [Fact]
    [Trait("Category", "ReviewFinding")]
    [Trait("Phase", "1.9.0")]
    public void N1_JsonIgnoreProperty_MustNotBeFilterableViaDefaultValidator()
    {
        var config = new ServiceConfiguration();
        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var validator = new TokenContextValidator(metadata, config, NullLogger<TokenContextValidator>.Instance);
        var tokens = new Tokenizer().Tokenize("passwordHash=stw.secret");

        validator.ValidateFilterableTokenFields<AccessEntity>(tokens)
            .Should().BeFalse("[JsonIgnore] fields hidden from API responses must not be blindly filterable as an oracle");
    }
    */

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class AccessEntity
    {
        [Key]
        public int Id { get; set; }

        public bool IsDeleted { get; set; }

        [MetaExclude]
        public string ExcludedFromMeta { get; set; } = string.Empty;

        [JsonIgnore]
        public string PasswordHash { get; set; } = string.Empty;
    }
}
