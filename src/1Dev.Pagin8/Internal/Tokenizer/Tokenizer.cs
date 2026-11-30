using _1Dev.Pagin8.Internal.Helpers;
using _1Dev.Pagin8.Internal.Tokenizer.Contracts;
using _1Dev.Pagin8.Internal.Tokenizer.Strategy;
using _1Dev.Pagin8.Internal.Tokenizer.Tokens;

namespace _1Dev.Pagin8.Internal.Tokenizer;

public class Tokenizer : ITokenizer
{
    public List<Token> Tokenize(string query, int nestingLevel = 1)
    {
        if (string.IsNullOrEmpty(query)) return [];

        var delimiters = TokenHelper.TakeDelimiter(nestingLevel);
        string[] queryParts;

        if (nestingLevel == 1)
        {
            query = TokenHelper.StripQueryPrefix(query);
            // At level 1, raw '&' is always a top-level separator (literal '&' arrives encoded as %26;
            // nested structures use ','), so plain splitting preserves literal '(' in values like `name=cs.(abc`
            // without swallowing subsequent parameters like `&paging=(limit.10)`.
            queryParts = query.Split(delimiters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(TokenHelper.DecodePart)
                .ToArray();
        }
        else
        {
            queryParts = TokenHelper.SplitAtDelimiters(query, delimiters)
                .Where(x => !string.IsNullOrEmpty(x))
                .ToArray();
        }

        return TokenizeQueryParts(nestingLevel, queryParts);
    }

    public List<Token> Tokenize(string query, string jsonPath, int nestingLevel = 1)
    {
        if (string.IsNullOrEmpty(query)) return [];

        var delimiters = TokenHelper.TakeDelimiter(nestingLevel);
        IEnumerable<string> queryParts;

        if (nestingLevel == 1)
        {
            query = TokenHelper.StripQueryPrefix(query);
            // At level 1, raw '&' is always a top-level separator (literal '&' arrives encoded as %26;
            // nested structures use ','), so plain splitting preserves literal '(' in values like `name=cs.(abc`
            // without swallowing subsequent parameters like `&paging=(limit.10)`.
            queryParts = query.Split(delimiters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(TokenHelper.DecodePart)
                .ToArray();
        }
        else
        {
            queryParts = TokenHelper.SplitAtDelimiters(query, delimiters)
                .Where(x => !string.IsNullOrEmpty(x))
                .ToArray();
        }

        return TokenizeJsonQueryParts(nestingLevel, jsonPath, queryParts);
    }

    public string RevertToQueryString(IEnumerable<Token> tokens)
    {
        var tokenList = tokens as List<Token> ?? tokens.ToList();
        var queryStrings = tokenList.Select(x => x.RevertToQueryString());
        var queryString = string.Join('&', queryStrings);
        return queryString;
    }

    private List<Token> TokenizeQueryParts(int nestingLevel, IEnumerable<string> queryParts)
    {
        var tokens = new List<Token>();
        foreach (var queryPart in queryParts)
        {
            tokens.AddRange(GetTokenizationStrategy(queryPart).Tokenize(queryPart, nestingLevel));
        }

        return tokens;
    }

    private List<Token> TokenizeJsonQueryParts(int nestingLevel, string jsonPath, IEnumerable<string> queryParts)
    {
        var tokens = new List<Token>();
        foreach (var queryPart in queryParts)
        {
            tokens.AddRange(GetTokenizationStrategy(queryPart).Tokenize(queryPart, jsonPath, nestingLevel));
        }

        return tokens;
    }

    private ITokenizationStrategy GetTokenizationStrategy(string part)
    {
        var factory = TokenizationStrategyFactory.GetFactory(part);

        return factory.CreateTokenizationStrategy(this, part);
    }
}