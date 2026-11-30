using _1Dev.Pagin8.Extensions.Backend.Interfaces;
using _1Dev.Pagin8.Extensions.Backend.Models;
using _1Dev.Pagin8.Input;
using Attributes;
using Dapper;
using InterpolatedSql.Dapper;
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;

namespace _1Dev.Pagin8.Extensions.Backend.Implementations;

/// <summary>
/// Filter provider implementation using Pagin8 SqlQueryBuilder.
/// </summary>
public class FilterProvider : IFilterProvider
{
    private readonly IDbConnectionFactory _connectionFactory;
    private readonly ISqlQueryBuilder _sqlQueryBuilder;
    private readonly int? _defaultCommandTimeout;

    private static readonly ConcurrentDictionary<Type, IReadOnlyList<(PropertyInfo Property, string Func)>> AggregateColumnsCache = new();

    static FilterProvider() => DateOnlyTypeHandler.EnsureRegistered();

    private static IReadOnlyList<(PropertyInfo Property, string Func)> GetAggregateColumns(Type type)
        => AggregateColumnsCache.GetOrAdd(type, static t =>
            t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy)
                .SelectMany(p => p.GetCustomAttributes()
                    .Where(a => a.GetType().Name == nameof(AggregateAttribute))
                    .Select(attr =>
                    {
                        // Prefer strongly-typed path for Attributes.AggregateAttribute.
                        // Fall back to reflection for any same-named attribute from another namespace.
                        var func = attr is AggregateAttribute typed
                            ? typed.AggregateType switch
                            {
                                AggregateType.Sum   => "SUM",
                                AggregateType.Count => "COUNT",
                                AggregateType.Min   => "MIN",
                                AggregateType.Max   => "MAX",
                                AggregateType.Avg   => "AVG",
                                _                   => "SUM"
                            }
                            : (attr.GetType().GetProperty("AggregateType")?.GetValue(attr)?.ToString() ?? "Sum") switch
                            {
                                "Sum"   => "SUM",
                                "Count" => "COUNT",
                                "Min"   => "MIN",
                                "Max"   => "MAX",
                                "Avg"   => "AVG",
                                _       => "SUM"
                            };
                        // Results are returned as decimal and NULL is coalesced to 0, so only COUNT works on non-numeric columns
                        if (func != "COUNT" && !IsNumeric(p.PropertyType))
                            throw new InvalidOperationException($"[{nameof(AggregateAttribute)}] {func} on {t.Name}.{p.Name} requires a numeric property, but it is {p.PropertyType.Name}. Only Count is supported for non-numeric properties.");

                        return (Property: p, Func: func);
                    }))
                .ToList());

    private static bool IsNumeric(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsEnum) return false;

        return Type.GetTypeCode(type) is TypeCode.Byte or TypeCode.SByte or TypeCode.Int16 or TypeCode.UInt16
            or TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64
            or TypeCode.Single or TypeCode.Double or TypeCode.Decimal;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="FilterProvider"/> class.
    /// </summary>
    /// <param name="connectionFactory">The database connection factory.</param>
    /// <param name="sqlQueryBuilder">The Pagin8 SQL query builder.</param>
    /// <param name="defaultCommandTimeout">Optional default SQL command timeout in seconds applied to every query. Null uses the Dapper default (30 s).</param>
    /// <exception cref="ArgumentNullException">Thrown when any required parameter is null.</exception>
    public FilterProvider(IDbConnectionFactory connectionFactory, ISqlQueryBuilder sqlQueryBuilder, int? defaultCommandTimeout = null)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        _sqlQueryBuilder = sqlQueryBuilder ?? throw new ArgumentNullException(nameof(sqlQueryBuilder));
        _defaultCommandTimeout = defaultCommandTimeout;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Executes a filtered query and returns paged results.
    /// </summary>
    public Task<PagedResults<TResponse>> GetAsync<TResponse>(string viewName, FilteredDataQuery query, int? commandTimeout = null)
        where TResponse : class
        => GetAsync<TResponse>(viewName, query, CancellationToken.None, commandTimeout);

    /// <summary>
    /// Executes a filtered query and returns paged results; cancelling the token stops the query
    /// on the database and throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public Task<PagedResults<TResponse>> GetAsync<TResponse>(string viewName, FilteredDataQuery query, CancellationToken cancellationToken, int? commandTimeout = null)
        where TResponse : class
        => RunAsync(() => GetInternalAsync<TResponse>(viewName, query, commandTimeout, cancellationToken), cancellationToken);

    private async Task<PagedResults<TResponse>> GetInternalAsync<TResponse>(string viewName, FilteredDataQuery query, int? commandTimeout, CancellationToken cancellationToken)
        where TResponse : class
    {
        var timeout = commandTimeout ?? _defaultCommandTimeout;
        using var connection = _connectionFactory.Create();

        var inputParams = QueryInputParameters.Create(
            sql: viewName,
            queryString: query.QueryString,
            defaultQueryString: query.DefaultQuery,
            ignoreLimit: query.IgnoreLimit,
            isJson: query.IsJson,
            ignorePaging: false
        );

        var qbParams = QueryBuilderParameters.Create(
            connection: connection,
            baseQuery: GetBaseQuery(viewName),
            inputParameters: inputParams
        );

        var buildResult = _sqlQueryBuilder.BuildSqlQuery<TResponse>(qbParams);

        if (buildResult.Builder is null)
        {
            int? countOnly = buildResult.Meta.ShowCount
                ? await GetCountInternalAsync<TResponse>(connection, viewName, query, timeout, cancellationToken)
                : null;
            return new PagedResults<TResponse>
            {
                Data = [],
                TotalRows = countOnly,
                Meta = buildResult.Meta
            };
        }

        var data = await FetchDataAsync<TResponse>(buildResult.Builder, query, timeout, cancellationToken);
        int? count = buildResult.Meta.ShowCount
            ? await GetCountInternalAsync<TResponse>(connection, viewName, query, timeout, cancellationToken)
            : null;

        return new PagedResults<TResponse>
        {
            Data = data,
            TotalRows = count,
            Meta = buildResult.Meta
        };
    }

    private async Task<IEnumerable<TResponse>> FetchDataAsync<TResponse>(
        InterpolatedSql.Dapper.SqlBuilders.QueryBuilder builder,
        FilteredDataQuery query,
        int? timeout,
        CancellationToken cancellationToken) where TResponse : class
    {
        if (query.IsJson)
        {
            var json = await builder.QueryFirstOrDefaultAsync<string>(commandTimeout: timeout, cancellationToken: cancellationToken);
            return string.IsNullOrEmpty(json) || json == "[]"
                ? []
                : JsonSerializer.Deserialize<IEnumerable<TResponse>>(json, JsonOptions) ?? [];
        }

        return await builder.QueryAsync<TResponse>(commandTimeout: timeout, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Gets the count of rows matching the filter.
    /// </summary>
    public Task<int> GetCountAsync<TResponse>(string viewName, FilteredDataQuery query, int? commandTimeout = null)
        where TResponse : class
        => GetCountAsync<TResponse>(viewName, query, CancellationToken.None, commandTimeout);

    /// <summary>
    /// Gets the count of rows matching the filter; cancelling the token stops the query on the
    /// database and throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public Task<int> GetCountAsync<TResponse>(string viewName, FilteredDataQuery query, CancellationToken cancellationToken, int? commandTimeout = null)
        where TResponse : class
        => RunAsync(async () =>
        {
            var timeout = commandTimeout ?? _defaultCommandTimeout;
            using var connection = _connectionFactory.Create();
            return await GetCountInternalAsync<TResponse>(connection, viewName, query, timeout, cancellationToken);
        }, cancellationToken);

    private async Task<int> GetCountInternalAsync<TResponse>(
        IDbConnection connection,
        string viewName,
        FilteredDataQuery query,
        int? commandTimeout,
        CancellationToken cancellationToken) where TResponse : class
    {
        var inputParams = QueryInputParameters.Create(
            sql: viewName,
            queryString: query.QueryString,
            defaultQueryString: query.DefaultQuery,
            ignoreLimit: true,
            isJson: false,
            ignorePaging: true
        );

        var qbParams = QueryBuilderParameters.Create(
            connection: connection,
            baseQuery: GetBaseCountQuery(viewName),
            inputParameters: inputParams
        );

        var buildResult = _sqlQueryBuilder.BuildSqlQuery<TResponse>(qbParams);

        if (buildResult.Builder is null)
            return 0;

        return await buildResult.Builder.ExecuteScalarAsync<int>(commandTimeout: commandTimeout, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Gets aggregate values for properties decorated with <see cref="AggregateAttribute"/>.
    /// </summary>
    /// <remarks>
    /// The concrete <see cref="AggregateAttribute"/> type (namespace <c>Attributes</c>) is
    /// recognized via a strongly-typed path. Any other attribute whose simple type name is also
    /// <c>AggregateAttribute</c> and that exposes an <c>AggregateType</c> property is supported
    /// via a reflection fallback, preserving backward compatibility with convention-based usage.
    /// </remarks>
    public Task<IDictionary<string, decimal>> GetAggregatesAsync<T>(string viewName, FilteredDataQuery query, int? commandTimeout = null)
        where T : class
        => GetAggregatesAsync<T>(viewName, query, CancellationToken.None, commandTimeout);

    /// <summary>
    /// Gets aggregate values; cancelling the token stops the query on the database and throws
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public Task<IDictionary<string, decimal>> GetAggregatesAsync<T>(string viewName, FilteredDataQuery query, CancellationToken cancellationToken, int? commandTimeout = null)
        where T : class
        => RunAsync(() => GetAggregatesInternalAsync<T>(viewName, query, commandTimeout, cancellationToken), cancellationToken);

    private async Task<IDictionary<string, decimal>> GetAggregatesInternalAsync<T>(string viewName, FilteredDataQuery query, int? commandTimeout, CancellationToken cancellationToken)
        where T : class
    {
        var columns = GetAggregateColumns(typeof(T));

        if (columns.Count == 0)
            return new Dictionary<string, decimal>();

        var selectParts = columns.Select(x =>
        {
            var camelName = JsonNamingPolicy.CamelCase.ConvertName(x.Property.Name);
            var alias = $"{camelName}{x.Func[0]}{x.Func[1..].ToLowerInvariant()}";
            return $"COALESCE({x.Func}({x.Property.Name}), 0) AS \"{alias}\"";
        });

        var selectClause = string.Join(", ", selectParts);
        var timeout = commandTimeout ?? _defaultCommandTimeout;

        using var connection = _connectionFactory.Create();

        var inputParams = QueryInputParameters.Create(
            sql: viewName,
            queryString: query.QueryString,
            defaultQueryString: query.DefaultQuery,
            ignoreLimit: true,
            isJson: false,
            ignorePaging: true
        );

        var qbParams = QueryBuilderParameters.Create(
            connection: connection,
            baseQuery: GetBaseAggregateQuery(viewName, selectClause),
            inputParameters: inputParams
        );

        var buildResult = _sqlQueryBuilder.BuildSqlQuery<T>(qbParams);

        if (buildResult.Builder is null)
            return new Dictionary<string, decimal>();

        var rows = await buildResult.Builder.QueryAsync<dynamic>(commandTimeout: timeout, cancellationToken: cancellationToken);
        var row = rows.FirstOrDefault();
        if (row is null) return new Dictionary<string, decimal>();

        return ((IDictionary<string, object>)row)
            .ToDictionary(kvp => kvp.Key, kvp => ConvertAggregateToDecimal(kvp.Value));
    }

    private static decimal ConvertAggregateToDecimal(object? value) => value switch
    {
        null => 0m,
        decimal d => d,
        BigInteger bi => (decimal)bi,
        _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture)
    };

    // Every provider reports a cancelled query the same way: SqlClient throws a SqlException
    // ("Operation cancelled by user"), DuckDB its own OperationCanceledException, Npgsql one for
    // the token. A timeout is not a cancellation and keeps its own exception.
    private static async Task<TResult> RunAsync<TResult>(Func<Task<TResult>> run, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await run();
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested
                                   && !(ex is OperationCanceledException cancelled && cancelled.CancellationToken == cancellationToken))
        {
            throw new OperationCanceledException("The query was cancelled.", ex, cancellationToken);
        }
    }

    // IMPORTANT: viewName is developer-controlled SQL (table/view/subquery); NEVER pass untrusted user input here.
    private static FormattableString GetBaseQuery(string viewName)
        => $"/**select**/ FROM {viewName:raw} WHERE 1=1 /**filters**/";

    private static FormattableString GetBaseCountQuery(string viewName)
        => $"SELECT COUNT(*) FROM {viewName:raw} WHERE 1=1 /**filters**/";

    private static FormattableString GetBaseAggregateQuery(string viewName, string selectClause)
        => $"SELECT {selectClause:raw} FROM {viewName:raw} WHERE 1=1 /**filters**/";
}
