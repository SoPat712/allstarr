using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace allstarr.Core.Extensions;

/// <summary>What a service's supporter sign-in (its Ko-fi or Patreon email) gives a connection.</summary>
/// <param name="Until">When the service ends it, if it said.</param>
/// <param name="Ended">It was active before and the service no longer grants it.</param>
/// <param name="Covers">The extensions this one sign-in serves.</param>
/// <param name="Email">The email it was made with, mostly hidden; null when none is kept.</param>
/// <param name="Code">The code the service was asked to send; null when none is awaited.</param>
public sealed record ExtensionSupporterAccess(bool Active, DateTimeOffset? Until, bool Ended, IReadOnlyList<string> Covers,
    string? Email = null, ExtensionSupporterCode? Code = null);

/// <summary>A one-time code on its way to a supporter's email.</summary>
/// <param name="ResendAt">From then on the service sends another one.</param>
public sealed record ExtensionSupporterCode(string Email, DateTimeOffset ResendAt);

/// <summary>The sign-in an extension shares, and the exact package it runs: a service lists the packages that may.</summary>
internal sealed record ExtensionSharedSignInUse(ExtensionSharedSignIn SignIn, string PackageSha256, string PackageVersion);

/// <summary>
/// Extensions of one service can share a sign-in: this server proves itself with a key of its own, and after one
/// verification the service's receipt signs the other extensions in. The key and the receipt stay with Allstarr;
/// extension scripts see neither. Adapted from Mornye (LGPL-3.0), rust_backend/crates/extensions/src/signed_session/device.rs.
/// </summary>
internal sealed class ExtensionSharedSignIn
{
    private const string Scheme = "MORNYE-V2-DEVICE-V1";
    internal const string HeaderPrefix = "x-mornye-device-";
    private readonly object _gate = new();
    private readonly string _path;
    private readonly IDataProtector _protector;
    private readonly TimeProvider _clock;
    private readonly string _basePath;
    private readonly string _namespace;
    private Saved? _saved;

    public ExtensionSharedSignIn(string directory, ExtensionSignedSessionConfig config, Guid? ownerUserId, IDataProtector protector, TimeProvider clock)
    {
        _protector = protector;
        _clock = clock;
        _basePath = config.BaseUrl.AbsolutePath.TrimEnd('/') is { Length: > 0 } path ? path : "/";
        _namespace = config.Namespace;
        var origin = config.BaseUrl.GetLeftPart(UriPartial.Authority);
        ListUri = new Uri(origin + "/.well-known/mornye-device-catalog.json");
        _path = Path.Combine(directory, Key(config, ownerUserId) + ".protected");
    }

    // One per service and owner, so a listener's own connection never signs in with the household's, or the other way round.
    internal static string Key(ExtensionSignedSessionConfig config, Guid? ownerUserId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{config.BaseUrl.GetLeftPart(UriPartial.Authority)}\n{config.BaseUrl.AbsolutePath.TrimEnd('/')}\n{config.Namespace}\n{ownerUserId?.ToString("N") ?? "shared"}"))).ToLowerInvariant()[..32];

    /// <summary>Where the service lists the packages that may share a sign-in.</summary>
    public Uri ListUri { get; }

    /// <summary>One verification at a time: the connections waiting behind it are signed in by its receipt.</summary>
    public SemaphoreSlim Turn { get; } = new(1, 1);

    public bool HasReceipt { get { lock (_gate) return Load().Receipt.Length > 0; } }
    public string InstallId { get { lock (_gate) return "device-" + Convert.ToHexString(SHA256.HashData(PublicKey(Load()))).ToLowerInvariant(); } }

    public (bool Active, DateTimeOffset? Until, bool Ended) Supporter
    {
        get
        {
            lock (_gate)
            {
                var saved = Load();
                var active = saved.Supporter && (saved.SupporterUntil is not { } until || until > _clock.GetUtcNow());
                return (active, saved.SupporterUntil, !active && (saved.Supporter || saved.SupporterEnded));
            }
        }
    }

    /// <summary>The email a supporter signed in with, kept so that a new code needs no typing.</summary>
    public string? SupporterEmail { get { lock (_gate) return Load().SupporterEmail; } }

    public void KeepSupporterEmail(string? email)
    {
        lock (_gate)
            if (Load() is var saved && saved.SupporterEmail != email) Save(saved with { SupporterEmail = email });
    }

    /// <summary>Enough of an email to recognize it by: its first letter and its domain.</summary>
    public static string Hidden(string email) => email.LastIndexOf('@') is > 0 and var at ? $"{email[0]}•••{email[at..]}" : "•••";

    public bool Lists(string body, ExtensionSharedSignInUse use)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.GetProperty("version").GetInt32() == 1 && root.GetProperty("scopes").EnumerateArray()
                .Where(scope => scope.GetProperty("basePath").GetString() == _basePath && scope.GetProperty("namespace").GetString() == _namespace)
                .SelectMany(scope => scope.GetProperty("packages").EnumerateArray())
                .Any(package => string.Equals(package.GetProperty("sha256").GetString(), use.PackageSha256, StringComparison.OrdinalIgnoreCase) &&
                    package.GetProperty("version").GetString() == use.PackageVersion);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return false; }
    }

    /// <param name="fresh">Leaves the receipt out, so the service shows its verification page although it would sign this server in.</param>
    public Dictionary<string, string> BootstrapHeaders(string appVersion, bool fresh)
    {
        var time = _clock.GetUtcNow().ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        lock (_gate)
        {
            var saved = Load();
            var receipt = fresh ? "" : saved.Receipt;
            return new(StringComparer.OrdinalIgnoreCase)
            {
                [HeaderPrefix + "key"] = Base64Url(PublicKey(saved)),
                [HeaderPrefix + "platform"] = "extension",
                [HeaderPrefix + "time"] = time,
                [HeaderPrefix + "nonce"] = nonce,
                [HeaderPrefix + "receipt"] = receipt,
                [HeaderPrefix + "proof"] = Sign(saved, Scheme, "bootstrap", appVersion, InstallId, "extension", time, nonce, receipt)
            };
        }
    }

    public string ExchangeProof(string appVersion, string grant)
    {
        lock (_gate) return Sign(Load(), Scheme, "exchange", appVersion, InstallId, "extension", grant);
    }

    public static bool IsGrant(string grant) => grant.StartsWith("gr_", StringComparison.Ordinal) && grant.Length is >= 23 and <= 67 && grant[3..].All(IsUrlCharacter);

    /// <summary>Keeps what the service answered a sign-in with.</summary>
    /// <param name="supporter">Whether it was a supporter's; null when a receipt alone signed in and the service didn't say.</param>
    /// <param name="startedAt">When that sign-in began. An ordinary one that was already under way when a supporter
    /// signed in finishes later, and must not take the supporter's place.</param>
    public void Accept(string? receipt, bool? supporter, DateTimeOffset? supporterUntil, DateTimeOffset startedAt)
    {
        lock (_gate)
        {
            var saved = Load();
            if (supporter == false && saved.Supporter && saved.AcceptedAt > startedAt) return;
            var next = saved with { AcceptedAt = _clock.GetUtcNow() };
            if (supporter is { } known)
                next = next with
                {
                    Supporter = known,
                    SupporterUntil = known ? supporterUntil : null,
                    SupporterEnded = !known && (saved.Supporter || saved.SupporterEnded)
                };
            if (ReceiptTime(receipt) is { } time && time >= (ReceiptTime(saved.Receipt) ?? 0)) next = next with { Receipt = receipt! };
            Save(next);
        }
    }

    // "<13-digit time>.sess_<20 characters>.<43 characters>"
    private static long? ReceiptTime(string? receipt)
    {
        var parts = receipt?.Split('.');
        return parts is [{ Length: 13 } time, { Length: 25 } source, { Length: 43 } tag] && time.All(char.IsAsciiDigit) &&
            source.StartsWith("sess_", StringComparison.Ordinal) && source[5..].All(char.IsAsciiLetterOrDigit) && tag.All(IsUrlCharacter)
            ? long.Parse(time, System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    private static bool IsUrlCharacter(char value) => char.IsAsciiLetterOrDigit(value) || value is '-' or '_';
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static byte[] PublicKey(Saved saved) => new Ed25519PrivateKeyParameters(saved.Seed).GeneratePublicKey().GetEncoded();

    private static string Sign(Saved saved, params string[] fields)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(saved.Seed));
        var message = Encoding.UTF8.GetBytes(string.Join('\n', fields));
        signer.BlockUpdate(message, 0, message.Length);
        return Base64Url(signer.GenerateSignature());
    }

    // A key that can't be read any more (a restore without its protection keys) is replaced: the service then asks for one
    // verification, as it does for a new server. A storage failure is thrown instead, and the file stays.
    private Saved Load()
    {
        if (_saved != null) return _saved;
        try
        {
            if (JsonSerializer.Deserialize<Saved>(_protector.Unprotect(File.ReadAllText(_path))) is { Seed.Length: 32, Receipt: not null } saved)
                return _saved = saved;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or JsonException) { }
        catch (CryptographicException exception) when (exception.InnerException is not (IOException or UnauthorizedAccessException)) { }
        Save(new Saved(RandomNumberGenerator.GetBytes(32), ""));
        return _saved!;
    }

    private void Save(Saved saved)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, _protector.Protect(JsonSerializer.Serialize(saved)));
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        _saved = saved;
    }

    private sealed record Saved(byte[] Seed, string Receipt, bool Supporter = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? SupporterUntil = null,
        bool SupporterEnded = false, DateTimeOffset AcceptedAt = default,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SupporterEmail = null);
}

/// <summary>The shared sign-ins of this server, one per service and owner.</summary>
internal sealed class ExtensionSharedSignIns(string directory, IDataProtector protector, TimeProvider clock)
{
    private readonly Dictionary<string, ExtensionSharedSignIn> _open = new(StringComparer.Ordinal);

    public ExtensionSharedSignInUse? For(ExtensionSignedSessionConfig config, Guid? ownerUserId, string packageSha256, string packageVersion)
    {
        if (!config.SharedDeviceVerification || config.Platform != "extension") return null;
        var key = ExtensionSharedSignIn.Key(config, ownerUserId);
        lock (_open)
        {
            if (!_open.TryGetValue(key, out var signIn))
                _open.Add(key, signIn = new(directory, config, ownerUserId, protector, clock));
            return new(signIn, packageSha256, packageVersion);
        }
    }
}
