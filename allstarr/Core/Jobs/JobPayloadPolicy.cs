using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace allstarr.Core.Jobs;

public sealed partial class JobPayloadPolicy
{
    private static readonly string[] SensitiveNameFragments =
    [
        "password",
        "passphrase",
        "credential",
        "secret",
        "token",
        "cookie",
        "authorization",
        "bearer",
        "apikey",
        "privatekey",
        "clientsecret",
        "sessionkey",
        "sessiontoken",
        "sessioncookie"
    ];

    // Short cookie names hide inside ordinary words ("earliest", "yearly", "Marley"), so they count only as a whole
    // word of the name ("deezerArl", "sp_dc").
    private static readonly string[] SensitiveNameWords = ["arl", "spdc"];

    private readonly DurableJobOptions _options;

    public JobPayloadPolicy(DurableJobOptions options)
    {
        _options = options;
    }

    public string SerializeAndValidate<T>(T payload)
    {
        var json = JsonSerializer.Serialize(payload);
        if (Encoding.UTF8.GetByteCount(json) > _options.MaxPayloadBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(payload),
                $"Job payload exceeds {_options.MaxPayloadBytes} bytes.");
        }

        using var document = JsonDocument.Parse(json);
        ValidateElement(document.RootElement, "$");
        return Canonicalize(document.RootElement);
    }

    private static void ValidateElement(JsonElement element, string path)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (IsSensitiveFieldName(property.Name))
                    {
                        throw new InvalidOperationException(
                            $"Job payload field '{path}.{property.Name}' may contain a secret; store a secret reference ID instead.");
                    }

                    ValidateElement(property.Value, $"{path}.{property.Name}");
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    ValidateElement(item, $"{path}[{index++}]");
                }

                break;
            case JsonValueKind.String:
                if (LooksLikeEmbeddedSecret(element.GetString()))
                {
                    throw new InvalidOperationException(
                        $"Job payload value at '{path}' may contain an embedded credential or secret-bearing URL; store a secret reference ID instead.");
                }

                break;
        }
    }

    private static bool IsSensitiveFieldName(string name)
    {
        var normalized = NormalizeName(name);
        if (normalized.Contains("reference", StringComparison.Ordinal) &&
            (normalized.EndsWith("id", StringComparison.Ordinal) ||
             normalized.EndsWith("key", StringComparison.Ordinal)))
        {
            return false;
        }

        if (SensitiveNameFragments.Any(fragment => normalized.Contains(fragment, StringComparison.Ordinal)))
        {
            return true;
        }

        var words = NameWordPattern().Matches(name).Select(match => match.Value.ToLowerInvariant()).ToArray();
        return words.Any(word => SensitiveNameWords.Contains(word, StringComparer.Ordinal)) ||
               words.Zip(words.Skip(1)).Any(pair => pair is ("sp", "dc"));
    }

    private static bool LooksLikeEmbeddedSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var decoded = value.Trim();
        try
        {
            decoded = Uri.UnescapeDataString(decoded);
        }
        catch (UriFormatException)
        {
            // Inspect the original text when malformed percent escapes prevent decoding.
        }

        if (HasBearerToken(decoded) || LabeledSecretPattern().IsMatch(decoded) || UrlUserInfoPattern().IsMatch(decoded))
        {
            return true;
        }

        return Uri.TryCreate(decoded, UriKind.Absolute, out var uri) &&
               !string.IsNullOrEmpty(uri.UserInfo);
    }

    // Song titles and file names use "bearer" as an ordinary word ("47 - Bearer of the curse.flac", "Ring Bearer
    // Waltz.flac"), so only a token-shaped value after it counts. A value that is nothing but "Bearer <token>" is an
    // Authorization header, where a word of 8 or more characters with digits or token punctuation counts. Inside
    // longer text the token must look generated: a run of 20 or more characters including a digit between dots and
    // slashes, as in an opaque token or each part of a JWT. Words joined by dots, folder separators, hyphens or
    // underscores are not one ("Bearer Vol.2.Live", "/music/Ring Bearer Greatest-Hits_Collection_2004/01.flac"). A
    // sentence's closing period and a file extension are not part of a token.
    private static bool HasBearerToken(string value)
    {
        var header = BearerHeaderPattern().IsMatch(value);
        return BearerValuePattern().Matches(value).Any(match =>
        {
            var token = FileExtensionPattern().Replace(match.Groups["token"].Value.TrimEnd('.'), "");
            return header
                ? token.Length >= 20 || token.Length >= 8 && token.Any(c => !char.IsLetter(c))
                : token.Split('.', '/').Any(part => part.Length >= 20 && part.Any(char.IsAsciiDigit) && !JoinedWordsPattern().IsMatch(part));
        });
    }

    private static string NormalizeName(string value) => new(
        value.Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .ToArray());

    private static string Canonicalize(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonical(element, writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteCanonical(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject()
                             .OrderBy(item => item.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(property.Value, writer);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(item, writer);
                }

                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    // A "key=value" pair as web addresses, cookies and connection strings write it. The key is made of name
    // characters only, so a web address whose path holds a title word ("/album/secret-garden/1?i=2") is not a key,
    // and nothing separates it from the "=", so a title such as "Secret = Love" is not one either. Short cookie
    // names count only as the whole key or its last part, since "arl" also sits inside names such as "Marley".
    [GeneratedRegex(
        @"(?i)(?:^|[?&#;,\s])(?:[a-z0-9_.-]*(?:password|passphrase|credential|secret|token|cookie|authorization|api[_-]?key|private[_-]?key|session[_-]?(?:key|token|cookie))[a-z0-9_.-]*|(?:[a-z0-9_.-]*[_.-])?(?:arl|sp_?dc))=[^\s,;&]+",
        RegexOptions.CultureInvariant)]
    private static partial Regex LabeledSecretPattern();

    // The token is read in a lookahead, so "… Bearer Bearer <token>" still reaches the token after the second word.
    [GeneratedRegex(@"(?i)\bbearer\s+(?=(?<token>[A-Za-z0-9._~+/=-]+))", RegexOptions.CultureInvariant)]
    private static partial Regex BearerValuePattern();

    [GeneratedRegex(@"(?i)^\s*(?:authorization\s*:\s*)?bearer\s+\S+\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex BearerHeaderPattern();

    // Written as people write words and years. Generated text mixes cases and digits inside its pieces.
    [GeneratedRegex(@"^(?:[A-Z]?[a-z]+|[A-Z]+|[0-9]{1,8})(?:[-_]+(?:[A-Z]?[a-z]+|[A-Z]+|[0-9]{1,8}))+$", RegexOptions.CultureInvariant)]
    private static partial Regex JoinedWordsPattern();

    [GeneratedRegex(@"(?i)\.(?:flac|mp3|m4a|mp4|aac|alac|ogg|opus|wav|aiff?|wma|lrc|txt|jpe?g|png|webp)$", RegexOptions.CultureInvariant)]
    private static partial Regex FileExtensionPattern();
    // A web address with a user name or password before its host, anywhere in the text.
    [GeneratedRegex(@"(?i)\b[a-z][a-z0-9+.-]*://[^\s/?#@]+@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlUserInfoPattern();

    [GeneratedRegex(@"\p{Lu}+(?!\p{Ll})|\p{Lu}?\p{Ll}+|\p{N}+", RegexOptions.CultureInvariant)]
    private static partial Regex NameWordPattern();
}
