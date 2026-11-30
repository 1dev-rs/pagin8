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
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using QueryBuilder = InterpolatedSql.Dapper.SqlBuilders.QueryBuilder;

namespace _1Dev.Pagin8.Internal.Visitors;
public class NpgsqlTokenVisitor(IPagin8MetadataProvider metadata, IDateProcessor dateProcessor) : ISqlTokenVisitor
{
    /// <summary>
    /// The visitor that nested tokens (group members, paging parts) are sent to. A dialect that
    /// delegates to this visitor sets itself here, so its own rules also apply inside and=/or=.
    /// </summary>
    internal ISqlTokenVisitor? ChildVisitor { get; set; }

    #region Public methods

    public QueryBuilderResult Visit<T>(ComparisonToken token, QueryBuilderResult result) where T : class
    {
        var (procType, innerType) = DetermineProcessingType(typeof(T), token.JsonPath);

        // [CompareTime]: the value's interval, compared with the column itself (TimeInterval).
        if (procType == ProcessingType.Regular && GetColumnInfo(innerType, token.Field) is { CompareTime: true } timeColumn)
        {
            ComparisonValidator.EnsureTypeCodeOperatorValid(TypeCode.DateTime, token.Operator);
            result.Builder += TimeInterval.BuildSql(TryFormatColumnName(timeColumn.Name), token);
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
        token.Sort?.Accept<T>(ChildVisitor ?? this, result);
        token.Limit?.Accept<T>(ChildVisitor ?? this, result);
        token.Count?.Accept<T>(ChildVisitor ?? this, result);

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
            $"{leftHandSide:raw} {token.GetSqlOperator():raw} {startDate:yyyy-MM-dd HH: mm: ss.fffffff} AND {endDate:yyyy-MM-dd HH: mm: ss.fffffff}";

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

        result.Builder += $"LIMIT {token.Value}";
        return result;
    }

    #endregion

    #region Private methods

    private static FormattableString BuildQuery(string column, TypeCode typeCode, ComparisonToken token, bool isText, DbComparison comparison)
    {
        if (typeCode == TypeCode.DateTime)
            return $"DATE({column:raw}) {token.GetSqlOperator(isText):raw} DATE({comparison.Value})";

        var effectiveColumn = SqlOperatorConstants.ShouldLowerTextColumn(token.Operator, isText) ? $"lower({column})" : column;

        return (FormattableString)$"{effectiveColumn:raw} {token.GetSqlOperator(isText):raw} {comparison.Value} {TryEscapeSpecialChars(token.Operator):raw}";
    }

    private void BuildSortConditions<T>(QueryBuilder builder, IReadOnlyList<SortExpression> sortExpressions) where T : class
    {
        // Parameter reuse should be configured at QueryBuilder creation, not via global state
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
                    // ORDER BY sorts NULL as COALESCE(col, min), so a NULL cursor ($null) is min: equal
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
                            builder += $" (({formattedName:raw} IS NULL AND {coalesce} {@operator:raw} {formattedValue}) OR ({formattedName:raw} IS NOT NULL AND {formattedName:raw} {@operator:raw} {formattedValue}))";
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
        for (var index = 0; index < token.SortExpressions.Count; index++)
        {
            var expression = token.SortExpressions[index];

            if (index > 0 && added) builder += $",";

            var columnInfo = GetColumnInfo<T>(expression.Field, useTranslit: false);

            var typeCode = GetTypeCodeForProperty<T>(columnInfo.Name);

            var formattedName = TryFormatColumnName(columnInfo.Name);

            if (columnInfo.IsNullAllowed)
            {
                var coalesce = GetCoalesceMinValue(typeCode);
                var nullPosition = expression.SortOrder == SortOrder.Ascending ? "NULLS FIRST" : "NULLS LAST";
                builder += $"COALESCE({formattedName:raw}, {coalesce}) {expression.SortOrder.GetQueryFromSortOrder().ToUpper():raw} {nullPosition:raw}";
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
        return procType switch
        {
            ProcessingType.JsonArray => $"(x.val ->> '{column}'){GetJsonFieldType(typeCode)}",
            ProcessingType.Json => $"({jsonPath} ->> '{column}'){GetJsonFieldType(typeCode)}",
            _ => column
        };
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
        FormattableString query = $"{leftHandSide:raw} IS {negation:raw} {value:raw}";
        result.Builder += query;
    }

    private void HandleJsonArrayFilter(NestedFilterToken token, QueryBuilderResult result, ColumnInfo columnInfo)
    {
        if (token.Tokens.All(t => t is ArrayOperationToken))
        {
            result.Builder += $"(";
            AppendChildTokens(token, result, columnInfo.Type);
            result.Builder += $")";
            return;
        }

        result.Builder += $"EXISTS (";
        ValidateJsonFieldName(token.Field);
        var formattedArrayQuery = FormattableStringFactory.Create(BaseJsonArrayQuery.ToString().Replace("/**field**/", token.Field));
        var innerBuilder = new QueryBuilder(result.Builder.DbConnection, formattedArrayQuery);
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

    private static FormattableString BaseJsonArrayQuery => @$"
            SELECT 1
            FROM (
                SELECT jsonb_array_elements(/**field**/) AS val
                UNION ALL
                SELECT NULL as val
                WHERE jsonb_array_length(/**field**/) = 0
            ) AS x
            WHERE 1=1
            /**filters**/ ";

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
                return DateTime.MinValue;
            case TypeCode.Boolean:
                return false;
            default:
                throw new Pagin8Exception(Pagin8StatusCode.Pagin8_ColumnNotSortable.Code, $"Sorting nullable columns is not supported for type code: {typeCode}");
        }
    }

    private static FormattableString GenerateInQuery(string column, bool isText, InToken token, DbComparison comparison)
    {
        var @operator = token.GetSqlOperator(isText);
        // For the ANY operator optimization, get the base operator WITHOUT negation applied
        // Negation is handled by wrapping with NOT(...) at the end
        var comparisonOperator = SqlOperatorProcessor.GetSqlOperator(token.Comparison, isText, isNegated: false);

        // For non-text types, use standard IN operator (already efficient)
        if (!isText)
            return $"{column:raw} {@operator:raw} ({comparison.Value:raw})";

        // Mirrors BuildQuery: once CaseSensitiveComparisonSqlMap swaps Equals/In from ILIKE to
        // "=" under the index-friendly flag, the column side must be lower()-wrapped too or the
        // comparison silently stops matching (values are already lower-cased upstream).
        if (SqlOperatorConstants.ShouldLowerTextColumn(token.Comparison, isText))
            column = $"lower({column})";

        // Handle special case operators that have custom format strings
        if (token.Comparison is ComparisonOperator.Equals or ComparisonOperator.In && @operator.Contains("{0}"))
        {
            string formatted;

            if (token.IsNegated)
            {
                formatted = @operator.Contains("{1}")
                    ? string.Format(@operator, column, comparison.Value) 
                    : string.Format(@operator, column);                    

                return FormattableStringFactory.Create($"{formatted}");
            }

            formatted = string.Format(@operator, comparison.Value);
            return FormattableStringFactory.Create($"{column} {formatted}");
        }

        // Extract individual values from the pre-formatted comparison.Value
        var raw = (string)comparison.Value;
        var values = raw
            .Trim('(', ')')
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => v.Trim('\'', ' '))
            .ToList();

        if (values.Count == 0)
        {
            return token.IsNegated ? (FormattableString)$"TRUE" : (FormattableString)$"FALSE";
        }

        // OPTIMIZATION: Use PostgreSQL's ANY operator with array for better performance
        // Instead of: (col ILIKE val1 OR col ILIKE val2 OR col ILIKE val3)
        // Use: col ILIKE ANY(ARRAY[val1, val2, val3])
        
        // Determine the operator for ANY clause
        var anyOperator = comparisonOperator.ToUpper() switch
        {
            "ILIKE" => "ILIKE",
            "LIKE" => "LIKE", 
            "=" => "=",
            "<>" => "<>",
            _ => comparisonOperator
        };

        // Build ARRAY[val1, val2, val3] with proper parameterization
        FormattableString arrayElements;
        if (values.Count == 1)
        {
            arrayElements = $"{values[0]}";
        }
        else
        {
            arrayElements = $"{values[0]}";
            for (var i = 1; i < values.Count; i++)
            {
                arrayElements = $"{arrayElements}, {values[i]}";
            }
        }

        // Construct the final query using ANY
        if (token.IsNegated)
        {
            // For negation: NOT (column ILIKE ANY(ARRAY[...]))
            // Or equivalently: column NOT ILIKE ALL(ARRAY[...])
            return $"NOT ({column:raw} {anyOperator:raw} ANY(ARRAY[{arrayElements}]))";
        }
        else
        {
            // Standard: column ILIKE ANY(ARRAY[...])
            return $"{column:raw} {anyOperator:raw} ANY(ARRAY[{arrayElements}])";
        }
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

    internal static void TryHandleNullColumns(string column, INegationAware token, ref FormattableString query)
    {
        if (!token.IsNegated) return;

        query = $"(({query}) OR {column:raw} IS NULL)";
    }

    private void ProcessChildToken<T>(Token token, QueryBuilderResult result) where T : class => token.Accept<T>(ChildVisitor ?? this, result);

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
            TypeCode.String => QueryBuilderHelper.MapComparisonToNpgsqlString(comparison, value, isTranslit, isSort),
            TypeCode.DateTime => DateParser.TryParseExactLocalDate(value, out var date)? date : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Invalid date format '{value}'. Expected yyyy-MM-dd or ISO-8601."),
            TypeCode.Int16 => short.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var shortValue) ? shortValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int16"),
            TypeCode.Int32 => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue) ? intValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int32"),
            TypeCode.Int64 => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue) ? longValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Int64"),
            TypeCode.Double => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue) && double.IsFinite(doubleValue) ? doubleValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Double"),
            TypeCode.Boolean => bool.TryParse(value, out var boolValue) ? boolValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Boolean"),
            TypeCode.Char => char.TryParse(value, out var charValue) ? Transliteration.ToLowerBoldLatin(charValue.ToString()) : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Char"),
            TypeCode.Decimal => decimal.TryParse(value, CultureInfo.InvariantCulture, out var decimalValue) ? decimalValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Decimal"),
            _ => throw new Pagin8Exception(Pagin8StatusCode.Pagin8_UnsupportedComparison.Code, $"Cannot format values for TypeCode {typeCode}")
        };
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
            TypeCode.Boolean => bool.TryParse(value, out var boolValue) ? (bool?)boolValue : throw new Pagin8Exception(Pagin8StatusCode.Pagin8_InvalidComparison.Code, $"Cannot format value {value} as Boolean"),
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

    private static readonly HashSet<string> PostgresReservedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ALL", "ANALYSE", "ANALYZE", "AND", "ANY", "ARRAY", "AS", "ASC", "ASYMMETRIC", "BOTH",
        "CASE", "CAST", "CHECK", "COLLATE", "COLUMN", "CONSTRAINT", "CREATE", "CURRENT_CATALOG",
        "CURRENT_DATE", "CURRENT_ROLE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURRENT_USER",
        "DEFAULT", "DEFERRABLE", "DESC", "DISTINCT", "DO", "ELSE", "END", "EXCEPT", "FALSE",
        "FETCH", "FOR", "FOREIGN", "FROM", "GRANT", "GROUP", "HAVING", "IN", "INITIALLY",
        "INTERSECT", "INTO", "LEADING", "LIMIT", "LOCALTIME", "LOCALTIMESTAMP", "NEW", "NOT",
        "NULL", "OFFSET", "OLD", "ON", "ONLY", "OR", "ORDER", "PLACING", "PRIMARY", "REFERENCES",
        "RETURNING", "SELECT", "SESSION_USER", "SOME", "SYMMETRIC", "TABLE", "THEN", "TO",
        "TRAILING", "TRUE", "UNION", "UNIQUE", "USER", "USING", "VARIADIC", "WHEN", "WHERE",
        "WINDOW", "WITH"
    };

    internal static string TryFormatColumnName(string columnName)
    {
        return PostgresReservedWords.Contains(columnName) ? $"\"{columnName.PascalToCamelCase()}\"" : columnName.PascalToCamelCase();
    }

    private static Type GetArrayElementTypeOrThrow<T>(string fieldName, out Type propertyType)
    {
        var type = typeof(T);
        Type? elementType;

        if (type == typeof(string)) // Special case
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
        var arrayTypeSpecifier = GetPostgresArrayType(elementType);

        if (!token.Values.Any())
            return;

        // Values are sent as parameters; never concatenate them into the SQL text
        var values = ArrayValueConverter.JoinAsParameters(ArrayValueConverter.Convert(token.Values, elementType));
        var field = TryFormatColumnName(token.Field);

        var isDatabaseFieldArray = valueType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(valueType);

        FormattableString filterSql = token.Operator switch
        {
            ArrayOperator.Include when isDatabaseFieldArray =>
                $"{field:raw}{arrayTypeSpecifier:raw} @> ARRAY[{values}]{arrayTypeSpecifier:raw}",
            ArrayOperator.Exclude when isDatabaseFieldArray =>
                $"NOT ({field:raw}{arrayTypeSpecifier:raw} && ARRAY[{values}]{arrayTypeSpecifier:raw})",

            ArrayOperator.Include =>
                $"{field:raw} = ANY(ARRAY[{values}]{arrayTypeSpecifier:raw})",
            ArrayOperator.Exclude =>
                $"{field:raw} != ALL(ARRAY[{values}]{arrayTypeSpecifier:raw})",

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

    private static void ProcessComplexTypeArray(ArrayOperationToken token, QueryBuilderResult result, Type arrayType)
    {
        if (!token.Values.Any())
            return;

        ValidateJsonFieldName(token.JsonPath);
        var col = token.JsonPath;

        switch (token.Operator)
        {
            case ArrayOperator.Include:
            {
                var jsonLiteral = BuildJsonbArrayLiteral(token.Values, token.Field, arrayType);
                if (token.IsNegated)
                    result.Builder += $"(NOT ({col:raw} @> {jsonLiteral}::jsonb) OR {col:raw} IS NULL)";
                else
                    result.Builder += $"{col:raw} @> {jsonLiteral}::jsonb";
                break;
            }
            case ArrayOperator.Exclude:
            {
                if (token.IsNegated)
                    result.Builder += $"NOT (";

                result.Builder += $"(";
                var first = true;
                foreach (var v in token.Values)
                {
                    if (!first) result.Builder += $" AND ";
                    first = false;
                    var singleLiteral = BuildJsonbArrayLiteral([v], token.Field, arrayType);
                    result.Builder += $"NOT ({col:raw} @> {singleLiteral}::jsonb)";
                }
                result.Builder += $" OR {col:raw} IS NULL)";

                if (token.IsNegated)
                    result.Builder += $")";
                break;
            }
            default:
                throw new NotSupportedException($"Unsupported array operator: {token.Operator}");
        }
    }

    private static string BuildJsonbArrayLiteral(IEnumerable<object> values, string field, Type arrayType)
    {
        // Field and values are JSON-encoded so user input cannot change the JSON structure
        var elements = values.Select(v =>
            "{" + JsonSerializer.Serialize(field) + ": " + FormatJsonbScalar(v, arrayType) + "}");
        return "[" + string.Join(", ", elements) + "]";
    }

    private static string FormatJsonbScalar(object value, Type type)
    {
        var converted = ArrayValueConverter.Convert(value, type);
        return converted switch
        {
            DateTime dateTime when type.IsDateOnly() => JsonSerializer.Serialize(dateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            _ => JsonSerializer.Serialize(converted)
        };
    }

    private static string GetJsonFieldType(TypeCode typeCode)
    {
        return typeCode switch
        {
            TypeCode.Boolean => "::boolean",
            TypeCode.Byte or TypeCode.SByte or TypeCode.UInt16 or TypeCode.Int16 or TypeCode.Int32 => "::int",
            TypeCode.Int64 or TypeCode.UInt32 => "::bigint",
            TypeCode.UInt64 or TypeCode.Decimal => "::numeric",
            TypeCode.Double or TypeCode.Single => "::double precision",
            TypeCode.DateTime => "::timestamp",
            _ => "::text"
        };
    }

    private static string GetPostgresArrayType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        return type switch
        {
            _ when type == typeof(int) => "::int[]",
            _ when type == typeof(long) => "::bigint[]",
            _ when type == typeof(short) => "::smallint[]",
            _ when type == typeof(string) => "::text[]",
            _ when type == typeof(decimal) => "::numeric[]",
            _ when type == typeof(double) => "::float8[]",
            _ when type == typeof(float) => "::float4[]",
            _ when type == typeof(bool) => "::boolean[]",
            _ when type == typeof(Guid) => "::uuid[]",
            _ when type == typeof(DateTime) => "::timestamp[]",
            _ when type == typeof(DateOnly) => "::date[]",
            _ => throw new Pagin8Exception(Pagin8StatusCode.Pagin8_PropertyTypeUnknown.Code, $"Array operations are not supported for type {type.Name}.")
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

public enum ProcessingType
{
    Regular,
    Json,
    JsonArray
}