using _1Dev.Pagin8.Extensions;
using _1Dev.Pagin8.Extensions.Backend.Extensions;
using _1Dev.Pagin8.Extensions.Backend.Interfaces;
using _1Dev.Pagin8.Extensions.Backend.Models;
using _1Dev.Pagin8.Input;
using _1Dev.Pagin8.Internal.Configuration;
using _1Dev.Pagin8.Internal.Tokenizer;
using _1Dev.Pagin8.Internal.Tokenizer.Tokens;
using Dapper;
using DuckDB.NET.Data;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace _1Dev.Pagin8.Test.IntegrationTests;

public sealed class EncodedDelimiterFixture : IAsyncLifetime
{
    public DuckDBConnection Connection { get; } = new("DataSource=:memory:");

    public async Task InitializeAsync()
    {
        await Connection.OpenAsync();
        await Connection.ExecuteAsync("CREATE TABLE text_rows (id INTEGER PRIMARY KEY, code VARCHAR)");
        await Connection.ExecuteAsync("INSERT INTO text_rows VALUES (1, 'M&S'), (2, 'M'), (3, 'S d.o.o.'), (4, 'A=B')");
    }

    public Task DisposeAsync()
    {
        Connection.Dispose();
        return Task.CompletedTask;
    }
}

// A client encodes '&' and '=' inside a filter value (%26, %3D), so they are part of the value.
// TokenHelper.Normalize decodes the whole query before it is split at '&', which turns them back
// into delimiters: the value is cut short, and the rest becomes a filter of its own.
[Collection("DuckDb")]
[Trait("Category", "Integration")]
[Trait("Database", "DuckDb")]
public class EncodedDelimiterInValueTests : IClassFixture<EncodedDelimiterFixture>
{
    private readonly IServiceProvider _services;

    public EncodedDelimiterInValueTests(EncodedDelimiterFixture fixture)
    {
        var services = new ServiceCollection();
        services.AddPagin8(cfg => cfg.DatabaseType = DatabaseType.PostgreSql);
        services.AddPagin8BackendDuckDb(_ => fixture.Connection.Duplicate(), options => options.CommandTimeout = 30);
        _services = services.BuildServiceProvider().CreateScope().ServiceProvider;
    }

    [Fact]
    public void An_encoded_ampersand_stays_inside_the_value()
    {
        var tokens = new Tokenizer().Tokenize("code=cs.M%26S");

        tokens.Should().ContainSingle()
            .Which.Should().BeOfType<ComparisonToken>()
            .Which.Value.Should().Be("M&S");
    }

    [Fact]
    public void An_encoded_filter_inside_a_value_does_not_become_a_filter()
    {
        var tokens = new Tokenizer().Tokenize("code=cs.foo%26code%3Deq.123");

        tokens.Should().ContainSingle()
            .Which.Should().BeOfType<ComparisonToken>()
            .Which.Value.Should().Be("foo&code=eq.123");
    }

    // "&" alone, as typed on pga-dev (2026-11-29 00:31): the value is cut to nothing, and the
    // DuckDB visitor then fails on it (NullReferenceException in IsCaseless, HTTP 500).
    [Fact]
    public async Task A_lone_encoded_ampersand_is_a_value_not_a_crash()
    {
        var provider = _services.GetRequiredService<IDuckDbFilterProvider>();

        var act = () => provider.GetAsync<TextRow>("text_rows", FilteredDataQuery.Create("code=cs.%26&paging=(limit.100)"));

        (await act.Should().NotThrowAsync()).Subject.Data.Select(r => r.Id).Should().BeEquivalentTo([1]);
    }

    [Fact]
    public async Task An_empty_text_value_is_refused_as_a_query_error_not_a_crash()
    {
        var provider = _services.GetRequiredService<IDuckDbFilterProvider>();

        var act = () => provider.GetAsync<TextRow>("text_rows", FilteredDataQuery.Create("code=cs.&paging=(limit.100)"));

        await act.Should().ThrowAsync<_1Dev.Pagin8.Internal.Exceptions.Base.Pagin8Exception>();
    }

    [Theory]
    [InlineData("code=cs.M%26S", new[] { 1 })]
    [InlineData("code=eq.A%3DB", new[] { 4 })]
    public async Task A_value_with_an_encoded_delimiter_finds_exactly_its_rows(string filter, int[] expected)
    {
        var provider = _services.GetRequiredService<IDuckDbFilterProvider>();

        var result = await provider.GetAsync<TextRow>("text_rows", FilteredDataQuery.Create($"{filter}&paging=(limit.100)"));

        result.Data.Select(r => r.Id).Should().BeEquivalentTo(expected);
    }
}
