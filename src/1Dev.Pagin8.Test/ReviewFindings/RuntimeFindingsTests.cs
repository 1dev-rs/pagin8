using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Serialization;
using _1Dev.Pagin8.Extensions;
using _1Dev.Pagin8.Extensions.Backend.Extensions;
using _1Dev.Pagin8.Extensions.Backend.Interfaces;
using _1Dev.Pagin8.Extensions.Backend.Models;
using _1Dev.Pagin8.Internal.Configuration;
using Attributes;
using Dapper;
using DuckDB.NET.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace _1Dev.Pagin8.Test.ReviewFindings;

public sealed class RuntimeFindingsFixture : IAsyncLifetime
{
    public DuckDBConnection Connection { get; } = new("DataSource=:memory:");

    public async Task InitializeAsync()
    {
        await Connection.OpenAsync();
        await Connection.ExecuteAsync(
            "CREATE TABLE runtime_rows (id INTEGER PRIMARY KEY, code VARCHAR, amount INTEGER, price DECIMAL(18,2), secret_hash VARCHAR)");
        await Connection.ExecuteAsync(
            """
            INSERT INTO runtime_rows VALUES
              (1, '4/п',    100, 40902.63, 'alpha-secret'),
              (2, '4/П',    200, 31100.00, 'beta-secret'),
              (3, '4/p',    300,     5.11, 'gamma-secret'),
              (4, 'Čačak',  400,     5.00, 'delta-secret'),
              (5, 'ČAČAK',  500,    11.00, 'epsilon-secret'),
              (6, 'cacak',  600,  5200.00, 'zeta-secret'),
              (7, 'plain',  700,   999.99, 'eta-secret')
            """);
    }

    public Task DisposeAsync()
    {
        Connection.Dispose();
        return Task.CompletedTask;
    }
}

/// <summary>
/// In-process DuckDB end-to-end tests: Phase 1 fixes (Category=Regression) and
/// open Phase 2 findings (Category=ReviewFinding). No Docker needed.
/// </summary>
[Collection("DuckDb")]
[Trait("Database", "DuckDb")]
public class RuntimeFindingsTests : IClassFixture<RuntimeFindingsFixture>
{
    private readonly IServiceProvider _services;

    public RuntimeFindingsTests(RuntimeFindingsFixture fixture)
    {
        var services = new ServiceCollection();
        services.AddPagin8(cfg => cfg.DatabaseType = DatabaseType.PostgreSql);
        services.AddPagin8BackendDuckDb(_ => fixture.Connection.Duplicate(), options => options.CommandTimeout = 30);
        _services = services.BuildServiceProvider().CreateScope().ServiceProvider;
    }

    // --- Phase 1 (v1.8.1 — fixed, Category=Regression) ---

    // D1: DuckDB SUM(INTEGER) returns HUGEINT (BigInteger) which Convert.ToDecimal rejects with InvalidCastException.
    [Fact]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    public async Task DuckDb_GetAggregatesAsync_OnIntegerSum_MustSucceed()
    {
        var provider = _services.GetRequiredService<IDuckDbFilterProvider>();

        var aggregates = await provider.GetAggregatesAsync<RuntimeRow>("runtime_rows", FilteredDataQuery.Create(""));

        aggregates["amountSum"].Should().Be(2800m);
    }

    // H2 / PGA work_item #27: `in` and `not.in` on decimal amounts under sr-Latn-RS must match exact decimals
    // (never split 5.11 into 5 and 11, or miss 40902.63 in not.in).
    [Theory]
    [Trait("Category", "Regression")]
    [Trait("Phase", "1.8.1")]
    [InlineData("price=in.(5.11,5200)", new[] { 3, 6 })]
    [InlineData("price=not.in.(40902.63,31100)", new[] { 3, 4, 5, 6, 7 })]
    public async Task H2_WorkItem27_DecimalInAndNotIn_UnderSerbianLocale_MustMatchExactDecimalsInDuckDb(string filter, int[] expectedIds)
    {
        var provider = _services.GetRequiredService<IDuckDbFilterProvider>();
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo("sr-Latn-RS");
        try
        {
            var result = await provider.GetAsync<RuntimeRow>("runtime_rows", FilteredDataQuery.Create($"{filter}&paging=(limit.100)"));

            result.Data.Select(r => r.Id).Should().BeEquivalentTo(expectedIds);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // --- Phase 2 (v1.9.0 — deferred until Phase 2 implementation) ---
    /*
    // Plain-column Cyrillic & diacritics (2c) + empirical DuckDB Unicode lower() check.
    [Theory]
    [Trait("Category", "ReviewFinding")]
    [Trait("Phase", "1.9.0")]
    [InlineData("code=in.(4/\u043f)", new[] { 1, 2, 3 })]
    [InlineData("code=eq.\u010ca\u010dak", new[] { 4, 5, 6 })]
    [InlineData("code=cs.\u010ca\u010d", new[] { 4, 5, 6 })]
    public async Task PlainColumn_CyrillicAndDiacritics_MustMatchStoredRowsInDuckDb(string filter, int[] expectedIds)
    {
        var provider = _services.GetRequiredService<IDuckDbFilterProvider>();

        var result = await provider.GetAsync<RuntimeRow>("runtime_rows", FilteredDataQuery.Create($"{filter}&paging=(limit.100)"));

        result.Data.Select(r => r.Id).Should().BeEquivalentTo(expectedIds);
    }

    // S1 end-to-end: `code=eq.%` must NOT return every row in the table.
    [Fact]
    [Trait("Category", "ReviewFinding")]
    [Trait("Phase", "1.9.0")]
    public async Task S1_EqualsPercent_MustNotReturnAllRows()
    {
        var provider = _services.GetRequiredService<IDuckDbFilterProvider>();

        var result = await provider.GetAsync<RuntimeRow>("runtime_rows", FilteredDataQuery.Create("code=eq.%25&paging=(limit.100)"));

        result.Data.Should().BeEmpty("no row has literal code '%', so eq.% must not act as a wildcard returning all 7 rows");
    }

    // N1 end-to-end: [JsonIgnore] property must not allow prefix-oracle extraction via `stw.`.
    [Fact]
    [Trait("Category", "ReviewFinding")]
    [Trait("Phase", "1.9.0")]
    public async Task N1_JsonIgnoreSecret_MustNotBeExtractableViaPrefixFilter()
    {
        var provider = _services.GetRequiredService<IDuckDbFilterProvider>();

        var act = () => provider.GetAsync<RuntimeRow>("runtime_rows", FilteredDataQuery.Create("secret_hash=stw.alpha&paging=(limit.100)"));

        await act.Should().ThrowAsync<_1Dev.Pagin8.Internal.Exceptions.Base.Pagin8Exception>();
    }
    */

    private sealed class RuntimeRow
    {
        [Key]
        public int Id { get; set; }

        public string Code { get; set; } = string.Empty;

        [Aggregate(AggregateType.Sum)]
        public int Amount { get; set; }

        public decimal Price { get; set; }

        [JsonIgnore]
        public string Secret_hash { get; set; } = string.Empty;
    }
}
