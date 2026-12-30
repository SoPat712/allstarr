using System.Text;

namespace allstarr.Core.Enrichment;

public enum PromotionNamingTokenKind
{
    Field,
    Literal
}

public sealed record PromotionNamingToken(PromotionNamingTokenKind Kind, string Value);

public static class PromotionNamingTokens
{
    /// <summary>Returns false when a script needs functions or contains invalid syntax.</summary>
    public static bool TryParse(string script, out IReadOnlyList<PromotionNamingToken> tokens)
    {
        tokens = [];
        if (PromotionNaming.Validate(script).Count > 0) return false;
        var parsed = new List<PromotionNamingToken>();
        var literal = new StringBuilder();
        void FlushLiteral()
        {
            if (literal.Length == 0) return;
            parsed.Add(new(PromotionNamingTokenKind.Literal, literal.ToString()));
            literal.Clear();
        }
        for (var position = 0; position < script.Length; position++)
        {
            var character = script[position];
            if (character == '\\') literal.Append(script[++position]);
            else if (character == '$') return false;
            else if (character == '%')
            {
                FlushLiteral();
                var end = script.IndexOf('%', position + 1);
                parsed.Add(new(PromotionNamingTokenKind.Field, script[(position + 1)..end]));
                position = end;
            }
            else literal.Append(character);
        }
        FlushLiteral();
        tokens = parsed;
        return true;
    }
}
