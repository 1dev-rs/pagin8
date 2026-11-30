using _1Dev.Pagin8.Extensions;
using _1Dev.Pagin8.Internal.DateProcessor;
using _1Dev.Pagin8.Internal.Exceptions.Base;
using _1Dev.Pagin8.Internal.Exceptions.StatusCodes;
using _1Dev.Pagin8.Internal.Helpers;
using _1Dev.Pagin8.Internal.Metadata.Models;
using _1Dev.Pagin8.Internal.Tokenizer.Contracts;
using _1Dev.Pagin8.Internal.Tokenizer.Operators;
using _1Dev.Pagin8.Internal.Tokenizer.Tokens;
using _1Dev.Pagin8.Internal.Tokenizer.Tokens.Sort;
using _1Dev.Pagin8.Internal.Validators;
using AspNet.Transliterator;
using InterpolatedSql.SqlBuilders;
using Pagin8.Internal.Configuration;
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Data.SqlTypes;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Text;
using QueryBuilder = InterpolatedSql.Dapper.SqlBuilders.QueryBuilder;

namespace _1Dev.Pagin8.Internal.Visitors;

public class SqlServerTokenVisitor(IPagin8MetadataProvider metadata, IDateProcessor dateProcessor) : ISqlTokenVisitor
{
    #region Public methods

    public QueryBuilderResult Visit<T>(ComparisonToken token, QueryBuilderResult result) where T : class
    {
        var (procType, innerType) = DetermineProcessingType(typeof(T), token.JsonPath);

        // [CompareTime]: the value's interval, compared with the column itself (TimeInterval).
        if (procType == ProcessingType.Regular && GetColumnInfo(innerType, token.Field) is { CompareTime: true } timeColumn)
        {
            ComparisonValidator.EnsureTypeCodeOperatorValid(TypeCode.DateTime, token.Operator);
            // A DateTime parameter is sent as datetime, rounded to 1/300 s, which would move a
            // millisecond bound; as ISO text cast to datetime2 it stays exact.
            result.Builder += TimeInterval.BuildSql(TryFormatColumnName(timeColumn.Name), token,
                b => $"CAST({b.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture)} AS DATETIME2)");
            return result;
        }

        var comparison = GenerateDatabaseComparison(innerType, token);
        var typeCode = GetTypeCodeForProperty(innerType, token.Field);
        var isText = IsText(typeCode);

        var leftHandSide = GetLeftHandSideExpression(procType, comparison.Column, token.JsonPath, typeCode);

        var query = BuildQuery(leftHandSide, typeCode, token, isText, comparison);
        TryHandleNullColumns(leftHandSide, token, ref query);
        result.Builder += query;

        return result;
    }

    public QueryBuilderResult Visit<T>(GroupToken groupToken, QueryBuilderResult result) where T : class
    {
        var builder = result.Builder;

        if (groupToken.IsNegated)
        {
            builder += $"{EngineDefaults.Config.Negation:raw} ";
        }

        builder += $"(";

        if (!string.IsNullOrEmpty(groupToken.JsonPath))
        {
            groupToken.Tokens.Update(x => x.JsonPath = groupToken.JsonPath);
        }

        for (var index = 0; index < groupToken.Tokens.Count; index++)
        {
            var child = groupToken.Tokens[index];

            ProcessChildToken<T>(child, result);

            if (QueryBuilderHelper.HasNextToken(index, groupToken.Tokens))
            {
                builder += $"{groupToken.GetSqlOperator():raw}";
            }
        }

        builder += $")";

        return result;
    }

    public QueryBuilderResult Visit<T>(InToken token, QueryBuilderResult result) where T : class
    {
        var (procType, innerType) = DetermineProcessingType(typeof(T), token.JsonPath);
        var comparison = GenerateDatabaseComparison(innerType, token);
        var typeCode = GetTypeCodeForProperty(innerType, token.Field);
        var isText = IsText(typeCode);

        var column = GetLeftHandSideExpression(procType, comparison.Column, token.JsonPath, typeCode);

        var query = GenerateInQuery(column, isText, token, comparison);

        TryHandleNullColumns(column, token, ref query);
        result.Builder += query;

        return result;
    }

    public QueryBuilderResult Visit<T>(SortToken token, QueryBuilderResult result) where T : class
    {
        MapPlaceholderToKey<T>(token.SortExpressions);
        AssertFieldsSortable<T>(token.SortExpressions);
        BuildSortConditions<T>(result.Builder, token.SortExpressions);
        BuildSortOrder<T>(result.Builder, token);
        return result;
    }

    public QueryBuilderResult Visit<T>(SelectToken token, QueryBuilderResult result) where T : class
    {
        if (result.Builder == null!) return result; // Skip select for count only

        var requestedFields = !token.Fields.Contains(QueryConstants.SelectAsterisk) ?
            token.Fields.ToList() :
            metadata.Get(typeof(T)).Select(x => x.Name).ToList();

        EnsureMandatoryFieldsInSelectionList<T>(token);
        var formattedSelectFields = token.Fields.Select(f =>
            f == QueryConstants.SelectAsterisk
                ? QueryConstants.SelectAsterisk
                : TryFormatColumnName(GetColumnInfoOrThrow<T>(f, useTranslit: false).Name));
        var sel = string.Join(", ", formattedSelectFields);

        result.Builder.Select($"{sel:raw}");
        result.Meta.RequestedFields = requestedFields;
        result.Meta.SelectedFields = token.Fields;

        return result;
    }

    public QueryBuilderResult Visit<T>(PagingToken token, QueryBuilderResult result) where T : class
    {
        token.Sort?.Accept<T>(this, result);

        // SQL Server requires ORDER BY before OFFSET...FETCH NEXT.
        // When no sort is specified but a limit is, emit a no-op ORDER BY so the
        // generated SQL stays valid.
        if (token.Sort is null && token.Limit is not null)
            result.Builder += $"ORDER BY (SELECT NULL)";

        token.Limit?.Accept<T>(this, result);
        token.Count?.Accept<T>(this, result);

        return result;
    }

    public QueryBuilderResult Visit<T>(ShowCountToken token, QueryBuilderResult result) where T : class
    {
        result.Meta.ShowCount = token.Value;

        return result;
    }

    public QueryBuilderResult Visit<T>(MetaIncludeToken token, QueryBuilderResult result) where T : class
    {
        result.Meta.SetAdditionalInfo(token);

        return result;
    }

    public QueryBuilderResult Visit<T>(NestedFilterToken token, QueryBuilderResult result) where T : class
    {
        var columnInfo = GetColumnInfoOrThrow<T>(token.Field);
        var (processingType, _) = DetermineProcessingType(columnInfo.Type, token.Field);

        if (processingType == ProcessingType.JsonArray)
        {
            HandleJsonArrayFilter(token, result, columnInfo);
        }
        else
        {
            HandleRegularFilter(token, result, columnInfo);
        }

        return result;
    }

    public QueryBuilderResult Visit<T>(ArrayOperationToken token, QueryBuilderResult result) where T : class
    {
        var elementType = GetArrayElementTypeOrThrow<T>(token.Field, out var propertyType);

        var isSimple =
            elementType.IsPrimitive ||
            elementType == typeof(string) ||
            !typeof(IEnumerable).IsAssignableFrom(typeof(T));

        if (isSimple)
        {
            ProcessSimpleTypeArray(token, result, propertyType);
        }
        else
        {
            ProcessComplexTypeArray(token, result, propertyType);
        }

        return result;
    }

    public QueryBuilderResult Visit<T>(DateRangeToken token, QueryBuilderResult result) where T : class
    {
        var (procType, innerType) = DetermineProcessingType(typeof(T), token.JsonPath);
        var columnInfo = GetColumnInfoOrThrow(innerType, token.Field);
        var typeCode = GetTypeCodeForProperty(innerType, token.Field);
        var underlyingType = Nullable.GetUnderlyingType(columnInfo.Type) ?? columnInfo.Type;
        if (underlyingType != typeof(DateTime) && underlyingType != typeof(DateOnly) && underlyingType != typeof(DateTimeOffset))
            throw new Pagin8Exception(Pagin8StatusCode.Pagin8_UnsupportedComparison.Code, $"Date range operator is not supported for field '{token.Field}' of type {underlyingType.Name}.");
        var formattedName = TryFormatColumnName(columnInfo.Name);
        var leftHandSide = GetLeftHandSideExpression(procType, formattedName, token.JsonPath, typeCode);

        var currentDate = DateTime.Now;

        var goBackwards = token.Operator is DateRangeOperator.Ago;

        var (startDate, endDate) = dateProcessor.GetStartAndEndOfRelativeDate(currentDate, token.Value, token.Range, goBackwards, token.Exact, token.Strict);

        // DateOnly columns have no time part, so the range is compared on whole days
        if (columnInfo.Type.IsDateOnly())
        {
            startDate = startDate.Date;
            endDate = endDate.Date;
        }

        var query =
            (FormattableString)
            $"{leftHandSide:raw} {token.GetSqlOperator():raw} {startDate:yyyy-MM-dd HH:mm:ss.fffffff} AND {endDate:yyyy-MM-dd HH:mm:ss.fffffff}";

        TryHandleNullColumns(leftHandSide, token, ref query);
        result.Builder += query;

        return result;
    }

    public QueryBuilderResult Visit<T>(IsToken token, QueryBuilderResult result) where T : class
    {
        var (procType, innerType) = DetermineProcessingType(typeof(T), token.JsonPath);
        var columnInfo = GetColumnInfoOrThrow(innerType, token.Field);
        var typeCode = GetTypeCodeForProperty(innerType, token.Field);
        var negation = token.IsNegated ? EngineDefaults.Config.Negation : "";

        result.Builder += $"(";

        var formattedName = TryFormatColumnName(columnInfo.Name);
        var leftHandSide = GetLeftHandSideExpression(procType, formattedName, token.JsonPath, typeCode);

        if (token.IsEmptyQuery)
        {
            AppendEmptyQueryConditions(result, innerType, token, leftHandSide, negation);
        }
        else
        {
            AppendValueQueryCondition(result, token, leftHandSide, negation);
        }

        result.Builder += $")";
        return result;
    }

    public QueryBuilderResult Visit<T>(LimitToken token, QueryBuilderResult result) where T : class
    {
        if (token.Value <= 0)
            throw new Pagin8Exception(
                Pagin8StatusCode.Pagin8_InvalidLimit.Code,
                $"Limit value must be a positive integer, but was {token.Value}"
            );

        result.Builder += $"OFFSET 0 ROWS FETCH NEXT {token.Value} ROWS ONLY";
        return result;
    }

    #endregion

    #region Private methods

    private static FormattableString BuildQuery(string column, TypeCode typeCode, ComparisonToken token, bool isText, DbComparison comparison)
    {
        return typeCode == TypeCode.DateTime
            ? $"CAST({column:raw} AS DATE) {GetSqlServerSqlOperator(token, isText):raw} CAST({comparison.Value} AS DATE)"
            : (FormattableString)$"{column:raw} {GetSqlServerSqlOperator(token, isText):raw} {comparison.Value} {TryEscapeSpecialChars(token.Operator):raw}";
    }

    /// <summary>
    /// Returns the correct SQL comparison operator for SQL Server, bypassing the global
    /// <c>Pagin8Runtime.Config.DatabaseType</c> flag that the shared <see cref="SqlOperatorProcessor"/>
    /// uses. When the app is configured for PostgreSQL (main DB) but also has an SQL Server
    /// connection (archive DB), the shared helpers would return "ILIKE" — which is invalid on
    /// SQL Server. This method always returns LIKE / NOT LIKE for text comparisons.
    /// </summary>
    private static string GetSqlServerSqlOperator(ComparisonToken token, bool isText)
    {
        return token.Operator switch
        {
            // LIKE-family operators: always use SQL Server syntax
            ComparisonOperator.Like      => token.IsNegated ? "NOT LIKE" : "LIKE",
            ComparisonOperator.Contains  => token.IsNegated ? "NOT LIKE" : "LIKE",
            ComparisonOperator.StartsWith => token.IsNegated ? "NOT LIKE" : "LIKE",
            ComparisonOperator.EndsWith  => token.IsNegated ? "NOT LIKE" : "LIKE",
            ComparisonOperator.Equals when isText => token.IsNegated ? "NOT LIKE" : "LIKE",
            // All other operators (=, >, <, >=, <=, IS, IN, BETWEEN) are the same across
            // database engines — the shared helper is safe for these.
            _ => token.GetSqlOperator(isText)
        };
    }

    private void BuildSortConditions<T>(QueryBuilder builder, IReadOnlyList<SortExpression> sortExpressions) where T : class
    {
        if (sortExpressions.All(x => string.IsNullOrEmpty(x.LastValue))) return;

        builder += $"(";
        for (var i = 0; i < sortExpressions.Count; i++)
        {
            if (i > 0)
            {
                builder += $" OR ";
            }

            builder += $"(";

            for (var j = 0; j <= i; j++)
            {
                var currentSortExpression = sortExpressions[j];
                var currentField = currentSortExpression.Field;
                var currentSortOrder = currentSortExpression.SortOrder;

                if (j > 0)
                {
                    builder += $" AND";
                }

                var formattedValue = FormatColumnValue<T>(currentField, currentSortExpression.LastValue);
                var formattedName = TryFormatColumnName(currentField);
                var @operator = GetComparisonOperator(j, i, currentSortOrder);

                var isNullAllowed = GetColumnInfo<T>(currentField, useTranslit: false).IsNullAllowed;

                if (currentSortExpression.LastValue is null && isNullAllowed)
                {
                    // ORDER BY sorts NULL as ISNULL(col, min), so a NULL cursor ($null) is min: equal
                    // to NULL and min itself, and after it every larger value (ascending) or every
                    // smaller one (descending). "col IS NULL" for the strict part, as before,
                    // repeated the NULL rows and skipped the values after them. An empty value
                    // ($empty or none) on a non-text column keeps the old condition below: clients
                    // that send it for a 0 or false would otherwise page through the same rows again.
                    var coalesce = GetCoalesceMinValue(GetTypeCodeForProperty<T>(currentField));
                    if (@operator is "=")
                        builder += $" ({formattedName:raw} IS NULL OR {formattedName:raw} = {coalesce})";
                    else
                        builder += $" ({formattedName:raw} IS NOT NULL AND {formattedName:raw} {@operator:raw} {coalesce})";
                }
                else if (formattedValue is null && @operator is "=")
                {
                    builder += $" {formattedName:raw} IS NULL";
                }
                else
                {
                    var columnInfo = GetColumnInfo<T>(currentField, useTranslit: false);
                    var typeCode = GetTypeCodeForProperty<T>(currentField);

                    if (columnInfo.IsNullAllowed)
                    {
                        if (formattedValue is null)
                        {
                            // An empty value on a non-text column: the 1.6.4 condition, unchanged.
                            builder += $" {formattedName:raw} IS NULL";
                        }
                        else
                        {
                            var coalesce = GetCoalesceMinValue(typeCode);
                            builder += $" ((ISNULL({formattedName:raw}, {coalesce}) {@operator:raw} {formattedValue} AND {formattedName:raw} IS NULL) OR ({formattedName:raw} IS NOT NULL AND {formattedName:raw} {@operator:raw} {formattedValue}))";
                        }
                    }
                    else
                    {
                        builder += $" {formattedName:raw} {@operator:raw} {formattedValue}";
                    }
                }
            }

            builder += $")";
        }
        builder += $")";
    }

    private void BuildSortOrder<T>(QueryBuilder builder, SortToken token) where T : class
    {
        builder += $"ORDER BY ";

        var added = false;
        var ordered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < token.SortExpressions.Count; index++)
        {
            var expression = token.SortExpressions[index];

            var columnInfo = GetColumnInfo<T>(expression.Field, useTranslit: false);

            // SQL Server refuses a column twice in ORDER BY ("A column has been specified more than
            // once"), which a sort naming the key next to $key (id.asc.5,$key.5) produces. The
            // repeated column cannot change the order, so it is left out.
            if (!ordered.Add(columnInfo.Name)) continue;

            if (added) builder += $",";

            var typeCode = GetTypeCodeForProperty<T>(columnInfo.Name);

            var formattedName = TryFormatColumnName(columnInfo.Name);

            if (columnInfo.IsNullAllowed)
            {
                var coalesce = GetCoalesceMinValue(typeCode);
                builder += $"ISNULL({formattedName:raw}, {coalesce}) {expression.SortOrder.GetQueryFromSortOrder().ToUpper():raw}";
            }
            else
            {
                builder += $"{formattedName:raw} {expression.SortOrder.GetQueryFromSortOrder().ToUpper():raw}";
            }

            added = true;
        }
    }

    private string GetLeftHandSideExpression(ProcessingType procType, string column, string? jsonPath, TypeCode typeCode)
    {
        var expression = procType switch
        {
            ProcessingType.JsonArray => $"JSON_VALUE(x.value, '$.{column}'){GetJsonFieldType(typeCode)}",
            ProcessingType.Json => $"JSON_VALUE({jsonPath}, '$.{column}'){GetJsonFieldType(typeCode)}",
            _ => column
        };

        // JSON_VALUE returns text, so dates would otherwise be compared as strings
        return procType != ProcessingType.Regular && typeCode == TypeCode.DateTime
            ? $"TRY_CONVERT(DATETIME2, {expression})"
            : expression;
    }

    private void AppendEmptyQueryConditions(QueryBuilderResult result, Type innerType, IsToken token, string leftHandSide, string negation)
    {
        var typeCode = GetTypeCodeForProperty(innerType, token.Field);
        var isText = IsText(typeCode);

        if (!isText)
        {
            // Non-text: only check NULL
            FormattableString query = $"{leftHandSide:raw} IS {negation:raw} NULL";
            result.Builder += query;
            return;
        }

        if (token.IsNegated)
        {
            // not.is.$empty → field IS NOT NULL AND field <> ''
            FormattableString query = $"{leftHandSide:raw} IS NOT NULL";
            result.Builder += query;
            result.Builder += $" AND ";
            query = $"{leftHandSide:raw} <> ''";
            result.Builder += query;
        }
        else
        {
            // is.$empty → field IS NULL OR field = ''
            FormattableString query = $"{leftHandSide:raw} IS NULL";
            result.Builder += query;
            result.Builder += $" OR ";
            query = $"{leftHandSide:raw} = ''";
            result.Builder += query;
        }
    }

    private static void AppendValueQueryCondition(QueryBuilderResult result, IsToken token, string leftHandSide, string negation)
    {
        var value = bool.Parse(token.Value);
        // SQL Server does not support the "IS TRUE"/"IS FALSE" syntax — only "IS NULL"/"IS NOT NULL" work.
        // Translate: IS TRUE → = 1, IS NOT TRUE → <> 1, IS FALSE → = 0, IS NOT FALSE → <> 0.
        var (sqlOp, bitValue) = (token.IsNegated, value) switch
        {
            (false, true)  => ("=",  1),   // IS TRUE
            (true,  true)  => ("<>", 1),   // IS NOT TRUE
            (false, false) => ("=",  0),   // IS FALSE
            (true,  false) => ("<>", 0),   // IS NOT FALSE
        };
        FormattableString query = $"{leftHandSide:raw} {sqlOp:raw} {bitValue}";
        result.Builder += query;
    }

    private void HandleJsonArrayFilter(NestedFilterToken token, QueryBuilderResult result, ColumnInfo columnInfo)
    {
        result.Builder += $"EXISTS (";
        ValidateJsonFieldName(token.Field);
        
        var innerBuilder = new QueryBuilder(result.Builder.DbConnection, 
            FormattableStringFactory.Create($"SELECT 1 FROM OPENJSON({token.Field}) AS x WHERE 1=1"));
        
        var innerResult = new QueryBuilderResult { Builder = innerBuilder };
        
        if (token.Tokens.Any())
        {
            innerResult.Builder += $" {EngineDefaults.Config.QueryJoinKeyword:raw} ";
        }
        
        AppendChildTokens(token, innerResult, columnInfo.Type);

        result.Builder += innerBuilder.Build();
        result.Builder += $")";
    }

    private void HandleRegularFilter(NestedFilterToken token, QueryBuilderResult result, ColumnInfo columnInfo)
    {
        result.Builder += $"(";
        AppendChildTokens(token, result, columnInfo.Type);
        result.Builder += $")";
    }

    private void AppendChildTokens(NestedFilterToken token, QueryBuilderResult result, Type innerType)
    {
        var first = true;

        foreach (var child in token.Tokens)
        {
            if (!first) result.Builder += $" {EngineDefaults.Config.QueryJoinKeyword:raw} ";
            first = false;

            DynamicVisit(child, result, innerType);
        }
    }

    private static string TryEscapeSpecialChars(ComparisonOperator op)
    {
        return op is ComparisonOperator.StartsWith or
            ComparisonOperator.EndsWith or
            ComparisonOperator.Contains or
            ComparisonOperator.Like ?
            $"ESCAPE '{QueryBuilderHelper.EscapeCharacter}' "
            : "";
    }

    private static object GetCoalesceMinValue(TypeCode typeCode)
    {
        switch (typeCode)
        {
            case TypeCode.String:
            case TypeCode.Char:
                return "''";
            case TypeCode.Int16:
            case TypeCode.UInt16:
            case TypeCode.Int32:
            case TypeCode.UInt32:
            case TypeCode.Int64:
            case TypeCode.UInt64:
            case TypeCode.Double:
            case TypeCode.Single:
            case TypeCode.Decimal:
                return -1;
            case TypeCode.DateTime:
                // Parameters are sent as SQL "datetime" by default, which cannot hold DateTime.MinValue (year 1)
                return SqlDateTime.MinValue.Value;
            // SQL Server has no boolean literal; 0 (int) is the BIT-compatible fallback
            // for ISNULL(boolCol, <coalesce>) so it's never formatted as "False" via ToString().
            case TypeCode.Boolean:
                return 0;
            default:
                throw new Pagin8Exception(Pagin8StatusCode.Pagin8_ColumnNotSortable.Code, $"Sorting nullable columns is not supported for type code: {typeCode}");
        }
    }

    private static FormattableString GenerateInQuery(string column, bool isText, InToken token, DbComparison comparison)
    {
        var @operator = token.GetSqlOperator(isText);

        // For non-text fields (numbers, dates, etc.), use standard IN operator
        if (!isText)
        {
            if (token.IsNegated)
                return $"{column:raw} NOT IN ({comparison.Value:raw})";
            
            return $"{column:raw} IN ({comparison.Value:raw})";
        }

        // For text fields, extract individual values and parameterize them
        var raw = (string)comparison.Value;
        var values = raw
            .Trim('(', ')')
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => v.Trim('\'', ' ').ToLowerInvariant())  // Values already lowercased during formatting
            .ToList();

        if (values.Count == 0)
        {
            return token.IsNegated 
                ? (FormattableString)$"1=1" 
                : (FormattableString)$"1=0";
        }

        // For LIKE-family operators (stw/enw/like/cs), FormatComparisonValue has already appended
        // the appropriate wildcard characters (e.g. 'epp%' for StartsWith).
        // Generate OR-connected LIKE clauses — NOT IN with wildcards is treated as a literal match,
        // not a pattern match, which would be semantically wrong.
        if (token.Comparison is ComparisonOperator.StartsWith or
                                ComparisonOperator.EndsWith or
                                ComparisonOperator.Contains or
                                ComparisonOperator.Like)
        {
            var escape = TryEscapeSpecialChars(token.Comparison);
            FormattableString likeClauses = $"LOWER({column:raw}) LIKE {values[0]} {escape:raw}";
            for (var i = 1; i < values.Count; i++)
            {
                likeClauses = $"{likeClauses} OR LOWER({column:raw}) LIKE {values[i]} {escape:raw}";
            }
            // Parens are required: without them, OR clauses in a multi-value case would break
            // AND/OR precedence when this clause appears at the top level (not inside a GroupToken).
            return token.IsNegated
                ? (FormattableString)$"NOT ({likeClauses})"
                : (FormattableString)$"({likeClauses})";
        }

        // OPTIMIZATION: Use SQL Server's IN clause with LOWER() for case-insensitive comparison
        // This is more efficient than multiple OR conditions
        // LOWER(column) IN (@p0, @p1, @p2)

        if (values.Count == 1)
        {
            var singleValue = values[0];
            return token.IsNegated
                ? (FormattableString)$"LOWER({column:raw}) <> {singleValue}"
                : (FormattableString)$"LOWER({column:raw}) = {singleValue}";
        }

        // For multiple values, build: LOWER(column) IN (val1, val2, val3) or NOT IN
        // Each value becomes a proper SQL parameter
        FormattableString result = $"LOWER({column:raw}) {(token.IsNegated ? "NOT IN" : "IN"):raw} ({values[0]}";
        
        // Append remaining values
        for (var i = 1; i < values.Count; i++)
        {
            result = $"{result}, {values[i]}";
        }
        
        // Close the IN clause
        result = $"{result})";
        
        return result;
    }

    private void MapPlaceholderToKey<T>(IReadOnlyCollection<SortExpression> sortExpressions) where T : class
    {
        if (sortExpressions == null) throw new Pagin8Exception(Pagin8StatusCode.Pagin8_MissingSortExpressions.Code);

        var keyExpressions = sortExpressions.Where(x => x.Field == QueryConstants.KeyPlaceholder);
        foreach (var keyExpression in keyExpressions)
        {
            keyExpression.Field = GetEntityKey<T>();
        }
    }

    private static string GetComparisonOperator(int j, int i, SortOrder sortOrder)
    {
        if (j == i)
        {
            return sortOrder == SortOrder.Ascending ? ">" : "<";
        }

        return "=";
    }

    private static void TryHandleNullColumns(string column, INegationAware token, ref FormattableString query)
    {
        if (!token.IsNegated) return;

        query = $"(({query}) OR {column:raw} IS NULL)";
    }

    private void ProcessChildToken<T>(Token token, QueryBuilderResult result) where T : class => token.Accept<T>(this, result);

    private ColumnInfo GetColumnInfo<T>(string field, bool useTranslit = true) where T : class => metadata.GetColumnInfo<T>(field, useTranslit);

    private ColumnInfo GetColumnInfo(Type type, string field, bool useTranslit = true) => metadata.GetColumnInfo(type, field, useTranslit);

    private ColumnInfo GetColumnInfoOrThrow<T>(string field, bool useTranslit = true) where T : class =>
        metadata.GetColumnInfo<T>(field, useTranslit)
        ?? throw new Pagin8Exception(Pagin8StatusCode.Pagin8_TokenFieldInvalid.Code, $"Field '{field}' does not exist on type '{typeof(T).Name}'.");

    private ColumnInfo GetColumnInfoOrThrow(Type type, string field, bool useTranslit = true) =>
        metadata.GetColumnInfo(type, field, useTranslit)
        ?? throw new Pagin8Exception(Pagin8StatusCode.Pagin8_TokenFieldInvalid.Code, $"Field '{field}' does not exist on type '{type.Name}'.");

    private TypeCode GetTypeCodeForProperty<T>(string field) where T : class => metadata.GetTypeCodeForProperty<T>(field);

    private TypeCode GetTypeCodeForProperty(Type type, string field) => metadata.GetTypeCodeForProperty(type, field);

    private string GetEntityKey<T>() where T : class => metadata.GetEntityKey<T>();

    private DbComparison GenerateDatabaseComparison(Type type, ComparisonToken token)
    {
        var columnInfo = GetColumnInfoOrThrow(type, token.Field);
        var typeCode = GetTypeCodeForProperty(type, token.Field);

        ComparisonValidator.EnsureTypeCodeOperatorValid(typeCode, token.Operator);
        var formattedValue = FormatComparisonValue(token.Value, typeCode, token.Operator, columnInfo.IsTranslit);
        var formattedName = TryFormatColumnName(columnInfo.Name);

        return new DbComparison(formattedName, formattedValue);
    }

    private DbComparison GenerateDatabaseComparison(Type type, InToken token)
    {
        var columnInfo = GetColumnInfoOrThrow(type, token.Field);
        var typeCode = GetTypeCodeForProperty(type, token.Field);

        var values = token.Values.Trim('(', ')').Split(',', StringSplitOptions.RemoveEmptyEntries);

        var formattedValues = values
            .Select(v => FormatComparisonValue(v, typeCode, token.Comparison, columnInfo.IsTranslit))
            .ToArray();

        var formattedValue = JoinInArray(",", typeCode, formattedValues);
        var formattedName = TryFormatColumnName(columnInfo.Name);

        return new DbComparison(formattedName, formattedValue);
    }

    private static string JoinInArray(string separator, TypeCode typeCode, params object[] values)
    {
        var stringBuilder = new StringBuilder();

        for (var i = 0; i < values.Length; i++)
        {
            switch (typeCode)
            {
                case TypeCode.String:
                    stringBuilder.Append($"'{values[i]}'");
                    break;
                case TypeCode.DateTime:
                    stringBuilder.Append($"'{((DateTime)values[i]).ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture)}'");
                    break;
                default:
                    stringBuilder.Append(values[i] is IFormattable formattable
                        ? formattable.ToString(null, CultureInfo.InvariantCulture)
                        : values[i]);
                    break;
            }

            if (i != values.Length - 1)
            {
                stringBuilder.Append(separator);
            }
        }

        return stringBuilder.ToString();
    }

    private dynamic FormatComparisonValue(string value, TypeCode typeCode, ComparisonOperator comparison, bool isTranslit, bool isSort = false)
    {
        return typeCode switch
        {
            TypeCode.String => MapComparisonToSqlServerString(comparison, value, isTranslit, isSort),
            TypeCode.DateTime => DateParser.TryParseExactLocalDate(value, out var date) ? date : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Invalid date format '{value}'. Expected yyyy-MM-dd or ISO-8601."),
            TypeCode.Int16 => short.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var shortValue) ? shortValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int16"),
            TypeCode.Int32 => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue) ? intValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int32"),
            TypeCode.Int64 => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue) ? longValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int64"),
            TypeCode.Double => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) && double.IsFinite(doubleValue) ? doubleValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Double"),
            // SQL Server has no boolean literal — use BIT (1/0) so the value is never formatted
            // as C# "True"/"False" by the dynamic/.ToString() path in InterpolatedSql.
            TypeCode.Boolean => bool.TryParse(value, out var boolValue) ? (boolValue ? 1 : 0) : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Boolean"),
            TypeCode.Char => char.TryParse(value, out var charValue) ? Transliteration.ToLowerBoldLatin(charValue.ToString()) : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Char"),
            TypeCode.Decimal => decimal.TryParse(value, CultureInfo.InvariantCulture, out var decimalValue) ? decimalValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Decimal"),
            _ => throw new Pagin8Exception(Pagin8StatusCode.Pagin8_UnsupportedComparison.Code, $"Cannot format values for TypeCode {typeCode}")
        };
    }

    private static string MapComparisonToSqlServerString(ComparisonOperator comparisonOperator, string value, bool isTranslit, bool isSort)
    {
        if (isSort) return value;

        value = Transliteration.ToLowerBoldLatin(value) ?? string.Empty;

        var formatFunc = GetComparisonOperatorSqlServerFormatMap(comparisonOperator);

        return formatFunc(value);
    }

    private static Func<string, string> GetComparisonOperatorSqlServerFormatMap(ComparisonOperator op)
    {
        return op switch
        {
            ComparisonOperator.StartsWith => value => $"{EscapeSpecialCharactersForSqlServer(value)}%",
            ComparisonOperator.EndsWith => value => $"%{EscapeSpecialCharactersForSqlServer(value)}",
            ComparisonOperator.Contains => value => $"%{EscapeSpecialCharactersForSqlServer(value)}%",
            _ => value => value
        };
    }

    private static string EscapeSpecialCharactersForSqlServer(string input)
    {
        return input
            .Replace(QueryBuilderHelper.EscapeCharacter, QueryBuilderHelper.EscapeCharacter + QueryBuilderHelper.EscapeCharacter)
            .Replace("_", QueryBuilderHelper.EscapeCharacter + "_")
            .Replace("%", QueryBuilderHelper.EscapeCharacter + "%")
            .Replace("[", QueryBuilderHelper.EscapeCharacter + "[")
            .Replace("]", QueryBuilderHelper.EscapeCharacter + "]");
    }

    private dynamic? FormatColumnValue<T>(string field, string? value) where T : class
    {
        var typeCode = GetTypeCodeForProperty<T>(field);

        if (string.IsNullOrEmpty(value))
        {
            if (typeCode == TypeCode.String)
                return value == null ? null : string.Empty;
            return null;
        }

        return typeCode switch
        {
            TypeCode.String => GetColumnInfoOrThrow<T>(field, useTranslit: false).SkipCursorTransliteration ? value : Transliteration.CyrlToLatin(value),
            TypeCode.DateTime => DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date) ? (DateTime?)date : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as DateTime"),
            TypeCode.Int16 => short.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var shortValue) ? (short?)shortValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int16"),
            TypeCode.Int32 => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue) ? (int?)intValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int32"),
            TypeCode.Int64 => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue) ? (long?)longValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int64"),
            TypeCode.Double => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) && double.IsFinite(doubleValue) ? (double?)doubleValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Double"),
            TypeCode.Boolean => bool.TryParse(value, out var boolValue) ? (int?)(boolValue ? 1 : 0) : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Boolean"),
            TypeCode.Char => char.TryParse(value, out var charValue) ? Transliteration.ToBoldLatin(charValue.ToString()) : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Char"),
            TypeCode.Decimal => decimal.TryParse(value, CultureInfo.InvariantCulture, out var decimalValue) ? (decimal?)decimalValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Decimal"),
            _ => throw new Pagin8Exception(Pagin8StatusCode.Pagin8_UnsupportedComparison.Code, $"Cannot format values for TypeCode {typeCode}")
        };
    }

    private void EnsureMandatoryFieldsInSelectionList<T>(SelectToken token) where T : class
    {
        if (token.Fields.Any(x => x.Equals(QueryConstants.SelectAsterisk, StringComparison.CurrentCultureIgnoreCase))) return;

        var primaryKey = GetEntityKey<T>();

        if (!token.Fields.Any(x => x.Equals(primaryKey, StringComparison.CurrentCultureIgnoreCase)))
        {
            token.Fields.Add(primaryKey);
        }
    }

    private static bool IsText(TypeCode typeCode)
    {
        return typeCode switch
        {
            TypeCode.Char => true,
            TypeCode.String => true,
            _ => false
        };
    }

    private void AssertFieldsSortable<T>(IEnumerable<SortExpression> sortExpressions) where T : class
    {
        if (sortExpressions.Any(sortExpression => !metadata.IsFieldSortable<T>(sortExpression.Field)))
        {
            throw new Pagin8Exception(Pagin8StatusCode.Pagin8_ColumnNotSortable.Code);
        }
    }

    private static readonly HashSet<string> SqlServerReservedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ADD", "ALL", "ALTER", "AND", "ANY", "AS", "ASC", "AUTHORIZATION", "BACKUP", "BEGIN",
        "BETWEEN", "BREAK", "BROWSE", "BULK", "BY", "CASCADE", "CASE", "CHECK", "CHECKPOINT",
        "CLOSE", "CLUSTERED", "COALESCE", "COLLATE", "COLUMN", "COMMIT", "COMPUTE", "CONSTRAINT",
        "CONTAINS", "CONTAINSTABLE", "CONTINUE", "CONVERT", "CREATE", "CROSS", "CURRENT",
        "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURRENT_USER", "CURSOR", "DATABASE",
        "DBCC", "DEALLOCATE", "DECLARE", "DEFAULT", "DELETE", "DENY", "DESC", "DISK", "DISTINCT",
        "DISTRIBUTED", "DOUBLE", "DROP", "DUMP", "ELSE", "END", "ERRLVL", "ESCAPE", "EXCEPT",
        "EXEC", "EXECUTE", "EXISTS", "EXIT", "EXTERNAL", "FETCH", "FILE", "FILLFACTOR", "FOR",
        "FOREIGN", "FREETEXT", "FREETEXTTABLE", "FROM", "FULL", "FUNCTION", "GOTO", "GRANT",
        "GROUP", "HAVING", "HOLDLOCK", "IDENTITY", "IDENTITYCOL", "IDENTITY_INSERT", "IF", "IN",
        "INDEX", "INNER", "INSERT", "INTERSECT", "INTO", "IS", "JOIN", "KEY", "KILL", "LEFT",
        "LIKE", "LINENO", "LOAD", "MERGE", "NATIONAL", "NOCHECK", "NONCLUSTERED", "NOT", "NULL",
        "NULLIF", "OF", "OFF", "OFFSETS", "ON", "OPEN", "OPENDATASOURCE", "OPENQUERY",
        "OPENROWSET", "OPENXML", "OPTION", "OR", "ORDER", "OUTER", "OVER", "PERCENT", "PIVOT",
        "PLAN", "PRECISION", "PRIMARY", "PRINT", "PROC", "PROCEDURE", "PUBLIC", "RAISERROR",
        "READ", "READTEXT", "RECONFIGURE", "REFERENCES", "REPLICATION", "RESTORE", "RESTRICT",
        "RETURN", "REVERT", "REVOKE", "RIGHT", "ROLLBACK", "ROWCOUNT", "ROWGUIDCOL", "RULE",
        "SAVE", "SCHEMA", "SECURITYAUDIT", "SELECT", "SEMANTICKEYPHRASETABLE",
        "SEMANTICSIMILARITYDETAILSTABLE", "SEMANTICSIMILARITYTABLE", "SESSION_USER", "SET",
        "SETUSER", "SHUTDOWN", "SOME", "STATISTICS", "TABLE", "TABLESAMPLE", "TEXTSIZE", "THEN",
        "TO", "TOP", "TRAN", "TRANSACTION", "TRIGGER", "TRUNCATE", "TRY_CONVERT", "TSEQUAL",
        "UNION", "UNIQUE", "UNPIVOT", "UPDATE", "UPDATETEXT", "USE", "USER", "VALUES", "VARYING",
        "VIEW", "WAITFOR", "WHEN", "WHERE", "WHILE", "WITH", "WITHIN", "WRITETEXT"
    };

    private static string TryFormatColumnName(string columnName)
    {
        return SqlServerReservedWords.Contains(columnName) ? $"[{columnName.PascalToCamelCase()}]" : columnName.PascalToCamelCase();
    }

    private static Type GetArrayElementTypeOrThrow<T>(string fieldName, out Type propertyType)
    {
        var type = typeof(T);
        Type? elementType;

        if (type == typeof(string))
        {
            throw new Pagin8Exception(Pagin8StatusCode.Pagin8_PropertyTypeUnknown.Code);
        }

        if (type.IsArray)
        {
            elementType = type.GetElementType();
        }
        else if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
        {
            elementType = type.GetGenericArguments().FirstOrDefault();
        }
        else if (typeof(IEnumerable).IsAssignableFrom(type) && type != typeof(string))
        {
            elementType = type
                .GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                ?.GetGenericArguments().FirstOrDefault();
        }
        else
        {
            elementType = type;
        }

        if (elementType == null)
            throw new Pagin8Exception(Pagin8StatusCode.Pagin8_PropertyTypeUnknown.Code);

        var property = elementType.GetProperty(
            fieldName,
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase
        );

        if (property == null)
            throw new Pagin8Exception(Pagin8StatusCode.Pagin8_PropertyTypeUnknown.Code);

        propertyType = property.PropertyType;
        return elementType;
    }

    private static void ProcessSimpleTypeArray(ArrayOperationToken token, QueryBuilderResult result, Type valueType)
    {
        var elementType = GetElementTypeOrSelf(valueType);

        if (!token.Values.Any())
            return;

        var isDatabaseFieldArray = valueType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(valueType);
        var field = TryFormatColumnName(token.Field);

        // Values are sent as parameters; never concatenate them into the SQL text.
        // Comma-separated array columns are compared as text, so values are sent in their text form there.
        var converted = ArrayValueConverter.Convert(token.Values, elementType);
        var values = isDatabaseFieldArray ? converted.Select(v => ToArrayText(v, elementType)).ToList() : converted;
        var valueRows = ArrayValueConverter.JoinAsParameters(values, wrapInParentheses: true);
        var valueList = ArrayValueConverter.JoinAsParameters(values);

        FormattableString filterSql = token.Operator switch
        {
            ArrayOperator.Include when isDatabaseFieldArray =>
                $"(SELECT COUNT(*) FROM (VALUES {valueRows}) AS v(val) WHERE EXISTS(SELECT 1 FROM STRING_SPLIT(CAST({field:raw} AS NVARCHAR(MAX)), ',') WHERE value = CAST(v.val AS NVARCHAR(MAX)))) = (SELECT COUNT(*) FROM (VALUES {valueRows}) AS v(val))",
            ArrayOperator.Exclude when isDatabaseFieldArray =>
                $"NOT EXISTS(SELECT 1 FROM (VALUES {valueRows}) AS v(val) WHERE EXISTS(SELECT 1 FROM STRING_SPLIT(CAST({field:raw} AS NVARCHAR(MAX)), ',') WHERE value = CAST(v.val AS NVARCHAR(MAX))))",

            ArrayOperator.Include =>
                $"{field:raw} IN ({valueList})",
            ArrayOperator.Exclude =>
                $"{field:raw} NOT IN ({valueList})",

            _ => throw new NotSupportedException($"Unsupported array operator: {token.Operator}")
        };

        if (token.IsNegated)
            result.Builder += $" NOT ({filterSql})";
        else
            result.Builder += $" {filterSql}";
    }

    private static Type GetElementTypeOrSelf(Type type)
    {
        if (type == typeof(string)) return type;

        if (type.IsArray)
            return type.GetElementType()!;

        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type))
            return type.GetGenericArguments().First();

        return type;
    }

    // Text form used when comparing against values stored as text (comma-separated columns, JSON_VALUE)
    private static object ToArrayText(object value, Type type)
    {
        return value switch
        {
            DateTime dateTime when type.IsDateOnly() => dateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateTime dateTime => dateTime.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
            bool boolean => boolean ? "true" : "false",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value
        };
    }

    private static void ProcessComplexTypeArray(ArrayOperationToken token, QueryBuilderResult result, Type arrayType)
    {
        if (!token.Values.Any())
            return;

        ValidateJsonFieldName(token.JsonPath);
        ValidateJsonFieldName(token.Field);
        var col = token.JsonPath;
        var jsonField = token.Field;

        // JSON_VALUE returns text, so values are sent as text parameters
        var values = ArrayValueConverter.Convert(token.Values, arrayType).Select(v => ToArrayText(v, arrayType)).ToList();
        var valueRows = ArrayValueConverter.JoinAsParameters(values, wrapInParentheses: true);

        FormattableString filterSql = token.Operator switch
        {
            ArrayOperator.Include =>
                $"(SELECT COUNT(*) FROM (VALUES {valueRows}) AS v(val) WHERE EXISTS(SELECT 1 FROM OPENJSON({col:raw}) AS x WHERE JSON_VALUE(x.value, '$.{jsonField:raw}') = CAST(v.val AS NVARCHAR(MAX)))) = (SELECT COUNT(*) FROM (VALUES {valueRows}) AS v(val))",
            ArrayOperator.Exclude =>
                $"(NOT EXISTS(SELECT 1 FROM (VALUES {valueRows}) AS v(val) WHERE EXISTS(SELECT 1 FROM OPENJSON({col:raw}) AS x WHERE JSON_VALUE(x.value, '$.{jsonField:raw}') = CAST(v.val AS NVARCHAR(MAX)))) OR (SELECT COUNT(*) FROM OPENJSON({col:raw})) = 0)",
            _ => throw new NotSupportedException($"Unsupported array operator: {token.Operator}")
        };

        if (token.IsNegated)
        {
            result.Builder += $"NOT ({filterSql})";
        }
        else
        {
            result.Builder += $"{filterSql}";
        }
    }

    private static string GetJsonFieldType(TypeCode typeCode)
    {
        return typeCode switch
        {
            _ => ""
        };
    }

    private static readonly ConcurrentDictionary<(Type TokenType, Type EntityType), MethodInfo> _methodCache = new();

    private void DynamicVisit(Token token, QueryBuilderResult result, Type type)
    {
        var key = (token.GetType(), type);
        var genericMethod = _methodCache.GetOrAdd(key, k =>
        {
            var method = GetType().GetMethod("Visit", BindingFlags.Public | BindingFlags.Instance, null,
                [k.TokenType, typeof(QueryBuilderResult)], null)
                ?? throw new InvalidOperationException($"Visit method not found for {k.TokenType.Name}.");
            return method.MakeGenericMethod(k.EntityType);
        });

        object? invokeResult;
        try
        {
            invokeResult = genericMethod.Invoke(this, [token, result]);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            // Rethrow the visitor's own exception (e.g. Pagin8Exception) instead of the reflection wrapper
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
        if (invokeResult is not QueryBuilderResult)
        {
            throw new InvalidOperationException("The invoked Visit method returned null or an unexpected type.");
        }
    }

    private static void ValidateJsonFieldName(string fieldName)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
            throw new Pagin8Exception(Pagin8StatusCode.Pagin8_TokenFieldInvalid.Code, "JSON field name cannot be empty.");

        if (!char.IsLetter(fieldName[0]) && fieldName[0] != '_')
            throw new Pagin8Exception(Pagin8StatusCode.Pagin8_TokenFieldInvalid.Code, $"Invalid JSON field name: '{fieldName}'.");

        foreach (var c in fieldName)
        {
            if (!char.IsLetterOrDigit(c) && c != '_' && c != '.')
                throw new Pagin8Exception(Pagin8StatusCode.Pagin8_TokenFieldInvalid.Code, $"Invalid JSON field name: '{fieldName}'.");
        }
    }

    private static (ProcessingType, Type) DetermineProcessingType(Type type, string? jsonPath)
    {
        var isJson = !string.IsNullOrEmpty(jsonPath);
        var isJsonArray = isJson && typeof(IEnumerable).IsAssignableFrom(type) && type != typeof(string) && !typeof(IDictionary).IsAssignableFrom(type);
        var innerType = type;
        if (isJsonArray)
        {
            if (type.IsArray)
                innerType = type.GetElementType()!;
            else if (type.IsGenericType)
                innerType = type.GetGenericArguments()[0];
            else
                innerType = type.GetInterfaces()
                    .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    ?.GetGenericArguments()[0] ?? type;
        }

        return (isJsonArray ? ProcessingType.JsonArray : isJson ? ProcessingType.Json : ProcessingType.Regular, innerType);
    }

    #endregion
}
