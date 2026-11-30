using System.Collections;
using System.Reflection;
using _1Dev.Pagin8.Internal.Configuration;
using _1Dev.Pagin8.Internal.Helpers;
using _1Dev.Pagin8.Internal.Tokenizer.Tokens;
using _1Dev.Pagin8.Internal.Validators.Contracts;
using Microsoft.Extensions.Logging;

namespace _1Dev.Pagin8.Internal.Validators;

public class TokenContextValidator(IPagin8MetadataProvider metadataProvider, ServiceConfiguration config, ILogger<TokenContextValidator> logger) : IContextValidator
{
    public bool ValidateFilterableTokenFields<T>(List<Token> tokens) where T : class
    {
        return tokens.All(IsValidToken<T>);
    }

    private bool IsValidToken<T>(Token token) where T : class
    {
        return token switch
        {
            ComparisonToken comparisonToken => ValidateAndLog<T>(CanBeFiltered<T>(comparisonToken.Field), comparisonToken.Field),
            GroupToken groupToken => ValidateAndLog<T>(ValidateFilterableTokenFields<T>(groupToken.Tokens), null),
            DateRangeToken dateRangeToken => ValidateAndLog<T>(CanBeFiltered<T>(dateRangeToken.Field), dateRangeToken.Field),
            InToken inToken => ValidateAndLog<T>(CanBeFiltered<T>(inToken.Field), inToken.Field),
            IsToken isToken => ValidateAndLog<T>(CanBeFiltered<T>(isToken.Field), isToken.Field),
            ArrayOperationToken arrayOperationToken => ValidateAndLog<T>(CanBeFiltered<T>(arrayOperationToken.Field), arrayOperationToken.Field),
            NestedFilterToken nestedFilterToken => ValidateAndLog<T>(CanBeFiltered<T>(nestedFilterToken.Field), nestedFilterToken.Field)
                                                   && ValidateNestedTokens<T>(nestedFilterToken),
            PagingToken { Sort: { } sort } => sort.SortExpressions.All(x => ValidateAndLog<T>(CanBeSorted<T>(x.Field), x.Field)),
            SelectToken selectToken => ValidateOrSanitizeSelectFields<T>(selectToken),
            _ => true
        };
    }

    // Inner fields of field.with=(...) belong to the nested type, so they are validated against it rather than T
    private bool ValidateNestedTokens<T>(NestedFilterToken token) where T : class
    {
        var nestedType = GetNestedType(metadataProvider.GetColumnInfo<T>(token.Field).Type);

        // Untyped JSON (string/JsonDocument/...) has no metadata to validate against
        if (!nestedType.IsClass || nestedType == typeof(string)) return true;

        var validate = ValidateNestedMethod.MakeGenericMethod(nestedType);
        return (bool)validate.Invoke(this, [token.Tokens])!;
    }

    private static readonly MethodInfo ValidateNestedMethod =
        typeof(TokenContextValidator).GetMethod(nameof(ValidateFilterableTokenFields))!;

    private static Type GetNestedType(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;

        if (type == typeof(string)) return type;
        if (type.IsArray) return type.GetElementType()!;
        if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type)) return type.GetGenericArguments()[0];

        return type;
    }

    private bool ValidateOrSanitizeSelectFields<T>(SelectToken selectToken) where T : class
    {
        if (!config.IgnoreUnknownSelectFields)
        {
            return selectToken.Fields.All(field => ValidateAndLog<T>(CanBeSelected<T>(field), field));
        }

        var invalidFields = selectToken.Fields.Where(field => !CanBeSelected<T>(field)).ToList();
        foreach (var field in invalidFields)
        {
            logger.LogWarning("Ignoring unknown select field '{Field}' for type '{Type}'", field, typeof(T).Name);
            selectToken.Fields.Remove(field);
        }

        return true;
    }

    private bool ValidateAndLog<T>(bool isValid, string? field)
    {
        if (!isValid && field != null)
        {
            logger.LogError($"Cannot perform operation on field '{field}' for type '{typeof(T).Name}'");
        }
        return isValid;
    }

    private bool CanBeFiltered<T>(string field) where T : class
    {
        var allowed = metadataProvider.IsFieldFilterable<T>(field);
        if (allowed) WarnIfJsonIgnored<T>(field, "filter");
        return allowed;
    }

    private bool CanBeSorted<T>(string field) where T : class
    {
        if (field.Equals(QueryConstants.KeyPlaceholder, StringComparison.OrdinalIgnoreCase))
            return true;

        var allowed = metadataProvider.IsFieldSortable<T>(field);
        if (allowed) WarnIfJsonIgnored<T>(field, "sort");
        return allowed;
    }

    private void WarnIfJsonIgnored<T>(string field, string operation) where T : class
    {
        var prop = typeof(T).GetProperty(field, BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance);
        if (prop is null) return;

        var hasJsonIgnore = prop.GetCustomAttributes(inherit: true)
            .Any(a => a.GetType().Name == "JsonIgnoreAttribute");
        if (hasJsonIgnore)
        {
            logger.LogWarning(
                "Query performed {Operation} on [JsonIgnore] property '{Field}' of type '{Type}'. Add [NonFilterable] and [NonSortable] if this property should not be queryable.",
                operation, field, typeof(T).Name);
        }
    }

    private bool CanBeSelected<T>(string field) where T : class => metadataProvider.IsFieldInMeta<T>(field) || field.Equals(QueryConstants.SelectAsterisk);
}