using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using Acornima;
using Acornima.Ast;

namespace allstarr.Providers.Extensions;

public static class SpotiFlacExtensionCompatibility
{
    public const string Marker = "spotiflac-v1";
    public const string AppVersion = "5.1.1";

    // Adapted from SpotiFLAC-Mobile (MIT), extensions/src/environment.rs network_timeout.
    internal static TimeSpan NetworkTimeout(JsonElement manifest)
    {
        long seconds = 0;
        if (manifest.TryGetProperty("spotiflacManifest", out var source) &&
            source.TryGetProperty("capabilities", out var capabilities) && capabilities.ValueKind == JsonValueKind.Object &&
            capabilities.TryGetProperty("networkTimeoutSeconds", out var value))
        {
            if (value.ValueKind == JsonValueKind.String)
                long.TryParse(value.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds);
            else if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
                seconds = (long)Math.Clamp(number, 0, 300);
        }
        return TimeSpan.FromSeconds(seconds <= 0 ? 30 : Math.Clamp(seconds, 5, 300));
    }

    public static bool IsManifest(string json)
    {

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return root.ValueKind == JsonValueKind.Object &&
               root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String &&
               root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Array &&
               !root.TryGetProperty("sdkVersion", out _);
    }

    public static bool IsNormalizedManifest(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("compatibility", out var value) &&
               value.ValueKind == JsonValueKind.String && value.GetString() == Marker;
    }

    public static string EnsureDownloadStreamingCapability(string normalizedJson)
    {
        var root = JsonNode.Parse(normalizedJson)?.AsObject() ??
                   throw new ExtensionSdkValidationException("Extension manifest must be a JSON object.");
        var capabilities = root["capabilities"]?.AsArray() ?? [];
        if (capabilities.OfType<JsonObject>().Any(item =>
                Text(item, "kind").Equals("Streaming", StringComparison.OrdinalIgnoreCase)))
            return normalizedJson;
        var download = capabilities.OfType<JsonObject>().SingleOrDefault(item =>
            Text(item, "kind").Equals("Download", StringComparison.OrdinalIgnoreCase));
        if (download == null) return normalizedJson;
        capabilities.Add(new JsonObject
        {
            ["kind"] = "Streaming",
            ["hooks"] = new JsonArray("getStreamLease", "probeStream"),
            ["accountScopes"] = download["accountScopes"]?.DeepClone() ?? new JsonArray(),
            ["accountRequired"] = download["accountRequired"]?.DeepClone() ?? false
        });
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static bool UsesDownloadBackedStreaming(ExtensionSdkManifest manifest) =>
        manifest.Compatibility == Marker ||
        manifest.Capabilities.Any(item => item.Kind == ProviderCapabilityKind.Download) &&
        manifest.Capabilities.All(item => item.Kind != ProviderCapabilityKind.Streaming);

    public static string NormalizeManifest(string originalJson, string indexJs)
    {
        var original = JsonNode.Parse(originalJson)?.AsObject() ??
                       throw new ExtensionSdkValidationException("SpotiFLAC manifest must be a JSON object.");
        var id = Text(original, "name").Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(id))
            throw new ExtensionSdkValidationException("SpotiFLAC manifest requires a name.");
        var extensionId = $"spotiflac-{id}";
        var types = original["type"]?.AsArray().Select(item => item?.GetValue<string>() ?? "").ToHashSet(StringComparer.Ordinal) ?? [];
        // Action buttons are commands in the source app, not persisted account settings.
        var settings = new JsonArray((original["settings"]?.AsArray() ?? [])
            .Where(item => item is not JsonObject setting ||
                           !Text(setting, "type").Trim().Equals("button", StringComparison.OrdinalIgnoreCase))
            .Select(item => item?.DeepClone()).ToArray());
        var hasSettings = settings.Count > 0;
        var requiresSettings = settings.OfType<JsonObject>().Any(item => item["required"]?.GetValue<bool>() == true);
        var capabilities = new JsonArray();

        if (types.Contains("metadata_provider"))
        {
            capabilities.Add(Capability("Metadata", hasSettings, requiresSettings,
                "searchTracks", "getTrack", "searchAlbums", "getAlbum", "searchArtists", "getArtist", "getArtistAlbums", "getArtistTracks"));
        }
        if (types.Contains("lyrics_provider"))
            capabilities.Add(Capability("Lyrics", hasSettings, requiresSettings, "fetchLyrics"));
        if (types.Contains("download_provider") &&
            indexJs.Contains("download", StringComparison.Ordinal))
        {
            capabilities.Add(Capability("Download", hasSettings, requiresSettings, "checkAvailability", "download"));
            capabilities.Add(Capability("Streaming", hasSettings, requiresSettings, "getStreamLease", "probeStream"));
        }

        if (capabilities.Count == 0)
            throw new ExtensionSdkValidationException("SpotiFLAC extension does not expose a capability Allstarr can run yet.");

        var permissions = new JsonArray();
        if (original["permissions"] is JsonObject permissionObject)
        {
            if (permissionObject["network"] is JsonArray network)
            {
                foreach (var item in network)
                {
                    var host = item?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "";
                    if (host.Length == 0 || host is "localhost" or "127.0.0.1") continue;
                    if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
                    if (host.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        host = new Uri(host).Host;
                    permissions.Add(Permission("Network", $"https://{host}/"));
                }
            }
            if (permissionObject["storage"]?.GetValue<bool>() == true)
                permissions.Add(Permission("Cache", "*"));
        }
        foreach (var setting in settings.OfType<JsonObject>())
        {
            var key = Text(setting, "key").Trim();
            var type = Text(setting, "type").Trim();
            var explicitlySecret = setting["secret"]?.GetValue<bool>() == true;
            var inferredSecret = key.EndsWith("token", StringComparison.OrdinalIgnoreCase) ||
                                 key.EndsWith("password", StringComparison.OrdinalIgnoreCase) ||
                                 key.EndsWith("secret", StringComparison.OrdinalIgnoreCase) ||
                                 key.EndsWith("cookie", StringComparison.OrdinalIgnoreCase) ||
                                 type.Equals("password", StringComparison.OrdinalIgnoreCase) ||
                                 type.Equals("secret", StringComparison.OrdinalIgnoreCase) ||
                                 type.Equals("token", StringComparison.OrdinalIgnoreCase);
            if (key.Length > 0 && (explicitlySecret || inferredSecret))
                permissions.Add(Permission("Secret", key));
        }

        var normalized = new JsonObject
        {
            ["id"] = extensionId,
            ["displayName"] = Text(original, "displayName", id),
            ["version"] = Text(original, "version", "1.0.0"),
            ["sdkVersion"] = ExtensionSdkV1.Version,
            ["entryPoint"] = "index.js",
            ["capabilities"] = capabilities,
            ["permissions"] = permissions,
            ["description"] = original["description"]?.DeepClone(),
            ["author"] = original["author"]?.DeepClone(),
            ["icon"] = original["icon"]?.DeepClone(),
            ["glyphIcon"] = original["glyphIcon"]?.DeepClone(),
            ["settings"] = settings,
            ["qualityOptions"] = original["qualityOptions"]?.DeepClone() ?? new JsonArray(),
            ["requiredRuntimeFeatures"] = original["requiredRuntimeFeatures"]?.DeepClone() ?? new JsonArray(),
            ["signedSession"] = original["signedSession"]?.DeepClone(),
            ["compatibility"] = Marker,
            ["spotiflacManifest"] = original.DeepClone()
        };
        return ReconcileMetadataHooks(normalized.ToJsonString(), indexJs);
    }

    public static string ReconcileMetadataHooks(string normalizedJson, string indexJs)
    {
        var root = JsonNode.Parse(normalizedJson)!.AsObject();
        if (Text(root, "compatibility") != Marker) return normalizedJson;
        var capabilities = root["capabilities"]!.AsArray();
        var exports = ExportedHooks(indexJs);
        var original = root["spotiflacManifest"] as JsonObject;
        var metadata = capabilities.OfType<JsonObject>().SingleOrDefault(item => Text(item, "kind") == "Metadata");
        if (metadata == null && original?["type"] is JsonArray types &&
            types.Any(item => item?.GetValue<string>() == "metadata_provider"))
        {
            var settings = root["settings"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
            metadata = Capability("Metadata", settings.Length > 0,
                settings.Any(item => item["required"]?.GetValue<bool>() == true));
            capabilities.Add(metadata);
        }
        if (metadata != null)
        {
            // An artist's albums and top tracks come from the albums and top_tracks its getArtist answers with.
            var hooks = new[] { "searchTracks", "getTrack", "searchAlbums", "getAlbum", "searchArtists", "getArtist", "getArtistAlbums", "getArtistTracks" }
                .Where(hook => exports.Contains(hook) ||
                    exports.Contains("customSearch") && (hook.StartsWith("search", StringComparison.Ordinal) || hook == "getTrack") ||
                    exports.Contains("getArtist") && hook is "getArtistAlbums" or "getArtistTracks")
                .ToArray();
            if (hooks.Length == 0) capabilities.Remove(metadata);
            else metadata["hooks"] = new JsonArray(hooks.Select(hook => (JsonNode?)JsonValue.Create(hook)).ToArray());
        }
        var playlist = capabilities.OfType<JsonObject>().SingleOrDefault(item => Text(item, "kind") == "Playlist");
        if (exports.Contains("getPlaylist"))
        {
            if (playlist == null)
            {
                var settings = root["settings"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
                playlist = Capability("Playlist", settings.Length > 0,
                    settings.Any(item => item["required"]?.GetValue<bool>() == true), "getPlaylistTracks");
                capabilities.Add(playlist);
            }
            playlist["hooks"] = new JsonArray("getPlaylistTracks");
            playlist["supportsPlaylistDiscovery"] = false;
        }
        else if (playlist != null) capabilities.Remove(playlist);

        JsonArray? patterns = null;
        if (exports.Contains("handleUrl") && original != null)
        {
            patterns = original["capabilities"]?["urlPatterns"] as JsonArray;
            if (patterns == null && original["urlHandler"] is JsonObject handler &&
                handler["enabled"]?.GetValue<bool>() == true)
                patterns = handler["patterns"] as JsonArray;
        }
        root["urlPatterns"] = patterns?.DeepClone() ?? new JsonArray();
        var hasServiceHealth = original?["serviceHealth"] is JsonArray endpoints && endpoints.OfType<JsonObject>().Any(item =>
                Uri.TryCreate(Text(item, "url"), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
                Text(item, "method", "GET").ToUpperInvariant() is "GET" or "HEAD");
        var hasTrackSearch = exports.Contains("searchTracks") || exports.Contains("customSearch");
        var hasNativePlaylistDiscovery = original?["permissions"]?["network"] is JsonArray hosts && hosts.Any(item =>
            item?.GetValue<string>() is "melon.com" or "www.melon.com");
        var hasPlaylistSearch = exports.Contains("searchPlaylists") || exports.Contains("customSearch") || hasNativePlaylistDiscovery;
        var probeHooks = capabilities.OfType<JsonObject>()
            .Select(item => Text(item, "kind"))
            .Where(kind => kind switch
            {
                "Metadata" => hasServiceHealth || hasTrackSearch,
                "Playlist" => hasServiceHealth || hasPlaylistSearch,
                "Streaming" or "Intelligence" => hasServiceHealth,
                "Download" => true,
                _ => false
            })
            .Select(kind => (JsonNode?)JsonValue.Create("probe" + kind)).ToArray();
        var health = capabilities.OfType<JsonObject>().SingleOrDefault(item => Text(item, "kind") == "Health");
        if (probeHooks.Length > 0)
        {
            if (health == null)
            {
                health = Capability("Health", false, false);
                capabilities.Add(health);
            }
            health["hooks"] = new JsonArray(probeHooks);
        }
        else if (health != null) capabilities.Remove(health);
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static HashSet<string> ExportedHooks(string indexJs)
    {
        var nodes = new List<Node>();
        var pending = new Stack<Node>();
        pending.Push(new Parser().ParseScript(indexJs));
        while (pending.TryPop(out var node))
        {
            nodes.Add(node);
            foreach (var child in node.ChildNodes) pending.Push(child);
        }
        var variables = nodes.OfType<VariableDeclarator>()
            .Where(item => item.Id is Identifier && item.Init != null)
            .GroupBy(item => ((Identifier)item.Id).Name)
            .ToDictionary(group => group.Key, group => group.First().Init!);
        var functions = nodes.OfType<FunctionDeclaration>().Where(item => item.Id != null)
            .Select(item => item.Id!.Name).ToHashSet(StringComparer.Ordinal);
        bool IsFunction(Node? value)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (value is Identifier identifier && visited.Add(identifier.Name))
            {
                if (functions.Contains(identifier.Name)) return true;
                value = variables.GetValueOrDefault(identifier.Name);
            }
            return value is FunctionExpression or ArrowFunctionExpression;
        }
        var hooks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in nodes.OfType<CallExpression>().Where(item => item.Callee is Identifier { Name: "registerExtension" }))
        {
            Node? value = call.Arguments.Count > 0 ? call.Arguments[0] : null;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (value is Identifier identifier && visited.Add(identifier.Name))
                value = variables.GetValueOrDefault(identifier.Name);
            if (value is not ObjectExpression exported) continue;
            foreach (var property in exported.Properties.OfType<ObjectProperty>())
            {
                var key = property.Key is Identifier name ? name.Name : (property.Key as StringLiteral)?.Value;
                if (key != null && IsFunction(property.Value))
                    hooks.Add(key);
            }
        }
        return hooks;
    }

    public static string SettingsJson(string normalizedJson)
    {
        using var document = JsonDocument.Parse(normalizedJson);
        var values = new Dictionary<string, object?>();
        if (document.RootElement.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Array)
        {
            foreach (var setting in settings.EnumerateArray())
            {
                if (!setting.TryGetProperty("key", out var key) || key.ValueKind != JsonValueKind.String ||
                    !setting.TryGetProperty("default", out var defaultValue)) continue;
                values[key.GetString()!] = defaultValue.Clone();
            }
        }
        return JsonSerializer.Serialize(values);
    }

    private static JsonObject Capability(string kind, bool settingsAvailable, bool settingsRequired, params string[] hooks) => new()
    {
        ["kind"] = kind,
        ["hooks"] = new JsonArray(hooks.Select(hook => (JsonNode?)JsonValue.Create(hook)).ToArray()),
        ["accountScopes"] = settingsAvailable
            ? new JsonArray("Shared", "Personal")
            : new JsonArray(),
        ["accountRequired"] = settingsRequired
    };

    private static JsonObject Permission(string kind, string value) => new()
    {
        ["kind"] = kind,
        ["value"] = value,
        ["required"] = true
    };

    private static string Text(JsonObject value, string key, string fallback = "") =>
        value[key]?.GetValue<string>() ?? fallback;

    // Adapted from SpotiFLAC-Mobile (MIT), rust_backend/crates/extensions/src/prelude.js.
    internal const string RuntimePreludeScript = """
        (function(host) {
            const symbolDescription = Object.getOwnPropertyDescriptor(Symbol.prototype, "description").get;
            const stringApply = Reflect.apply;
            const primitiveSymbol = Symbol.toPrimitive;
            function isPrimitive(value) {
                return value === null || (typeof value !== "object" && typeof value !== "function");
            }
            function goString(value) {
                // Goja Value.String accepts a Symbol returned by an object's coercion.
                if (!isPrimitive(value)) {
                    const exotic = value[primitiveSymbol];
                    if (exotic !== undefined && exotic !== null) {
                        value = stringApply(exotic, value, ["string"]);
                        if (!isPrimitive(value)) throw new TypeError("cannot convert object to primitive value");
                    } else {
                        let converted = false;
                        for (const key of ["toString", "valueOf"]) {
                            const method = value[key];
                            if (typeof method !== "function") continue;
                            const result = stringApply(method, value, []);
                            if (isPrimitive(result)) { value = result; converted = true; break; }
                        }
                        if (!converted) throw new TypeError("cannot convert object to primitive value");
                    }
                }
                if (typeof value === "symbol") return (stringApply(symbolDescription, value, []) || "").toWellFormed();
                return String(value).toWellFormed();
            }
            function isMap(value) {
                return value !== null && typeof value === "object" && !Array.isArray(value)
                    && !ArrayBuffer.isView(value) && !(value instanceof Date)
                    && !(value instanceof Map) && !(value instanceof Set);
            }
            function formatGo(value) {
                if (value === null || value === undefined) return "<nil>";
                if (typeof value === "number") {
                    if (Number.isNaN(value)) return "NaN";
                    if (!Number.isFinite(value)) return value < 0 ? "-Inf" : "+Inf";
                    if (Object.is(value, -0)) return "-0";
                }
                if (Array.isArray(value) || ArrayBuffer.isView(value)) {
                    return "[" + Array.from(value, formatGo).join(" ") + "]";
                }
                if (isMap(value)) {
                    return "map[" + Object.keys(value).sort()
                        .map(key => goString(key) + ":" + formatGo(value[key])).join(" ") + "]";
                }
                return goString(value);
            }
            // Adapted from SpotiFLAC-Mobile (MIT), prelude.js bodyString/serialize.
            function signedBody(value) {
                if (value == null) return "";
                if (typeof value === "string") return goString(value);
                if (!isMap(value) && !Array.isArray(value)) return goString(value);
                function quote(text) {
                    return JSON.stringify(goString(text)).replace(/[<>&\u2028\u2029]/g,
                        c => "\\u" + c.charCodeAt(0).toString(16).padStart(4, "0"));
                }
                function compareKeys(a, b) {
                    const left = Array.from(a), right = Array.from(b);
                    for (let i = 0; i < Math.min(left.length, right.length); i++) {
                        const difference = left[i].codePointAt(0) - right[i].codePointAt(0);
                        if (difference) return difference;
                    }
                    return left.length - right.length;
                }
                const ancestors = [];
                function encode(item) {
                    if (item == null) return "null";
                    if (typeof item === "string") return quote(item);
                    if (typeof item === "boolean") return String(item);
                    if (typeof item === "number") {
                        if (!Number.isFinite(item)) throw new TypeError("unsupported JSON number");
                        return Object.is(item, -0) ? "-0" : String(item);
                    }
                    if (typeof item !== "object" || item instanceof Map) throw new TypeError("unsupported JSON value");
                    if (ancestors.length >= 128 || ancestors.includes(item)) throw new TypeError("cyclic or deeply nested JSON value");
                    ancestors.push(item);
                    const result = Array.isArray(item) || ArrayBuffer.isView(item) || item instanceof Set
                        ? "[" + Array.from(item, encode).join(",") + "]"
                        : "{" + Object.keys(item).sort(compareKeys).map(key => quote(key) + ":" + encode(item[key])).join(",") + "}";
                    ancestors.pop();
                    return result;
                }
                return encode(value);
            }
            if (_allstarrSpotiFlacCompatibility) {
                // Behaviour matches SpotiFLAC-Module-Version (MIT).
                function requestHeaders(value) {
                    if (isMap(value) && Object.keys(value).length === 1 && isMap(value.headers)) value = value.headers;
                    const result = Object.create(null);
                    if (isMap(value)) for (const key of Object.keys(value)) result[goString(key)] = formatGo(value[key]);
                    return result;
                }
                function request(method, url, body, headers) {
                    return host.HttpRequest(method, goString(url), body == null ? null : signedBody(body), requestHeaders(headers));
                }
                http.get = function(url, headers) { return request("GET", url, null, headers); };
                http.delete = function(url, headers) { return request("DELETE", url, null, headers); };
                for (const method of ["post", "put", "patch"]) {
                    http[method] = function(url, body, headers) { return request(method.toUpperCase(), url, body, headers); };
                }
                http.request = function(url, options) {
                    options = isMap(options) ? options : {};
                    return request(goString(options.method || "GET"), url, options.body, options.headers);
                };
                http.clearCookies = function() { return host.ClearCookies(); };
                const fetchRequest = fetch;
                globalThis.fetch = function(url, options) {
                    const response = fetchRequest(url, options);
                    const text = response.text;
                    response.json = function() {
                        try { return JSON.parse(text()); }
                        catch (_) { return undefined; }
                    };
                    return response;
                };
                storage.get = function(key, fallback) {
                    if (!arguments.length) return undefined;
                    const value = host.StorageGet(goString(key));
                    if (value == null) return fallback;
                    const text = String(value);
                    return text.startsWith("\u0000json:") ? JSON.parse(text.slice(6)) : text;
                };
                storage.set = function(key, value) {
                    if (arguments.length < 2) return false;
                    try { host.StorageSet(goString(key), "\u0000json:" + signedBody([value === undefined ? null : value]).slice(1, -1)); return true; }
                    catch (_) { return false; }
                };
                storage.remove = function(key) {
                    if (!arguments.length) return false;
                    host.StorageRemove(goString(key));
                    return true;
                };
                storage.delete = storage.remove;
                session.signedFetch = function(method, path, body, headers) {
                    if (arguments.length < 2) return {ok: false, error: "method and path are required"};
                    try {
                        const values = Object.create(null);
                        if (isMap(headers)) for (const key of Object.keys(headers)) values[goString(key)] = formatGo(headers[key]);
                        return host.SessionSignedFetch(goString(method), goString(path), signedBody(body), values);
                    } catch (error) { return {ok: false, error: goString(error)}; }
                };
            }
            const responseByteArrays = new WeakMap();
            function binaryOptions(value) {
                if (value === null || typeof value !== "object" || Array.isArray(value) || ArrayBuffer.isView(value)
                    || value instanceof ArrayBuffer || value instanceof Date || value instanceof Map || value instanceof Set) return null;
                const result = Object.create(null);
                for (const key of Object.keys(value)) {
                    let item = value[key];
                    if (typeof item === "string") item = goString(item);
                    else if (responseByteArrays.has(item)) item = responseByteArrays.get(item);
                    else if (item instanceof Uint8ClampedArray) item = new Uint8Array(item.buffer, item.byteOffset, item.byteLength);
                    if (key === "segments" && Array.isArray(item)) item = Array.from(item, binaryOptions);
                    result[key] = item;
                }
                return result;
            }
            function binaryPayload(value) {
                if (typeof value === "string") return goString(value);
                if (responseByteArrays.has(value)) return responseByteArrays.get(value);
                if (value instanceof ArrayBuffer) return new Uint8Array(value);
                if (value instanceof Uint8ClampedArray) return new Uint8Array(value.buffer, value.byteOffset, value.byteLength);
                return value;
            }
                globalThis.ffmpeg = {
                    getInfo(path) {
                        if (!arguments.length) return {success: false, error: "file path is required"};
                        return {success: false, error: 'media inspection is unavailable'};
                    },
                    convert(input, output, options) {
                        if (arguments.length < 2) return {success: false, error: "input and output paths are required"};
                        return host.FfmpegConvert(goString(input), goString(output), JSON.stringify(binaryOptions(options)));
                    }
                };
                globalThis.ffmpeg.execute = function() {
                    return {success: false, error: "raw FFmpeg execution is disabled; use ffmpeg.convert"};
                };
                function fileCall(method, args) {
                    const paired = ["copy", "move", "transformPatternedBlocks"].includes(method);
                    const write = method === "write" || method === "writeBytes";
                    const required = method === "transformPatternedBlocks" ? 3 : paired || write ? 2 : 1;
                    if (args.length < required) {
                        if (method === "exists") return false;
                        return {success: false, error: method === "transformPatternedBlocks"
                            ? "input path, output path, and options are required"
                            : paired ? "source and destination paths are required"
                            : write ? "path and data are required" : "path is required"};
                    }
                    const value = paired || method === "write" ? goString(args[1])
                        : method === "writeBytes" ? binaryPayload(args[1]) : undefined;
                    const options = method === "readBytes" ? binaryOptions(args[1])
                        : method === "writeBytes" || method === "transformPatternedBlocks" ? binaryOptions(args[2]) : null;
                    if (args[3] != null && typeof args[3] !== "function") return {success: false, error: "progress callback must be a function"};
                    return host.Transform(goString(args[0]), value, JSON.stringify(options), args[3] || null);
                }
                globalThis.file.downloadSegments = function(segments, path, options) {
                    const failure = (error_type, error) => ({success: false, error, error_type, attempts: 0});
                    if (arguments.length < 2) return failure("invalid_request", "segments and output path are required");
                    if (!Array.isArray(segments) || !segments.length) return failure("invalid_request", "segments must be a non-empty array");
                    const opts = binaryOptions(options);
                    const common = Object.create(null);
                    function headersInto(target, source) {
                        if (source && typeof source === "object" && !Array.isArray(source)
                            && !ArrayBuffer.isView(source) && !(source instanceof ArrayBuffer)
                            && !(source instanceof Date) && !(source instanceof Map) && !(source instanceof Set)) {
                            for (const key of Object.keys(source)) target[goString(key)] = formatGo(source[key]);
                        }
                    }
                    if (opts) headersInto(common, opts.headers);
                    const specs = [];
                    for (let index = 0; index < segments.length; index++) {
                        const item = segments[index];
                        const headers = Object.assign(Object.create(null), common);
                        let url;
                        if (typeof item === "string") url = item;
                        else if (item && typeof item === "object" && !Array.isArray(item)
                            && !ArrayBuffer.isView(item) && !(item instanceof ArrayBuffer)
                            && !(item instanceof Date) && !(item instanceof Map) && !(item instanceof Set)) {
                            url = typeof item.url === "string" ? item.url : "";
                            headersInto(headers, item.headers);
                        } else return failure("invalid_request", "segment " + index + " must be a URL string or object");
                        specs.push({url: goString(url), headers});
                    }
                    return host.DownloadSegments(JSON.stringify(specs), goString(path), JSON.stringify(opts), opts && typeof opts.onProgress === "function" ? opts.onProgress : null);
                };
                globalThis.file.transformPatternedBlocks = function() { return fileCall("transformPatternedBlocks", arguments); };
            globalThis.matching = {
                compareStrings(first, second) {
                    return arguments.length < 2 ? 0 : host.CompareStrings(goString(first), goString(second));
                },
                compareDuration(first, second, tolerance) {
                    return arguments.length < 2 ? false : host.CompareDuration(+first, +second, tolerance === undefined ? 3000 : +tolerance);
                },
                normalizeString(value) { return arguments.length ? host.Normalize(goString(value)) : ""; }
            };
                globalThis.gobackend = null;
                if (_allstarrSpotiFlacCompatibility) {
                    utils.isDownloadCancelled = utils.isRequestCancelled = function() { return host.IsRequestCancelled(); };
                    utils.sha256 = function(value) { return arguments.length ? host.Sha256(goString(value)) : ""; };
                    utils.md5 = function(value) { return arguments.length ? host.Md5(goString(value)) : ""; };
                    const hmacSHA1 = utils.hmacSHA1;
                    utils.hmacSHA1 = function(key, message) {
                        function bytes(value) {
                            return typeof value === "string" ? value : Array.isArray(value)
                                ? Array.from(value, item => typeof item === "number" ? item & 255 : 0) : null;
                        }
                        key = bytes(key); message = bytes(message);
                        return key === null || message === null ? [] : Array.from(hmacSHA1(key, message));
                    };
                    file.delete = function(path) {
                        try { return host.FileExists(goString(path)) && host.FileDelete(goString(path)); }
                        catch (_) { return false; }
                    };
                    file.getSize = function(path) { return host.FileStat(goString(path)); };
                    file.readBytes = function(path, options) { return host.FileReadRange(goString(path), JSON.stringify(binaryOptions(options))); };
                    file.writeBytes = function(path, data, options) { return host.FileWriteEncoded(goString(path), goString(data), JSON.stringify(binaryOptions(options))); };
                    utils.decryptBlockCipher = function(data, options) {
                        if (arguments.length < 2) return {success: false, error: "data and options are required"};
                        return host.DecryptBlockCipher(goString(data), JSON.stringify(binaryOptions(options)));
                    };
                    utils.getLocalTime = function() { return host.LocalTime(); };
                    globalThis.gobackend = utils;
                }
                utils.getResolutionRemainingMs = function() { return host.ResolutionRemainingMs(); };
                })(host);
        """;

    public const string RuntimeAdapterScript = """
        var _spotiflacExtension = _registeredExtension;
        var _sfManifest = JSON.parse(_allstarrSpotiFlacManifestJson);
        var _sfQualitySelections = (function(options) {
          options = options.map(function(option) {
            return typeof option === 'string' ? { id: option, kind: '' }
              : { id: option.id || option.value || option.name, kind: String(option.kind || '').toLowerCase() };
          }).filter(function(option) { return option.kind !== 'spatial'; });
          var first = options[0] || { id: 'best' };
          var last = options[options.length - 1] || first;
          var lossless = options.filter(function(option) { return option.kind === 'lossless'; });
          var lossy = options.filter(function(option) { return option.kind === 'lossy'; });
          var declaredPlain = options.filter(function(option) { return /^(LOSSLESS|FLAC|CD)$/i.test(option.id); })[0];
          var plain = declaredPlain || lossless[lossless.length - 1] || first;
          var highest = lossless[0] || first;
          var highSelection = { id: highest.id, fallback: lossless.length && plain.id !== highest.id ? plain.id : null,
            streaming: declaredPlain && declaredPlain.id !== highest.id ? declaredPlain.id : null };
          return {
            HighResolution: highSelection, Any: highSelection,
            Lossless: { id: plain.id }, Lossy: { id: (lossy[0] || first).id },
            DataSaver: { id: (lossy[lossy.length - 1] || last).id }
          };
        })(JSON.parse(_allstarrQualityOptionsJson));
        function _sfDownloadError(value) {
          var message = value instanceof Error ? value.message
            : typeof value === 'string' ? value : value && (value.error_message || value.error) || 'SpotiFLAC download failed';
          var reason = [value && value.error_type, value && value.code, message].join(' ');
          if (value && (Number(value.statusCode) === 429 || String(value.code) === '429') ||
              /\brate[ _-]*limit(?:ed)?(?:\b|_)|\b(?:http(?:\s+(?:status|error))?|status(?:\s+code)?)\s*[:=]?\s*429\b|^\s*429\b|\btoo many requests\b/i.test(reason)) {
            var retry = Math.max(1, Math.min(3600, Number(value && value.retry_after_seconds) || Math.ceil(Number(value && value.retryAfterMs) / 1000) || 30));
            return new Error('rate_limited retry_after_seconds=' + retry + ' ' + message);
          }
          if (value && value.needsVerification === true || /\bverification[ _-]*required\b/i.test(reason))
            return new Error('Verification required');
          return value instanceof Error ? value : new Error(message);
        }
        function _sfStopQualityFallback(error) {
          var reason = [error && error.error_type, error && error.code, error && error.error,
            error && error.error_message, error && error.message, error && error.name, String(error)].join(' ');
          return error && (error.needsVerification === true || error.cancelled === true || error.canceled === true ||
              Number(error.statusCode) === 429 || String(error.code) === '429')
            || /\brate[ _-]*limit(?:ed)?(?:\b|_)|\b(?:http(?:\s+(?:status|error))?|status(?:\s+code)?)\s*[:=]?\s*429\b|^\s*429\b|\btoo many requests\b|\b(?:verify|verification)[ _-]*required\b|\b(?:cancel(?:led|ed|lation)?|AbortError)\b|\b(?:not[ _-]*found|track[ _-]+unavailable)\b|\bHTTP\s*[:=]?\s*(?:404|410)\b/i.test(reason);
        }
        function _sfQualitySelection(request) {
          var selection = _sfQualitySelections[request.requestedQuality] || _sfQualitySelections.Any;
          return request.prepareForStreaming && selection.streaming
            ? { id: selection.streaming, fallback: selection.id, streamingDowngrade: true } : selection;
        }
        var _allstarrInitializedSettings = null;
        function _allstarrInitialize(settings) {
          var fingerprint = JSON.stringify(settings);
          if (fingerprint === _allstarrInitializedSettings) return true;
          var result = _spotiflacExtension.initialize(settings);
          _allstarrInitializedSettings = fingerprint;
          return result;
        }
        var _sfTrackContext = null;
        function _allstarrPrepareInvocation(accountContext) {
          // A check that its time limit stopped never reached its own clean-up.
          if (_sfProbeRestore) _sfProbeRestore();
          var settings = {};
          var defaults = _allstarrDefaultSettings || {};
          for (var defaultKey in defaults) if (Object.prototype.hasOwnProperty.call(defaults, defaultKey)) settings[defaultKey] = defaults[defaultKey];
          var keys = _allstarrSettingKeys || [];
          for (var i = 0; i < keys.length; i++) {
            var value = host.SettingGet(keys[i]);
            if (value === null || value === undefined) continue;
            try { settings[keys[i]] = JSON.parse(String(value)); }
            catch (_) { settings[keys[i]] = String(value); }
          }
          var context = JSON.stringify([accountContext, settings]);
          if (context !== _sfTrackContext) {
            _sfKnownTracks = Object.create(null); _sfKnownTrackOrder = [];
            _sfPrepared = Object.create(null); _sfPreparedOrder = [];
            _sfArtistAnswers = {}; _sfArtistAnswerOrder = [];
            if (_sfTrackContext !== null || accountContext != null) _allstarrInitializedSettings = null;
            _sfTrackContext = context;
          }
          if (_spotiflacExtension && typeof _spotiflacExtension.initialize === 'function') _allstarrInitialize(settings);
        }
        function _sfArray(value) {
          if (Array.isArray(value)) return value;
          if (!value) return [];
          return value.items || value.tracks || value.results || [];
        }
        function _sfFirst(value, names) {
          for (var i = 0; value && i < names.length; i++) {
            var item = value[names[i]];
            if (item !== null && item !== undefined && item !== '') return item;
          }
          return null;
        }
        function _sfPositive(value) {
          var number = Number(value);
          return isFinite(number) && number > 0 ? number : null;
        }
        function _sfArtwork(value) {
          if (!value) return null;
          var selected = null, largest = -1;
          function consider(image) {
            if (!image) return;
            if (Array.isArray(image)) { image.forEach(consider); return; }
            var url = typeof image === 'object' ? image.url || image.src : image;
            if (!url) return;
            var width = _sfPositive(image.width), height = _sfPositive(image.height);
            var area = width && height ? width * height : 0;
            if (area > largest) { selected = String(url); largest = area; }
          }
          ['coverArtUrlLarge','cover_art_url_large','cover_xl','cover_big','artworkUrl','artwork_url',
            'coverArtUrl','cover_art_url','cover_url','coverUrl','cover_art','image_url','imageUrl','cover','images','image','artwork'].forEach(function(key) { consider(value[key]); });
          return selected || (value.album && typeof value.album === 'object' ? _sfArtwork(value.album) : null);
        }
        function _sfCredits(value, fallbackId) {
          if (!Array.isArray(value)) value = value && typeof value === 'object' ? [value] : String(value || '').split(',');
          var ids = Array.isArray(fallbackId) ? fallbackId : String(fallbackId || '').split(',');
          return value.map(function(item, index) {
            return item && typeof item === 'object'
              ? { name: String(item.name || item.title || '').trim(), id: _sfFirst(item, ['id','artist_id','artistId','browse_id','browseId']) }
              : { name: String(item || '').trim(), id: ids[index] ? String(ids[index]).trim() : null };
          }).filter(function(item) { return item.name; });
        }
        function _sfArtists(value) {
          return _sfCredits(value.artists || value.artist || [], _sfFirst(value, ['artist_ids','artistIds','artist_id','artistId']));
        }
        function _sfProviderIds(value) {
          var result = Object.assign({}, value.providerIds || value.provider_ids || {});
          ['spotify','tidal','qobuz','deezer'].forEach(function(provider) {
            var id = _sfFirst(value, [provider + '_id', provider + 'Id']);
            if (id !== null && (provider !== 'spotify' || String(id).indexOf(':') < 0)) result[provider] = String(id);
          });
          return result;
        }
        function _sfContributors(value) {
          var result = [], source = value.contributors || value.credits || [];
          if (!Array.isArray(source)) source = [];
          source.forEach(function(person) {
            if (typeof person === 'string') result.push(person);
            else if (person && typeof person === 'object') {
              var name = person.name || person.artist && person.artist.name;
              var role = person.role || person.type;
              if (name) result.push(role ? String(role).toLowerCase() + ': ' + name : String(name));
            }
          });
          ['lyricist','producer'].forEach(function(role) {
            var names = value[role];
            if (!Array.isArray(names)) names = names ? [names] : [];
            names.forEach(function(name) { if (typeof name === 'string') result.push(role + ': ' + name); });
          });
          return result;
        }
        function _sfGenres(value) {
          var genres = value.genres || value.genreNames || [];
          if (!Array.isArray(genres)) genres = genres.data || [genres];
          return genres.map(function(item) { return typeof item === 'object' ? item.name : item; })
            .filter(function(item) { return typeof item === 'string' && item.trim(); });
        }
        function _sfMedia(value) {
          var source = value.media || {}, container = _sfFirst(source, ['container']) || value.container,
            codec = _sfFirst(source, ['codec']) || value.codec;
          var bitrate = _sfPositive(_sfFirst(source, ['bitrate']) || value.bitrate);
          var sampleRate = _sfPositive(_sfFirst(source, ['sampleRate','sample_rate']) || _sfFirst(value, ['sampleRate','sample_rate']));
          var bitDepth = _sfPositive(_sfFirst(source, ['bitDepth','bit_depth']) || _sfFirst(value, ['bitDepth','bit_depth']));
          var channels = _sfPositive(source.channels || value.channels);
          if (!container && !codec && !bitrate && !sampleRate && !bitDepth && !channels) return null;
          container = container ? String(container).toLowerCase() : 'unknown';
          codec = codec ? String(codec).toLowerCase() : 'unknown';
          var types = {flac:'audio/flac',mp3:'audio/mpeg',m4a:'audio/mp4',mp4:'audio/mp4',ogg:'audio/ogg',opus:'audio/ogg',aac:'audio/aac',wav:'audio/wav'};
          return {mimeType:_sfFirst(source, ['mimeType','mime_type']) || types[container] || 'application/octet-stream',
            container:container,codec:codec,bitrate:bitrate,sampleRate:sampleRate,bitDepth:bitDepth,channels:channels};
        }
        function _sfReplayGain(value) {
          var source = value.replayGain || value.replay_gain || value;
          function number(names, peak) {
            var raw = _sfFirst(source, names);
            if (raw === null) return null;
            var result = Number(raw);
            return isFinite(result) && (!peak || result >= 0) ? result : null;
          }
          var gain = {trackGain:number(['trackGain','track_gain','replaygain_track_gain'],false),
            albumGain:number(['albumGain','album_gain','replaygain_album_gain'],false),
            trackPeak:number(['trackPeak','track_peak','replaygain_track_peak'],true),
            albumPeak:number(['albumPeak','album_peak','replaygain_album_peak'],true)};
          return Object.keys(gain).some(function(key) { return gain[key] !== null; }) ? gain : null;
        }
        function _sfTrack(value) {
          value = value && (value.track || value) || {};
          var album = value.album && typeof value.album === 'object' ? value.album : {};
          var genres = _sfGenres(value), albumArtists = _sfCredits(value.albumArtists || value.album_artists || value.album_artist || value.albumArtist || album.artists || album.artist || []);
          var albumId = _sfFirst(value, ['album_id','albumId']) || album.id || album.browse_id || album.browseId || null;
          var explicit = _sfFirst(value, ['isExplicit','is_explicit','explicit']);
          var lyrics = _sfFirst(value, ['explicitContentLyrics','explicit_content_lyrics']);
          return {
            id: String(_sfFirst(value, ['id','track_id','trackId']) || ''),
            title: String(value.name || value.title || '').trim(),
            artists: _sfArtists(value),
            albumId: albumId == null ? null : String(albumId),
            albumTitle: String(value.album_name || value.albumTitle || value.album_title || album.name || album.title || (typeof value.album === 'string' ? value.album : '')).trim() || null,
            durationMs: _sfPositive(_sfFirst(value, ['duration_ms','durationMs'])),
            spotify_id: value.spotify_id, tidal_id: value.tidal_id, qobuz_id: value.qobuz_id, deezer_id: value.deezer_id,
            providerIds: _sfProviderIds(value),
            isrc: value.isrc ? String(value.isrc) : null,
            isExplicit: explicit == null ? null : Boolean(explicit),
            artworkUrl: _sfArtwork(value),
            trackNumber: _sfPositive(_sfFirst(value, ['trackNumber','track_number'])),
            discNumber: _sfPositive(_sfFirst(value, ['discNumber','disc_number'])),
            totalTracks: _sfPositive(_sfFirst(value, ['totalTracks','total_tracks'])),
            totalDiscs: _sfPositive(_sfFirst(value, ['totalDiscs','total_discs'])),
            year: _sfPositive(value.year), genre: value.genre || genres[0] || null, genres: genres,
            bpm: _sfPositive(value.bpm), spotifyId: _sfFirst(value, ['spotifyId','spotify_id']),
            releaseDate: _sfFirst(value, ['releaseDate','release_date']),
            albumArtist: _sfFirst(value, ['albumArtist','album_artist']) || (albumArtists[0] && albumArtists[0].name) || null,
            albumArtists: albumArtists, composer: value.composer || null, label: value.label || null,
            copyright: value.copyright || null, contributors: _sfContributors(value),
            explicitContentLyrics: lyrics == null ? null : Number(lyrics),
            bitrate: _sfPositive(value.bitrate), upc: value.upc ? String(value.upc) : null,
            musicalKey: _sfFirst(value, ['musicalKey','musical_key']), notes: value.notes || value.description || value.comment || null,
            media: _sfMedia(value), size: _sfPositive(_sfFirst(value, ['size','size_bytes','sizeBytes'])),
            replayGain: _sfReplayGain(value), snapshotVersion: _sfFirst(value, ['snapshotVersion','snapshot_version'])
          };
        }
        // Kept as text: hundreds of tracks as objects take several times as much memory.
        var _sfKnownTracks = Object.create(null);
        var _sfKnownTrackOrder = [];
        function _sfKnownTrack(id) {
          var known = _sfKnownTracks[id];
          return known ? JSON.parse(known.json) : null;
        }
        function _sfRememberTrack(track, raw, enriched) {
          if (!track || !track.id || !raw) return track;
          var id = String(track.id);
          var known = _sfKnownTracks[id];
          if (known && known.enriched && !enriched) return _sfTrack(JSON.parse(known.json));
          var json;
          try { json = JSON.stringify(raw.track || raw); } catch (_) { return track; }
          if (!known) _sfKnownTrackOrder.push(id);
          _sfKnownTracks[id] = { json: json, enriched: enriched === true };
          while (_sfKnownTrackOrder.length > 512) delete _sfKnownTracks[_sfKnownTrackOrder.shift()];
          return track;
        }
        function _sfTrackDetail(id) {
          var raw = _sfKnownTrack(id);
          if (raw && _sfKnownTracks[id].enriched) return _sfTrack(raw);
          if (!raw && typeof _spotiflacExtension.getTrack === 'function') {
            raw = _spotiflacExtension.getTrack(id);
            raw = raw && (raw.track || raw);
          }
          if (!raw) {
            _sfSearch({ query: id, page: { limit: 10 } }, 'tracks', _sfTrack);
            raw = _sfKnownTrack(id);
          }
          if (!raw) return null;
          var original = raw;
          if (typeof _spotiflacExtension.enrichTrack === 'function') {
            try {
              var candidate = _spotiflacExtension.enrichTrack(Object.assign({}, raw));
              candidate = candidate && (candidate.track || candidate);
              if (candidate && String(candidate.id || candidate.track_id || '') === id) raw = Object.assign({}, original, candidate);
            } catch (_) {}
          }
          return _sfRememberTrack(_sfTrack(raw), raw, true);
        }
        var _sfPrepared = Object.create(null);
        var _sfPreparedOrder = [];
        function _sfForgetPrepared(sourceId) {
          _sfPreparedOrder = _sfPreparedOrder.filter(function(id) {
            if (_sfPrepared[id].sourceId !== String(sourceId)) return true;
            delete _sfPrepared[id];
            return false;
          });
        }
        function _sfRememberPrepared(sourceId, trackId, context) {
          var id = String(trackId || '');
          if (!id) return;
          if (!context || typeof context !== 'object' || Array.isArray(context)) return;
          var json;
          try { json = JSON.stringify(context); } catch (error) { return; }
          if (!json || json.length > 262144) return;
          if (!Object.prototype.hasOwnProperty.call(_sfPrepared, id)) _sfPreparedOrder.push(id);
          _sfPrepared[id] = { json: json, at: Date.now(), sourceId: String(sourceId) };
          while (_sfPreparedOrder.length > 256) delete _sfPrepared[_sfPreparedOrder.shift()];
        }
        function _sfPreparedFor(trackId, sourceId) {
          var entry = _sfPrepared[String(trackId || '')];
          if (!entry || entry.sourceId !== String(sourceId) || Date.now() - entry.at > 900000) return {};
          try { return JSON.parse(entry.json); } catch (error) { return {}; }
        }
        function _sfPreparedIdFor(sourceId) {
          return Object.keys(_sfPrepared).filter(function(id) {
            var entry = _sfPrepared[id];
            return entry.sourceId === String(sourceId) && Date.now() - entry.at <= 900000;
          })[0];
        }
        function _sfDownloadTrack(request) {
          if (request.track && typeof request.track === 'object') return request.track;
          var track = null;
          try {
            if (typeof _spotiflacExtension.getTrack === 'function') track = _spotiflacExtension.getTrack(request.trackId);
          } catch (_) {}
          var known = track ? null : _sfKnownTrack(String(request.trackId));
          track = track || (known && _sfTrack(known)) || {};
          return Object.assign({}, track, { id: track.id || request.trackId, name: track.name || track.title || '',
            duration_ms: Number(track.duration_ms || track.durationMs || 0) });
        }
        function _sfAvailabilityOptions(request, track) {
          var selection = _sfQualitySelection(request);
          var options = { requestedQuality: request.requestedQuality, quality: selection.id, track: track, duration_ms: track.duration_ms };
          options.spotify_id = String(track.spotify_id || '').trim();
          ['tidal', 'qobuz', 'deezer'].forEach(function(provider) {
            var key = provider + '_id';
            options[key] = String(track[key] || '').trim();
            var prefix = provider + ':';
            var id = String(request.trackId || '').trim();
            if (!options[key] && id.toLowerCase().indexOf(prefix) === 0) options[key] = id.substring(prefix.length);
          });
          if (!request.resolveRecording && !options.spotify_id && !options.tidal_id && !options.qobuz_id && !options.deezer_id)
            options.spotify_id = String(request.trackId || '').trim();
          return options;
        }
        function _sfPreferredTrackId(options, explicit, sourceId) {
          explicit = String(explicit || '').trim();
          if (explicit) return explicit;
          var spotifyId = options.spotify_id || String(sourceId || '').trim();
          var replaces = (_sfManifest.capabilities || {}).replacesBuiltInProviders;
          replaces = Array.isArray(replaces) ? replaces.filter(function(value) { return typeof value === 'string'; })
            .map(function(value) { return value.trim().toLowerCase(); }) : [];
          var providers = ['tidal', 'qobuz', 'deezer', 'spotify'];
          for (var i = 0; i < providers.length; i++) {
            var provider = providers[i];
            if (replaces.indexOf(provider) < 0) continue;
            var nativeId = options[provider + '_id'];
            if (provider !== 'spotify' && nativeId) return nativeId;
            var id = spotifyId;
            if (id) {
              var prefix = provider + ':';
              return id.toLowerCase().indexOf(prefix) === 0 ? id.substring(prefix.length) : id;
            }
          }
          return spotifyId || options.tidal_id || options.qobuz_id || options.deezer_id || '';
        }
        function _sfCheckAvailability(request, options) {
          var track = options.track;
          var artists = _sfArtists(track).map(function(item) { return item.name; }).join(', ');
          _sfForgetPrepared(request.trackId);
          var result = _spotiflacExtension.checkAvailability(track.isrc || '', track.name || '', artists, options);
          if (result && result.available !== false) {
            var id = _sfPreferredTrackId(options, result.track_id, request.trackId);
            var context = result.prepared_context || result.preparedContext;
            if (!context || typeof context !== 'object' || Array.isArray(context)) context = {};
            _sfRememberPrepared(request.trackId, id, Object.assign({}, context, { host_track: track }));
            if (request.resolveRecording) _sfRememberPrepared(id, id, Object.assign({}, context, { host_track: track }));
          }
          return result;
        }
        function _sfDownloadOptions(request, trackId, track) {
          var prepared = _sfPreparedFor(trackId, request.trackId);
          prepared.host_track = track || prepared.host_track || _sfDownloadTrack(request);
          return { preparedContext: prepared, resolutionTimeoutMs: utils.getResolutionRemainingMs() };
        }
        function _sfProbeServiceHealth() {
          var started = Date.now();
          var endpoints = (_sfManifest.serviceHealth || []).filter(function(item) {
            return item && /^https:\/\//i.test(String(item.url || '')) && /^(GET|HEAD)$/i.test(String(item.method || 'GET'));
          }).slice(0, 16);
          var status = endpoints.length === (_sfManifest.serviceHealth || []).length ? 'Healthy' : 'Unavailable';
          var safeCode = null;
          for (var i = 0; i < endpoints.length; i++) {
            var endpoint = endpoints[i];
            var response = null;
            try { response = http.request(endpoint.url, { method: String(endpoint.method || 'GET').toUpperCase() }); }
            catch (_) {}
            var code = response && Number(response.statusCode || response.status || 0);
            if (!(code >= 200 && code < 300)) {
              if (code === 429) safeCode = 'rate-limited';
              if (endpoint.required !== false) status = 'Unavailable';
              else if (status === 'Healthy') status = 'Degraded';
            }
          }
          return { status: endpoints.length ? status : 'Unavailable', observedAt: new Date().toISOString(),
            latencyMs: Math.max(0, Date.now() - started), safeCode: endpoints.length && status === 'Healthy' ? null : safeCode || 'service_unavailable' };
        }
        function _sfProbeDownload() {
          var result = _sfProbeServiceHealth();
          if (result.status === 'Healthy' || !(_sfManifest.serviceHealth || []).length) {
            result.status = 'Healthy';
            result.safeCode = 'download-not-verified';
          }
          return result;
        }
        function _sfProbeFailure(value) {
          var detail = value && (value.error_type || value.message || value.error || value.code) || value || '';
          var status = Number(value && (value.upstreamStatusCode || value.statusCode || value.status) || 0);
          if (!(status >= 400 && status <= 599) && detail && typeof detail === 'object')
            status = Number(detail.statusCode || detail.status || detail.code || 0);
          var reason = String(detail && typeof detail === 'object' ? detail.error_type || detail.message || detail.error || detail.code || '' : detail);
          if (status === 429 || /\brate[ _-]*limit(?:ed)?\b|\b429\b/i.test(reason)) return 'rate-limited';
          if (status === 401 || /\b401\b|authentication[ _-]*required/i.test(reason)) return 'authentication-required';
          if (status === 403 || /\b403\b|access[ _-]*denied/i.test(reason)) return 'access-denied';
          if (status >= 500) return status === 504 ? 'timeout' : 'service_unavailable';
          if (/(?:track|recording|song|sample).{0,60}(?:unavailable|removed|not[ _-]*(?:available|playable))|^(?:unavailable|removed|not[ _-]*available)$/i.test(reason)) return 'sample-unavailable';
          if (status === 404 || status === 410 || /\b(?:404|410)\b|not[ _-]*found|no[ _-]*(?:data|results)/i.test(reason)) return 'not-found';
          if (status === 408 || /timeout|timed[ _-]*out|deadline/i.test(reason)) return 'timeout';
          if (/verification[ _-]*required/i.test(reason) || value && value.needsVerification === true) return 'verification-required';
          return 'service_unavailable';
        }
        function _sfProbePayloadFailure(value) {
          return value && (value.error || value.error_type || value.success === false ||
            Number(value.upstreamStatusCode || value.statusCode || 0) >= 400) ? _sfProbeFailure(value) : null;
        }
        var _sfProbeSampleId = null;
        // Puts back the request functions a check has limited. The engine stops a call that runs out of time without
        // running the script's finally blocks, so the next call does it; otherwise every later request of this source
        // would be refused as one request too many for a check.
        var _sfProbeRestore = null;
        function _sfProbeCatalog(check) {
          if (_sfProbeRestore) _sfProbeRestore();
          _sfProbeSampleId = null;
          var started = Date.now(), requests = 0, exceeded = false, failure = null, sourceFailure = null, failureSamples = [];
          function rememberFailure(reason) {
            if (reason === 'not-found' || reason === 'sample-unavailable') return;
            sourceFailure = sourceFailure || reason;
            if (_sfProbeSampleId && failureSamples.indexOf(_sfProbeSampleId) < 0) failureSamples.push(_sfProbeSampleId);
          }
          var originals = {}, originalFetch = globalThis.fetch;
          function bounded(method, receiver, args) {
            if (++requests > 8 || Date.now() - started >= 20000) {
              exceeded = true;
              throw new Error('Probe request limit exceeded');
            }
            try {
              var response = method.apply(receiver, args);
              var status = Number(response && (response.statusCode || response.status) || 0);
              if (!(status >= 200 && status < 300)) { failure = _sfProbeFailure(response); rememberFailure(failure); }
              return response;
            } catch (error) {
              failure = _sfProbeFailure(error);
              rememberFailure(failure);
              throw error;
            }
          }
          ['get', 'post', 'put', 'delete', 'patch', 'request'].forEach(function(name) {
            originals[name] = http[name];
            http[name] = function() { return bounded(originals[name], http, arguments); };
          });
          globalThis.fetch = function() { return bounded(originalFetch, globalThis, arguments); };
          _sfProbeRestore = function() {
            Object.keys(originals).forEach(function(name) { http[name] = originals[name]; });
            globalThis.fetch = originalFetch;
            _sfProbeRestore = null;
          };
          var reason;
          try { reason = check(rememberFailure); }
          catch (error) { reason = failure || _sfProbeFailure(error); }
          finally { _sfProbeRestore(); }
          if (exceeded) reason = 'probe-limit-exceeded';
          else if (reason && (sourceFailure || failure)) reason = sourceFailure || failure;
          return { status: reason ? 'Unavailable' : 'Healthy', observedAt: new Date().toISOString(),
            latencyMs: Math.max(0, Date.now() - started), safeCode: reason || null, sampleId: _sfProbeSampleId, failureSampleIds: failureSamples, catalogSample: true };
        }
        function _sfProbeMetadata(request) {
          if (typeof _spotiflacExtension.searchTracks !== 'function' && typeof _spotiflacExtension.customSearch !== 'function')
            return _sfProbeServiceHealth();
          return _sfProbeCatalog(function() {
            var items = _sfSearch({ query: request && request.sampleQuery || 'music', page: { limit: 1 } }, 'tracks', _sfTrack).items;
            if (!items.length) return 'metadata-not-found';
            _sfProbeSampleId = items[0].id;
            var raw = typeof _spotiflacExtension.getTrack === 'function' ? _spotiflacExtension.getTrack(items[0].id) : items[0];
            if (!raw) return 'sample-unavailable';
            var failure = _sfProbePayloadFailure(raw);
            if (failure) return failure;
            var track = _sfTrack(raw);
            return track && track.id === items[0].id && track.title ? null : 'metadata-invalid';
          });
        }
        function _sfProbePlaylist(request) {
          var hosts = (_sfManifest.permissions || {}).network || [];
          var melon = hosts.some(function(host) { return /^(?:www\.)?melon\.com$/i.test(String(host)); });
          if (!melon && typeof _spotiflacExtension.searchPlaylists !== 'function' && typeof _spotiflacExtension.customSearch !== 'function')
            return _sfProbeServiceHealth();
          return _sfProbeCatalog(function(rememberFailure) {
            var samples = [];
            if (request && request.sampleId) samples = [String(request.sampleId)];
            else if (melon) {
              var response = http.get('https://www.melon.com/dj/djfind/djfind_inform.htm');
              var html = String(response && response.body || '');
              var pattern = /(?:plylstSeq[=:'"\s]+|goPlaylistDetail\(['"]?)([0-9]{5,12})/g;
              var match;
              while ((match = pattern.exec(html)) && samples.length < 8) samples.push(match[1]);
            } else {
              samples = _sfSearch({ query: request && request.sampleQuery || 'hits', page: { limit: 3 } }, 'playlists', _sfPlaylist)
                .items.map(function(item) { return item.id; });
            }
            if (!samples.length) return 'sample-unavailable';
            for (var i = 0; i < samples.length; i++) {
              _sfProbeSampleId = samples[i];
              var raw;
              try { raw = _spotiflacExtension.getPlaylist(samples[i]); }
              catch (error) { rememberFailure(_sfProbeFailure(error)); continue; }
              if (!raw) continue;
              var failure = _sfProbePayloadFailure(raw);
              if (failure) { rememberFailure(failure); continue; }
              var playlist = raw.playlist || raw;
              var tracks = _sfArray(raw.tracks || playlist.tracks);
              if (!tracks.length) continue;
              if (playlist.id && tracks.some(function(value) {
                var track = _sfTrack(value); return track.id && track.title;
              })) return null;
            }
            return 'sample-unavailable';
          });
        }
        // What an extension calls a release says something only when it isn't "album", which they also use for not knowing.
        function _sfReleaseType(value, songs) {
          var type = String(_sfFirst(value, ['album_type','albumType']) || '').toLowerCase();
          if (type === 'ep') return 'ep';
          // Some services have no EPs and call them singles.
          return type === 'single' ? (songs > 3 ? 'ep' : 'single') : null;
        }
        function _sfAlbum(value) {
          value = value && (value.album || value) || {};
          var explicit = null;
          var explicitNames = ['isExplicit','is_explicit','explicit_lyrics','explicit'];
          for (var i = 0; i < explicitNames.length; i++) {
            if (typeof value[explicitNames[i]] === 'boolean') { explicit = value[explicitNames[i]]; break; }
          }
          if (explicit === null) {
            var rating = _sfFirst(value, ['contentRating','content_rating']);
            if (typeof rating === 'string') {
              rating = rating.toLowerCase();
              if (rating === 'explicit') explicit = true;
              else if (rating === 'clean' || rating === 'cleaned') explicit = false;
            }
          }
          var ids = _sfProviderIds(value);
          var source = String(value.provider_id || '').toLowerCase();
          var catalog = {'apple-music':'apple-musickit','apple-musickit':'apple-musickit',
            'deezer':'deezer','spotify':'spotify','spotify-web':'spotify','tidal':'tidal','tidal-web':'tidal','qobuz':'qobuz'}[source];
          if (catalog && value.id) {
            var nativeId = String(value.id), prefix = catalog + ':';
            if (nativeId.indexOf(prefix) === 0) nativeId = nativeId.substring(prefix.length);
            ids[catalog] = nativeId;
          }
          var songs = _sfPositive(_sfFirst(value, ['trackCount','total_tracks','tracks_count']) || (value.tracks && value.tracks.length));
          return { id: String(value.id || ''), title: String(value.name || value.title || '').trim(), artists: _sfArtists(value),
            trackCount: songs, releaseType: _sfReleaseType(value, songs),
            artworkUrl: _sfArtwork(value), snapshotVersion: _sfFirst(value, ['snapshotVersion','snapshot_version']),
            year: _sfPositive(value.year), releaseDate: _sfFirst(value, ['releaseDate','release_date']),
            genre: value.genre || _sfGenres(value)[0] || null, label: value.label || null, notes: value.notes || value.description || null,
            providerIds: ids, lastFmUrl: _sfFirst(value, ['lastFmUrl','last_fm_url']),
            isExplicit: explicit, upc: _sfFirst(value, ['upc']) || _sfFirst(value.external_ids, ['upc']),
            edition: _sfFirst(value, ['edition','album_version']),
            tracks: _sfArray(value.tracks).map(_sfTrack) };
        }
        function _sfArtist(value) {
          value = value && (value.artist || value) || {};
          return { id: String(value.id || ''), name: String(value.name || value.title || '').trim(), artworkUrl: _sfArtwork(value),
            snapshotVersion: _sfFirst(value, ['snapshotVersion','snapshot_version']), biography: value.biography || value.description || null,
            providerIds: _sfProviderIds(value), lastFmUrl: _sfFirst(value, ['lastFmUrl','last_fm_url']), genres: _sfGenres(value) };
        }
        // SpotiFLAC's getArtist answers with the artist's albums and top tracks too, so one answer serves all three reads.
        var _sfArtistAnswers = {}, _sfArtistAnswerOrder = [];
        function _sfRawArtist(id) {
          id = String(id);
          var known = _sfArtistAnswers[id];
          if (known && Date.now() - known.at < 60000) return known.value;
          // Whole artists are large, so the ones whose minute is over go before the next is kept.
          _sfArtistAnswerOrder = _sfArtistAnswerOrder.filter(function(other) {
            if (Date.now() - _sfArtistAnswers[other].at < 60000) return true;
            delete _sfArtistAnswers[other];
            return false;
          });
          var value = typeof _spotiflacExtension.getArtist === 'function' ? _spotiflacExtension.getArtist(id) : null;
          if (!value) return null;
          if (!Object.prototype.hasOwnProperty.call(_sfArtistAnswers, id)) _sfArtistAnswerOrder.push(id);
          _sfArtistAnswers[id] = { at: Date.now(), value: value };
          while (_sfArtistAnswerOrder.length > 32) delete _sfArtistAnswers[_sfArtistAnswerOrder.shift()];
          return value;
        }
        // An artist's releases: a service's page also has playlists the artist is on, and its line "Single • 2005" can
        // come back with the year for the artist.
        function _sfIsRelease(item) {
          return !/^(playlist|artist)$/i.test(String(item && (item.item_type || item.album_type || item.type) || ''));
        }
        function _sfArtistRelease(item) {
          var credit = String(item && item.artists || '').trim();
          if (!/^(19|20)[0-9]{2}$/.test(credit)) return _sfAlbum(item);
          return _sfAlbum(Object.assign({}, item, { artists: null, artist: null, year: item.year || Number(credit) }));
        }
        function _sfArtistPage(request, names, mapper, listed) {
          var raw = _sfRawArtist(request.id) || {};
          var artist = _sfArtist(raw);
          var all = [];
          [raw, raw.artist || {}].forEach(function(source) {
            names.forEach(function(name) { if (all.length === 0 && source[name]) all = _sfArray(source[name]); });
          });
          if (listed) all = all.filter(listed);
          var offset = Math.max(0, Number(request.page && request.page.cursor) || 0);
          var limit = request.page && request.page.limit || 50;
          // Items listed under an artist often leave the artist out; they are that artist's.
          var items = all.slice(offset, offset + limit).map(function(item) {
            var mapped = mapper(item);
            if (mapped && (!mapped.artists || mapped.artists.length === 0) && artist.name) mapped.artists = [{ id: artist.id || null, name: artist.name }];
            return mapped;
          }).filter(function(item) { return item && item.id; });
          return { items: items, nextCursor: offset + limit < all.length ? String(offset + limit) : null, isPartial: false, snapshotVersion: null };
        }
        function _sfSearchFilter(filter) {
          var declared = (_sfManifest.searchBehavior || {}).filters;
          var singular = filter.replace(/s$/, '');
          if (!Array.isArray(declared)) return singular;
          var candidates = filter === 'tracks' ? [filter, singular, 'songs', 'song'] : [filter, singular];
          for (var i = 0; i < candidates.length; i++) {
            if (declared.some(function(item) { return item && item.id === candidates[i]; })) return candidates[i];
          }
          return singular;
        }
        function _sfSearch(request, filter, mapper) {
          // As in SpotiFLAC-Mobile: typed search hooks take (query, limit) and return {tracks|albums|artists}; customSearch takes options.
          var typed = _spotiflacExtension['search' + filter.charAt(0).toUpperCase() + filter.slice(1)];
          var limit = request.page && request.page.limit || 20;
          var result;
          if (typeof typed === 'function') {
            result = typed.call(_spotiflacExtension, request.query || '', limit);
            if (result && !Array.isArray(result) && Array.isArray(result[filter])) result = result[filter];
          } else if (typeof _spotiflacExtension.customSearch === 'function') {
            result = _spotiflacExtension.customSearch(request.query || '', { limit: limit, filter: _sfSearchFilter(filter) });
          } else return { items: [], isPartial: false };
          // Typed hooks may delegate to an unfiltered customSearch, so results are always filtered by type ("song" counts as a track).
          var singular = filter.replace(/s$/, '');
          var items = _sfArray(result).filter(function(item) {
            var type = String(item.item_type || item.type || '').toLowerCase();
            return !type || type === filter || type === singular || (singular === 'track' && (type === 'song' || type === 'songs'));
          }).map(function(item) {
            var mapped = mapper(item);
            return filter === 'tracks' ? _sfRememberTrack(mapped, item) : mapped;
          }).filter(function(item) { return item.id; });
          return { items: items, nextCursor: null, isPartial: false, snapshotVersion: null };
        }
        function _sfPlaylist(value) {
          value = value && (value.playlist || value) || {};
          return { id: String(value.id || ''), name: String(value.name || value.title || '').trim(),
            owner: { providerUserId: String(value.owner_id || value.owner || 'spotiflac'), displayName: String(value.owner_name || value.owner || 'SpotiFLAC') },
            sourceRevision: String(value.revision || value.snapshot_id || '1'), description: value.description ? String(value.description) : null, artworkUrl: _sfArtwork(value),
            trackCount: Number(value.total_tracks || (value.tracks && value.tracks.length) || 0), sourceETag: null };
        }
        _registeredExtension = {
          initialize: function(settings) { return typeof _spotiflacExtension.initialize === 'function' ? _allstarrInitialize(settings || {}) : true; },
          cleanup: function() { return typeof _spotiflacExtension.cleanup === 'function' ? _spotiflacExtension.cleanup() : true; },
          probeMetadata: _sfProbeMetadata,
          probePlaylist: _sfProbePlaylist,
          probeStreaming: _sfProbeServiceHealth,
          probeDownload: _sfProbeDownload,
          probeIntelligence: _sfProbeServiceHealth,
          handleUrl: function(request) {
            return typeof _spotiflacExtension.handleUrl === 'function' ? _spotiflacExtension.handleUrl(request.url) : null;
          },
          searchTracks: function(request) { return _sfSearch(request, 'tracks', _sfTrack); },
          getTrack: function(request) {
            return _sfTrackDetail(String(request.id));
          },
          searchAlbums: function(request) { return _sfSearch(request, 'albums', _sfAlbum); },
          getAlbum: function(request) { return _sfAlbum(typeof _spotiflacExtension.getAlbum === 'function' ? _spotiflacExtension.getAlbum(request.id) : null); },
          searchArtists: function(request) { return _sfSearch(request, 'artists', _sfArtist); },
          getArtist: function(request) { return _sfArtist(_sfRawArtist(request.id)); },
          getArtistAlbums: function(request) { return _sfArtistPage(request, ['albums', 'releases'], _sfArtistRelease, _sfIsRelease); },
          getArtistTracks: function(request) {
            return _sfArtistPage(request, ['top_tracks', 'topTracks'], function(item) { return _sfRememberTrack(_sfTrack(item), item); });
          },
          searchPlaylists: function(request) { return _sfSearch(request, 'playlists', _sfPlaylist); },
          getPlaylistTracks: function(request) {
            var raw;
            var scheme = String(request.playlistId).match(/^([a-z][a-z0-9+.-]*:)/i);
            var urlPatterns = (_sfManifest.urlHandler || {}).patterns || (_sfManifest.capabilities || {}).urlPatterns || [];
            var declaredScheme = scheme && urlPatterns.some(function(pattern) { return String(pattern).toLowerCase() === scheme[1].toLowerCase(); });
            if (typeof _spotiflacExtension.handleUrl === 'function' && (/^https?:\/\//i.test(String(request.playlistId)) || declaredScheme)) {
              var resolved = typeof _spotiflacExtension.handleUrl === 'function' ? _spotiflacExtension.handleUrl(request.playlistId) : null;
              if (!resolved || resolved.success === false || resolved.type !== 'playlist') throw new Error('The link does not contain a playlist');
              raw = Object.assign({}, resolved.playlist || resolved);
              raw.id = request.playlistId;
              raw.tracks = resolved.tracks || raw.tracks || [];
            } else {
              raw = typeof _spotiflacExtension.getPlaylist === 'function' ? _spotiflacExtension.getPlaylist(request.playlistId) : null;
              // The page names the playlist that was asked for: an extension may answer with its own form of the id
              // ("deezer:123" for "123"), and a page about another playlist is refused.
              if (raw && raw.playlist) raw = Object.assign({}, raw, { playlist: Object.assign({}, raw.playlist, { id: request.playlistId }) });
              else if (raw) raw = Object.assign({}, raw, { id: request.playlistId });
            }
            var playlist = _sfPlaylist(raw);
            var tracks = _sfArray(raw && (raw.tracks || (raw.playlist && raw.playlist.tracks))).map(function(item, index) {
              var track = _sfTrack(item); return { position: index, trackId: track.id, canonicalRecordingId: null, metadata: track };
            });
            var offset = Number(request.page && request.page.cursor || 0);
            var limit = Number(request.page && request.page.limit || 100);
            if (!Number.isInteger(offset) || offset < 0) throw new Error('Invalid playlist cursor');
            var end = Math.min(offset + limit, tracks.length);
            return { playlist: playlist, tracks: { items: tracks.slice(offset, end), nextCursor: end < tracks.length ? String(end) : null,
              isPartial: end < tracks.length, snapshotVersion: playlist.sourceRevision } };
          },
          fetchLyrics: function(request) {
            if (typeof _spotiflacExtension.fetchLyrics !== 'function') return { availability: 'Unavailable', source: 'SpotiFLAC' };
            var track = null;
            var title = String(request.trackTitle || '');
            var artists = Array.isArray(request.artistNames) ? request.artistNames.join(', ') : '';
            var album = String(request.albumTitle || '');
            var duration = Number(request.durationSeconds || 0);
            if (!title && typeof _spotiflacExtension.getTrack === 'function') {
              track = _spotiflacExtension.getTrack(request.providerTrackId);
              if (track) {
                title = String(track.name || track.title || '');
                artists = _sfArtists(track).map(function(item) { return item.name; }).join(', ');
                album = String(track.album_name || '');
                duration = Number(track.duration_ms || 0) / 1000;
              }
            }
            if (!title) return { availability: 'Unavailable', source: 'SpotiFLAC' };
            var result = _spotiflacExtension.fetchLyrics(title, artists, album, duration);
            if (!result) return { availability: 'Unavailable', source: 'SpotiFLAC' };
            var lines = Array.isArray(result.lines) ? result.lines : [];
            var timed = lines.filter(function(line) {
              var start = Number(line && (line.startTimeMs !== undefined ? line.startTimeMs : line.start_time_ms));
              return isFinite(start) && start >= 0 && start < 86400000 && String(line.words || line.text || '').trim();
            }).map(function(line) {
              var milliseconds = Number(line.startTimeMs !== undefined ? line.startTimeMs : line.start_time_ms);
              var minutes = Math.floor(milliseconds / 60000);
              var seconds = Math.floor((milliseconds % 60000) / 1000);
              var hundredths = Math.floor((milliseconds % 1000) / 10);
              return '[' + String(minutes).padStart(2, '0') + ':' + String(seconds).padStart(2, '0') + '.' + String(hundredths).padStart(2, '0') + ']' + String(line.words || line.text || '').trim();
            }).join('\n');
            var plain = result.plainLyrics || result.plain_lyrics || result.lyrics || result.text || '';
            var content = timed || plain;
            var format = timed ? 'LineTimed' : 'PlainText';
            return content ? { availability: 'Available', source: String(result.provider || 'SpotiFLAC'), format: format, content: String(content), revision: null }
              : { availability: 'Unavailable', source: String(result.provider || 'SpotiFLAC') };
          },
          checkAvailability: function(request) {
            if (typeof _spotiflacExtension.download !== 'function') return { state: 'Incompatible', availableQualities: [] };
            if (typeof _spotiflacExtension.checkAvailability !== 'function') return { state: 'Available', availableQualities: ['Any'] };
            var options = _sfAvailabilityOptions(request, _sfDownloadTrack(request));
            var result = _sfCheckAvailability(request, options);
            if (request.prepareForStreaming && (!result || typeof result.available !== 'boolean')) return;
            return result && result.available !== false
              ? { state: 'Available', availableQualities: ['Any'], estimatedBytes: null,
                  trackId: _sfPreferredTrackId(options, result.track_id, request.resolveRecording ? '' : request.trackId) }
              : { state: 'Unavailable', availableQualities: [], estimatedBytes: null,
                  reason: result && /^[a-z][a-z0-9_]{0,99}$/.test(result.reason || '') ? result.reason : null };
          },
          getStreamLease: function() { return null; },
          probeStream: function(request) {
            var result = this.checkAvailability(request);
            return { available: result.state === 'Available', observedAt: new Date().toISOString() };
          },
          download: function(request) {
            if (typeof _spotiflacExtension.download !== 'function') throw new Error('SpotiFLAC extension has no download hook');
            var safeId = String(request.trackId || 'track').replace(/[^A-Za-z0-9._-]/g, '_');
            var output = safeId + '.audio';
            var selection = _sfQualitySelection(request);
            var quality = selection.id;
            var trackId = _sfPreparedIdFor(request.trackId);
            var track;
            if (!trackId) {
              track = _sfDownloadTrack(request);
              var availabilityOptions = _sfAvailabilityOptions(request, track);
              var availability = null;
              if (typeof _spotiflacExtension.checkAvailability === 'function') {
                try { availability = _sfCheckAvailability(request, availabilityOptions); } catch (_) {}
              }
              var available = availability && availability.available !== false;
              trackId = _sfPreferredTrackId(availabilityOptions, available ? availability.track_id : '', request.trackId);
            }
            var result;
            try {
              host.PreparePatternedDownload(String(trackId));
              result = _spotiflacExtension.download(trackId, quality, output, function() {}, _sfDownloadOptions(request, trackId, track));
              if (result && result.success === false) throw result;
            } catch (error) {
              if (!selection.fallback || _sfStopQualityFallback(error) ||
                  utils.getResolutionRemainingMs() < (request.prepareForStreaming ? 1000 : 30000))
                throw _sfDownloadError(error);
              quality = selection.fallback;
              _sfForgetPrepared(request.trackId);
              track = track || _sfDownloadTrack(request);
              if (typeof _spotiflacExtension.checkAvailability === 'function') {
                var retryOptions = _sfAvailabilityOptions(request, track);
                retryOptions.quality = quality;
                try {
                  var retryAvailability = _sfCheckAvailability(request, retryOptions);
                  if (retryAvailability && retryAvailability.available !== false)
                    trackId = _sfPreferredTrackId(retryOptions, retryAvailability.track_id, trackId);
                } catch (_) {}
              }
              host.PreparePatternedDownload(String(trackId));
              result = _spotiflacExtension.download(trackId, quality, output, function() {}, _sfDownloadOptions(request, trackId, track));
            }
            if (!result || result.success === false) throw _sfDownloadError(result);
            var path = String(result.file_path || result.path || output);
            if (result.decryption || result.decryption_key || result.encrypted || result.needs_decryption || result.encryption_scheme || result.requires_container_conversion) {
              var metadata = track || (_sfPreparedFor(trackId, request.trackId) || {}).host_track || {};
              var processing = Object.assign({}, result, { duration_ms: result.duration_ms ||
                (result.duration ? Number(result.duration) * 1000 : metadata.duration_ms || metadata.durationMs || 0) });
              var processed = host.ProcessDownloadResult(path, JSON.stringify(processing));
              result.actual_extension = '.' + processed.container;
              result.output_extension = '.' + processed.container;
              result.audio_codec = processed.codec;
            }
            var oggCodec = host.WebmToOgg(path);
            if (oggCodec) {
              result.actual_extension = oggCodec === 'opus' ? '.opus' : '.ogg';
              result.audio_codec = oggCodec;
            }
            var extension = String(result.actual_extension || result.output_extension || path.substring(path.lastIndexOf('.')) || '.audio').toLowerCase();
            if (extension.charAt(0) !== '.') extension = '.' + extension;
            var artifactId = safeId + extension;
            var written = host.CommitFile(path, artifactId);
            var codec = String(result.audio_codec || (extension === '.m4a' ? 'aac' : extension.replace('.', '')) || 'unknown');
            var mime = extension === '.flac' ? 'audio/flac' : extension === '.m4a' ? 'audio/mp4' : extension === '.ogg' || extension === '.opus' ? 'audio/ogg' : 'audio/mpeg';
            return { artifactId: written.artifactId, sha256: written.sha256, sizeBytes: written.sizeBytes, verified: written.verified,
              quality: quality, qualityDowngradeReason: quality !== selection.id
                ? 'Using ' + quality + ' after ' + selection.id + ' download failed.'
                : selection.streamingDowngrade ? 'Streaming uses lossless for faster start' : null,
              media: { mimeType: mime, container: extension.replace('.', '') || 'audio', codec: codec,
                sampleRate: Number(result.sample_rate || 0) || null, bitDepth: Number(result.bit_depth || 0) || null } };
          }
        };
        """;
}
