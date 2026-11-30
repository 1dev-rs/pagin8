using System.ComponentModel.DataAnnotations;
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
using _1Dev.Pagin8.Internal.Validators;
using _1Dev.Pagin8.Internal.Visitors;
using _1Dev.Pagin8.Test.SqlQueryBuilderTests.Internal;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace _1Dev.Pagin8.Test.Security;

/// <summary>
/// Permanent security regression baselines verifying that untrusted query strings cannot inject
/// SQL through filter values, array values, sort cursors, or field names under the default
/// <see cref="TokenContextValidator"/>. All tests here must stay green.
/// </summary>
[Trait("Category", "Security")]
public class SecurityBaselineTests
{
    public static IEnumerable<object[]> Databases() =>
    [
        [DatabaseType.PostgreSql],
        [DatabaseType.SqlServer]
    ];

    [Theory]
    [InlineData(DatabaseType.PostgreSql, "name=eq.' OR 1=1--")]
    [InlineData(DatabaseType.SqlServer, "name=eq.' OR 1=1--")]
    [InlineData(DatabaseType.PostgreSql, "name=cs.'; DROP TABLE users;--")]
    [InlineData(DatabaseType.SqlServer, "name=cs.'; DROP TABLE users;--")]
    [InlineData(DatabaseType.PostgreSql, "name=in.(a'; DROP TABLE users;--,b)")]
    [InlineData(DatabaseType.SqlServer, "name=in.(a'; DROP TABLE users;--,b)")]
    [InlineData(DatabaseType.PostgreSql, "tags=incl('; DROP TABLE users;--)")]
    [InlineData(DatabaseType.SqlServer, "tags=incl('; DROP TABLE users;--)")]
    [InlineData(DatabaseType.PostgreSql, "tags=incl('); DROP TABLE users;--)")]
    [InlineData(DatabaseType.SqlServer, "tags=incl('); DROP TABLE users;--)")]
    [InlineData(DatabaseType.PostgreSql, "paging=(sort(name.asc.' OR 1=1--,$key.1),limit.10)")]
    [InlineData(DatabaseType.SqlServer, "paging=(sort(name.asc.' OR 1=1--,$key.1),limit.10)")]
    public void SqlInjectionPayloads_InValues_AreAlwaysParameterized(DatabaseType database, string query)
    {
        var result = BuildWithDefaultValidator(database, query);
        var built = result.Builder!.Build();

        built.Sql.Should().NotContain("DROP TABLE", "untrusted values must never appear verbatim in SQL");
        built.Sql.Should().NotContain("OR 1=1", "untrusted values must never appear verbatim in SQL");
        built.SqlParameters.Should().NotBeEmpty("user-supplied values must be bound as SQL parameters");
    }

    [Theory]
    [InlineData(DatabaseType.PostgreSql, "name=in.(a'); DROP TABLE users;--,b)")]
    [InlineData(DatabaseType.SqlServer, "name=in.(a'); DROP TABLE users;--,b)")]
    public void UnmatchedClosingParenPayloads_AreRejectedWithPagin8Exception(DatabaseType database, string query)
    {
        var act = () => BuildWithDefaultValidator(database, query);

        act.Should().Throw<Pagin8Exception>();
    }

    [Theory]
    [InlineData(DatabaseType.PostgreSql, "id; DROP TABLE users--=eq.1")]
    [InlineData(DatabaseType.SqlServer, "id; DROP TABLE users--=eq.1")]
    [InlineData(DatabaseType.PostgreSql, "select=id,pg_sleep(10)")]
    [InlineData(DatabaseType.SqlServer, "select=id,(SELECT SYSTEM_USER)")]
    [InlineData(DatabaseType.PostgreSql, "paging=(sort(nonSortable.asc),limit.10)")]
    [InlineData(DatabaseType.SqlServer, "paging=(sort(nonSortable.asc),limit.10)")]
    [InlineData(DatabaseType.PostgreSql, "secretFilterBlocked=eq.abc")]
    [InlineData(DatabaseType.SqlServer, "secretFilterBlocked=eq.abc")]
    [InlineData(DatabaseType.PostgreSql, "or=(secretFilterBlocked.eq.abc,name.eq.x)")]
    [InlineData(DatabaseType.PostgreSql, "child.with=(hiddenChildField.eq.x)")]
    public void UntrustedFields_AndBlockedAttributes_AreRejectedByDefaultValidator(DatabaseType database, string query)
    {
        var act = () => BuildWithDefaultValidator(database, query);

        act.Should().Throw<Pagin8Exception>();
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public void Limit_AboveMaxOrNonPositive_IsRejected(DatabaseType database)
    {
        var tooHigh = () => BuildWithDefaultValidator(database, "paging=(limit.5001)");
        var zero = () => BuildWithDefaultValidator(database, "paging=(limit.0)");
        var negative = () => BuildWithDefaultValidator(database, "paging=(limit.-5)");

        tooHigh.Should().Throw<Pagin8Exception>();
        zero.Should().Throw<Pagin8Exception>();
        negative.Should().Throw<Pagin8Exception>();
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public void ExcessiveGroupNesting_IsRejected(DatabaseType database)
    {
        // MaxNestingLevel is 5; nesting 7 levels deep must fail with Pagin8Exception.
        var query = "and=(or(and(or(and(or(name.eq.x))))))";
        var act = () => BuildWithDefaultValidator(database, query);

        act.Should().Throw<Pagin8Exception>();
    }

    [Theory]
    [MemberData(nameof(Databases))]
    public void SortOrLimitInsideGroups_IsRejected(DatabaseType database)
    {
        var sortInGroup = () => BuildWithDefaultValidator(database, "and=(name.eq.a,sort(id.asc))");
        var limitInGroup = () => BuildWithDefaultValidator(database, "and=(name.eq.a,limit.10)");

        sortInGroup.Should().Throw<Pagin8Exception>();
        limitInGroup.Should().Throw<Pagin8Exception>();
    }

    private static QueryBuilderResult BuildWithDefaultValidator(DatabaseType database, string query)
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

        var metadata = new Pagin8MetadataProvider(new MetadataProvider());
        var validator = new TokenContextValidator(metadata, config, NullLogger<TokenContextValidator>.Instance);
        var tokenizer = new TokenizationService(new Tokenizer(), validator, metadata);
        var dateProcessor = new DateProcessor();
        ISqlTokenVisitor visitor = database == DatabaseType.PostgreSql
            ? new NpgsqlTokenVisitor(metadata, dateProcessor)
            : new SqlServerTokenVisitor(metadata, dateProcessor);

        var builder = new SqlQueryBuilder(tokenizer, visitor);
        return builder.BuildSqlQuery<SecurityBaselineEntity>(new QueryBuilderParameters
        {
            InputParameters = QueryInputParameters.Create("SELECT * FROM security_baseline", query, string.Empty, ignoreLimit: false)
        });
    }

    private sealed class ChildItem
    {
        public string Visible { get; set; } = string.Empty;

        [NonFilterable]
        public string HiddenChildField { get; set; } = string.Empty;
    }

    private sealed class SecurityBaselineEntity
    {
        [Key]
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string[] Tags { get; set; } = [];

        [NonFilterable]
        public string SecretFilterBlocked { get; set; } = string.Empty;

        [NonSortable]
        public string NonSortable { get; set; } = string.Empty;

        public ChildItem Child { get; set; } = new();
    }
}
