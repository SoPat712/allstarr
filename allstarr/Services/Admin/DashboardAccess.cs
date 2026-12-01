using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace allstarr.Services.Admin;

/// <summary>
/// Lets one browser through the dashboard's network check where a version 2 Compose file leaves it closed to every
/// other computer. On request a code is written to the container log; whoever can read the log enters it once, and
/// that browser keeps a signed pass. The pass replaces only the network check: sign-in stays as it is.
/// </summary>
public sealed class DashboardAccess
{
    public const string CookieName = "allstarr_dashboard_pass";
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan PassLifetime = TimeSpan.FromDays(30);

    // No I, L, O or U, so a code read aloud or typed from a screen cannot be mistaken.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int CodeLength = 12;
    private const int LongestEntry = 64;
    private const int LongestPass = 512;

    private readonly IDataProtector _protector;
    private readonly ILogger<DashboardAccess> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private byte[]? _code;
    private DateTimeOffset _codeExpires;

    public DashboardAccess(IDataProtectionProvider protection, ILogger<DashboardAccess> logger, TimeProvider time)
    {
        _protector = protection.CreateProtector("allstarr.dashboard-pass.v1");
        _logger = logger;
        _time = time;
    }

    /// <summary>How long the unused code in the log still works; null when none is waiting.</summary>
    public TimeSpan? CodeTimeLeft()
    {
        lock (_gate)
        {
            var left = _codeExpires - _time.GetUtcNow();
            return _code != null && left > TimeSpan.Zero ? left : null;
        }
    }

    /// <summary>
    /// Writes a new code to the log. While an unused code is waiting nothing is written: a stranger pressing the
    /// button can neither replace the code someone is about to enter nor fill the log.
    /// </summary>
    public void WriteCode(IPAddress askedFrom)
    {
        string code;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (_code != null && _codeExpires > now) return;
            code = new string(RandomNumberGenerator.GetItems<char>(Alphabet, CodeLength));
            _code = Encoding.ASCII.GetBytes(code);
            _codeExpires = now + CodeLifetime;
        }

        // The wording avoids "code:" and "code=", which the log sanitizer blanks out.
        _logger.LogWarning(
            "Dashboard access code {AccessCode} was asked for from {AskedFrom}. It works once, within {ValidMinutes} " +
            "minutes, and lets one browser reach the dashboard sign-in page. Do not share this line.",
            $"{code[..4]}-{code[4..8]}-{code[8..]}", askedFrom.ToString(), (int)CodeLifetime.TotalMinutes);
    }

    /// <summary>True for the waiting code, once. Case, spaces and hyphens do not matter.</summary>
    public bool TryUseCode(string? entered)
    {
        var candidate = Normalize(entered);
        lock (_gate)
        {
            if (_code == null) return false;
            if (_codeExpires <= _time.GetUtcNow())
            {
                _code = null;
                return false;
            }

            if (!CryptographicOperations.FixedTimeEquals(candidate, _code)) return false;
            _code = null;
            return true;
        }
    }

    public string CreatePass() =>
        _protector.Protect((_time.GetUtcNow() + PassLifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

    public bool IsPass(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > LongestPass) return false;
        try
        {
            return long.TryParse(_protector.Unprotect(value), NumberStyles.None, CultureInfo.InvariantCulture, out var expires) &&
                DateTimeOffset.FromUnixTimeSeconds(expires) > _time.GetUtcNow();
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static byte[] Normalize(string? entered)
    {
        if (string.IsNullOrEmpty(entered) || entered.Length > LongestEntry) return [];
        var text = new StringBuilder(CodeLength);
        foreach (var character in entered)
        {
            if (!char.IsAsciiLetterOrDigit(character)) continue;
            text.Append(char.ToUpperInvariant(character) switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                var other => other
            });
        }

        return Encoding.ASCII.GetBytes(text.ToString());
    }
}
