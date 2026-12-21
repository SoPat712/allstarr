using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using allstarr.Core.Health;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Operations;

public sealed record SupportBundlePart(string Name, string Description, long Bytes);
public sealed record SupportBundlePreview(DateTimeOffset CreatedAt, IReadOnlyList<SupportBundlePart> Parts, long TotalBytes);

/// <summary>
/// Builds the archive an operator attaches to a bug report. Every part is projected from an allowlist and then passed
/// through <see cref="SupportBundleRedaction"/>, so a value that slips through a projection still loses its secrets.
/// </summary>
public sealed class SupportBundleService(
    IDbContextFactory<AllstarrDbContext> factory,
    IDurableRuntimeSettings settings,
    ProviderRuntimeHealth health,
    RecentLogLines logs,
    IPlatformClock clock,
    PlatformReadinessService? readiness = null)
{
    public const int LogLineLimit = 500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly (string Name, string Description)[] Catalog =
    [
        ("version.json", "Allstarr version, build and runtime"),
        ("settings.json", "Deployment settings with every secret, address and identifier removed"),
        ("health.json", "Readiness, service health and open alerts"),
        ("errors.json", "Recent warnings and errors grouped by message, with counts"),
        ("jobs.json", "Background jobs that failed in the last seven days"),
        ("log.jsonl", $"The last {LogLineLimit} log lines, redacted")
    ];

    public static bool IsPart(string name) => Catalog.Any(item => item.Name == name);

    public async Task<SupportBundlePreview> PreviewAsync(CancellationToken token)
    {
        var parts = await BuildAsync(token);
        var listed = Catalog.Select(item => new SupportBundlePart(item.Name, item.Description, parts[item.Name].Length)).ToArray();
        return new(clock.UtcNow, listed, listed.Sum(item => item.Bytes));
    }

    public async Task<string> ReadPartAsync(string name, CancellationToken token)
    {
        if (!IsPart(name)) throw new ArgumentException("Unknown support bundle part.", nameof(name));
        return Encoding.UTF8.GetString((await BuildAsync(token))[name]);
    }

    public async Task<byte[]> ArchiveAsync(CancellationToken token)
    {
        var parts = await BuildAsync(token);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, _) in Catalog)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = clock.UtcNow;
                await using var stream = entry.Open();
                await stream.WriteAsync(parts[name], token);
            }
        }
        return buffer.ToArray();
    }

    internal async Task<IReadOnlyDictionary<string, byte[]>> BuildAsync(CancellationToken token)
    {
        var now = clock.UtcNow;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var parts = new Dictionary<string, object>
        {
            ["version.json"] = new
            {
                version = AppVersion.Version,
                build = AppVersion.Build,
                createdAt = now,
                runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                container = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true",
                uptimeMinutes = (long)(DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMinutes
            },
            ["settings.json"] = await SettingsAsync(token),
            ["health.json"] = await HealthAsync(token),
            ["errors.json"] = Errors(),
            ["jobs.json"] = await JobsAsync(now, token)
        };
        var result = parts.ToDictionary(item => item.Key,
            item => Encoding.UTF8.GetBytes(SupportBundleRedaction.ScrubJson(JsonSerializer.SerializeToNode(item.Value, Json))!.ToJsonString(Json)));
        var line = new JsonSerializerOptions(Json) { WriteIndented = false };
        var lines = logs.Lines(LogLineLimit).Select(item =>
        {
            try { return SupportBundleRedaction.ScrubJson(JsonNode.Parse(item.Line))?.ToJsonString(line) ?? ""; }
            catch (JsonException) { return SupportBundleRedaction.Scrub(item.Line); }
        });
        result["log.jsonl"] = Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n");
        return result;
    }

    private async Task<object> SettingsAsync(CancellationToken token)
    {
        var definitions = RuntimeSettingCatalog.Definitions.Values.OrderBy(item => item.Key, StringComparer.Ordinal).ToArray();
        IReadOnlyDictionary<string, EffectiveRuntimeSetting>? values = null;
        try { values = await settings.GetManyAsync(definitions.Select(item => item.Key), token); }
        catch (ArgumentException) { }
        var rows = new List<object>(definitions.Length);
        foreach (var definition in definitions)
        {
            // A broken value must not stop the bundle: a misconfigured deployment is when it is needed most.
            EffectiveRuntimeSetting? value = null;
            if (values != null) value = values[definition.Key];
            else
                try { value = await settings.GetAsync(definition.Key, token); }
                catch (ArgumentException) { }
            rows.Add(new
            {
                key = definition.Key,
                origin = value?.Origin.ToString().ToLowerInvariant(),
                value = value == null ? "<invalid>" : SupportBundleRedaction.SettingValue(definition, value)
            });
        }
        return rows;
    }

    private async Task<object> HealthAsync(CancellationToken token)
    {
        var ready = readiness == null ? null : await readiness.CheckAsync(token);
        await using var db = await factory.CreateDbContextAsync(token);
        var incidents = await db.ProblemIncidents.AsNoTracking().Where(item => item.OwnerUserId == null && item.Transition > 0)
            .OrderByDescending(item => item.LastObservedAt).Take(50)
            .Select(item => new { item.Kind, item.Severity, item.State, item.OpenedAt, item.ResolvedAt, item.LastObservedAt })
            .ToArrayAsync(token);
        var accounts = (await db.ProviderAccounts.AsNoTracking()
                .Select(item => new { item.ProviderId, Personal = item.OwnerUserId != null, item.Enabled }).ToArrayAsync(token))
            .GroupBy(item => (item.ProviderId, item.Personal))
            .Select(group => new
            {
                provider = group.Key.ProviderId,
                scope = group.Key.Personal ? "personal" : "shared",
                enabled = group.Count(item => item.Enabled),
                disabled = group.Count(item => !item.Enabled)
            }).OrderBy(item => item.provider, StringComparer.Ordinal).ThenBy(item => item.scope, StringComparer.Ordinal).ToArray();
        var services = health.Snapshot()
            .Select(item => new
            {
                provider = item.Key.Provider,
                capability = item.Key.Capability,
                account = item.Key.ProviderAccountId.HasValue ? "account" : "public",
                health = item.Value.Health.ToString().ToLowerInvariant(),
                reason = item.Value.ReasonCode,
                observedAt = item.Value.ObservedAt,
                consecutiveFailures = item.Value.ConsecutiveFailures,
                paused = item.Value.PausedAt.HasValue,
                signInNeeded = item.Value.ReauthenticationRequired
            }).OrderBy(item => item.provider, StringComparer.Ordinal).ThenBy(item => item.capability, StringComparer.Ordinal).ToArray();
        return new
        {
            readiness = ready == null ? null : new
            {
                ready.Ready,
                ready.Status,
                components = ready.Components.Select(item => new { item.Id, item.State, item.Required, item.ErrorCode })
            },
            services,
            accounts,
            incidents
        };
    }

    private object Errors() => logs.Problems()
        .GroupBy(item => (item.Level, item.Category, Template: item.Template ?? ""))
        .Select(group => new
        {
            level = group.Key.Level.ToString().ToLowerInvariant(),
            category = group.Key.Category,
            template = group.Key.Template,
            count = group.Count(),
            firstSeen = group.Min(item => item.Timestamp),
            lastSeen = group.Max(item => item.Timestamp)
        })
        .OrderByDescending(item => item.count).ThenByDescending(item => item.lastSeen).Take(100).ToArray();

    private async Task<object> JobsAsync(DateTimeOffset now, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var since = now.AddDays(-7);
        var rows = (await db.Jobs.AsNoTracking().Where(item => item.State == DurableJobState.Failed)
                .Select(item => new { item.Type, item.LastErrorCode, item.LastErrorMessage, item.AttemptCount, item.FailureCount, item.CompletedAt, item.UpdatedAt })
                .ToArrayAsync(token))
            .Where(item => (item.CompletedAt ?? item.UpdatedAt) >= since)
            .OrderByDescending(item => item.CompletedAt ?? item.UpdatedAt).Take(50)
            .Select(item => new
            {
                type = item.Type,
                errorCode = item.LastErrorCode,
                error = SafeOperationalText.Sanitize(item.LastErrorMessage, 300),
                attempts = item.AttemptCount,
                failures = item.FailureCount,
                failedAt = item.CompletedAt ?? item.UpdatedAt
            }).ToArray();
        return rows;
    }
}

public static partial class SupportBundleRedaction
{
    /// <summary>
    /// Only values that cannot carry a secret are copied as they are: switches, numbers and fixed choices. Free text
    /// is described (default, empty, custom, or the kind of address it points to) and never copied.
    /// </summary>
    public static object? SettingValue(RuntimeSettingDefinition definition, EffectiveRuntimeSetting setting)
    {
        var text = setting.NormalizedValue ?? "";
        if (definition.ValueType is RuntimeSettingValueType.Boolean or RuntimeSettingValueType.Integer) return setting.Value;
        if (definition.Choices != null && definition.Choices.Contains(text)) return text;
        if (definition.ValueType == RuntimeSettingValueType.StringList && setting.Value is IEnumerable<string> list)
            return list.Select(item => ReferencePattern().IsMatch(item) ? item : "<custom>").ToArray();
        if (text.Length == 0) return "<empty>";
        if (definition.DefaultValue != null && text == definition.DefaultValue) return "<default>";
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            return $"<{uri.Scheme} {AddressKind(uri.Host)}>";
        return "<set>";
    }

    public static string AddressKind(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return "loopback";
        if (!IPAddress.TryParse(host.Trim('[', ']'), out var address))
            return host.Contains('.') ? "domain name" : "service name";
        if (IPAddress.IsLoopback(address)) return "loopback";
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            var isPrivate = bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168 ||
                bytes[0] == 169 && bytes[1] == 254 || bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
            return isPrivate ? "private address" : "public address";
        }
        return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal ? "private address" : "public address";
    }

    /// <summary>
    /// The last pass over every part: removes secrets that use a key=value shape, the host of every address, IP
    /// addresses, e-mail addresses, home folders and anything shaped like an identifier or token.
    /// </summary>
    public static JsonNode? ScrubJson(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject container:
                foreach (var (key, child) in container.ToArray())
                {
                    if (child is not JsonValue leaf) ScrubJson(child);
                    else if (SensitiveName().IsMatch(key)) container[key] = "<redacted>";
                    else if (leaf.TryGetValue<string>(out var text)) container[key] = Scrub(text);
                }
                return container;
            case JsonArray list:
                for (var index = 0; index < list.Count; index++)
                {
                    if (list[index] is JsonValue leaf && leaf.TryGetValue<string>(out var text)) list[index] = Scrub(text);
                    else ScrubJson(list[index]);
                }
                return list;
            case JsonValue single when single.TryGetValue<string>(out var value):
                return JsonValue.Create(Scrub(value));
            default:
                return node;
        }
    }

    public static string Scrub(string text)
    {
        text = JsonCredentialPattern().Replace(text, "\"$1\": \"<redacted>\"");
        text = CredentialPattern().Replace(text, "$1=<redacted>");
        text = BearerPattern().Replace(text, "$1 <redacted>");
        text = UrlHostPattern().Replace(text, "$1<host>");
        text = EmailPattern().Replace(text, "<email>");
        text = Ipv4Pattern().Replace(text, "<address>");
        text = DomainPattern().Replace(text, "<host>");
        text = Ipv6Pattern().Replace(text, "<address>");
        text = HomePattern().Replace(text, "$1<user>");
        text = GuidPattern().Replace(text, "<id>");
        text = TokenPattern().Replace(text, "<redacted>");
        return text;
    }

    [GeneratedRegex(@"token|password|secret|cookie|authorization|credential|api.?key|private.?key|sessionid|nonce|access.?code", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveName();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,99}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReferencePattern();

    [GeneratedRegex(@"\b(token|access_token|password|passwd|secret|cookie|authorization|api[_-]?key|apikey|arl|client_secret|session|sig|signature|[tsp])\s*[=:]\s*""?[^\s,;&""'<>]+""?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialPattern();

    [GeneratedRegex(@"""([a-z_]*(?:token|password|secret|cookie|authorization|apikey|api_key|credential)[a-z_]*)""\s*:\s*""(?:[^""\\]|\\.)*""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonCredentialPattern();

    [GeneratedRegex(@"\b(Bearer|Basic|MediaBrowser)\s+[^\s""',;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"\b([a-z][a-z0-9+.-]*://)(?:[^\s/""'<>?#@]*@)?[^\s/""'<>?#]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlHostPattern();

    [GeneratedRegex(@"[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    // Dotted names ending in a common public or home-network suffix; code namespaces never end this way.
    [GeneratedRegex(@"\b(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?:com|net|org|io|me|dev|app|cloud|xyz|info|lan|local|home|internal|arpa|test|localdomain|ts\.net|de|uk|nl|fr|ca|eu|us)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DomainPattern();

    [GeneratedRegex(@"(?<![\d.])(?:25[0-5]|2[0-4]\d|1?\d?\d)(?:\.(?:25[0-5]|2[0-4]\d|1?\d?\d)){3}(?![\d.])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Pattern();

    [GeneratedRegex(@"(?<![\w:])(?:(?:[0-9a-f]{1,4}:){5,7}[0-9a-f]{1,4}|(?:[0-9a-f]{1,4}:){1,6}:(?:[0-9a-f]{1,4}(?::[0-9a-f]{1,4})*)?|::(?:[0-9a-f]{1,4}(?::[0-9a-f]{1,4})*))(?![\w:])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6Pattern();

    [GeneratedRegex(@"(/(?:home|Users)/|[A-Z]:\\Users\\)[^/\\\s""']+", RegexOptions.CultureInvariant)]
    private static partial Regex HomePattern();

    [GeneratedRegex(@"\b[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GuidPattern();

    // Long runs of letters and digits that contain both are tokens, keys or hashes, never words.
    [GeneratedRegex(@"\b(?=[A-Za-z0-9_\-]*\d)(?=[A-Za-z0-9_\-]*[A-Za-z])[A-Za-z0-9_\-]{20,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
}
