using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Operations;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Concerts;

public sealed record ConcertSettingsSnapshot(bool KeyConfigured, ConcertPlace? Place, string Revision);

/// <summary>A change to the household's concert settings. A null key keeps the saved one and an empty key removes it;
/// an empty country removes the place.</summary>
public sealed record ConcertSettingsUpdate(string? ApiKey, string? CountryCode, string? City, double? Latitude, double? Longitude,
    int? RadiusKm, string? Revision);

/// <summary>The household's Ticketmaster key, kept encrypted, and where "near" is.</summary>
public sealed class ConcertSettings(IDbContextFactory<AllstarrDbContext> factory,
    DurableRuntimeSettingsService settings, EncryptedSecretStore secrets, IPlatformClock clock)
{
    internal const string ReferenceKey = "Concerts:Ticketmaster:KeyReference";
    internal const string CountryKey = "Concerts:CountryCode";
    internal const string CityKey = "Concerts:City";
    internal const string LatitudeKey = "Concerts:Latitude";
    internal const string LongitudeKey = "Concerts:Longitude";
    internal const string RadiusKey = "Concerts:RadiusKm";
    internal const string Purpose = "ticketmaster-api-key";
    internal static readonly string[] Keys = [ReferenceKey, CountryKey, CityKey, LatitudeKey, LongitudeKey, RadiusKey];

    public async Task<ConcertSettingsSnapshot> GetAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var rows = await RowsAsync(db, token);
        var values = await settings.GetManyAsync(Keys, token);
        var configured = Guid.TryParse(values[ReferenceKey].NormalizedValue, out var reference) && await db.SecretReferences.AnyAsync(item =>
            item.Id == reference && item.UserId == null && item.Purpose == Purpose && item.RevokedAt == null, token);
        return new(configured, Place(values), Revision(rows));
    }

    public async Task<ConcertPlace?> PlaceAsync(CancellationToken token) => Place(await settings.GetManyAsync(Keys, token));

    /// <summary>The saved key, or null when none is saved or it cannot be read; nothing is asked of Ticketmaster then.</summary>
    internal async Task<string?> KeyAsync(CancellationToken token)
    {
        if (!Guid.TryParse((await settings.GetAsync(ReferenceKey, token)).NormalizedValue, out var reference)) return null;
        try
        {
            using var lease = await secrets.OpenAsync(reference, new(null, Purpose, AllowShared: true), token);
            var key = lease.ReadUtf8().Trim();
            return key.Length == 0 ? null : key;
        }
        catch (Exception error) when (error is KeyNotFoundException or UnauthorizedAccessException or InvalidOperationException
            or CryptographicException or IOException or FormatException)
        {
            return null;
        }
    }

    public async Task ApplyAsync(AdminAuthSession actor, ConcertSettingsUpdate update, CancellationToken token)
    {
        var apiKey = update.ApiKey?.Trim();
        if (apiKey is { Length: > 200 } || apiKey?.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)) == true)
            throw new ArgumentException("The Ticketmaster API key must be at most 200 characters without spaces.");
        var place = string.IsNullOrWhiteSpace(update.CountryCode) && string.IsNullOrWhiteSpace(update.City) && update.Latitude == null && update.Longitude == null
            ? null : ConcertPlace.Create(update.CountryCode, update.City, update.Latitude, update.Longitude, update.RadiusKm);
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await AdminSettingsAccess.RequireActiveAsync(db, actor, token);
        var rows = await RowsAsync(db, token);
        if (Revision(rows) != (update.Revision ?? ""))
            throw new RuntimeSettingConflictException("The concert settings changed. Reload before saving.");
        var reference = rows.TryGetValue(ReferenceKey, out var row) &&
            Guid.TryParse(DurableRuntimeSettingsService.ProjectStoredRecord(row).NormalizedValue, out var id) ? id : (Guid?)null;
        var old = reference.HasValue ? await db.SecretReferences.SingleOrDefaultAsync(item =>
            item.Id == reference && item.UserId == null && item.Purpose == Purpose && item.RevokedAt == null, token) : null;
        if (old == null) reference = null;
        if (apiKey is { Length: > 0 })
        {
            var bytes = Encoding.UTF8.GetBytes(apiKey);
            try { reference = (await secrets.StoreWithinTransactionAsync(db, null, Purpose, bytes, reference, token)).Id; }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        else if (apiKey != null)
        {
            if (old != null) old.RevokedAt = clock.UtcNow;
            reference = null;
        }
        static string Number(double? value) => value?.ToString("0.00", CultureInfo.InvariantCulture) ?? "";
        var values = new Dictionary<string, string>
        {
            [ReferenceKey] = reference?.ToString("D") ?? "",
            [CountryKey] = place?.CountryCode ?? "",
            [CityKey] = place?.City ?? "",
            [LatitudeKey] = Number(place?.Latitude),
            [LongitudeKey] = Number(place?.Longitude),
            [RadiusKey] = (place?.RadiusKm ?? ConcertPlace.DefaultRadiusKm).ToString(CultureInfo.InvariantCulture)
        };
        var staged = await settings.StageBatchAsync(db, values.Select(item => new RuntimeSettingWrite(item.Key, item.Value,
            rows.TryGetValue(item.Key, out var saved) ? saved.Revision : null)).ToArray(), "admin-ui", actor.AllstarrUserId, token);
        db.AuditEvents.Add(new AuditEventRecord
        {
            Id = Guid.CreateVersion7(),
            ActorUserId = actor.AllstarrUserId,
            Category = "runtime-settings",
            Action = "concerts.configure",
            Outcome = "succeeded",
            CorrelationId = "runtime-settings",
            DetailsJson = JsonSerializer.Serialize(new { keyConfigured = reference.HasValue, keyChanged = apiKey != null, placeSet = place != null }),
            CreatedAt = clock.UtcNow
        });
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateConcurrencyException) { throw new RuntimeSettingConflictException("The concert settings changed. Reload before saving."); }
        await transaction.CommitAsync(token);
        settings.PublishExternalCommit(staged.Select(item => DurableRuntimeSettingsService.ProjectStoredRecord(item.Record)).ToArray());
    }

    private static ConcertPlace? Place(IReadOnlyDictionary<string, EffectiveRuntimeSetting> values)
    {
        static double? Number(string text) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
        var country = values[CountryKey].NormalizedValue;
        if (country.Length == 0) return null;
        // A place saved by hand in a wrong shape counts as no place rather than failing every page that shows concerts.
        try
        {
            return ConcertPlace.Create(country, values[CityKey].NormalizedValue, Number(values[LatitudeKey].NormalizedValue),
                Number(values[LongitudeKey].NormalizedValue), values[RadiusKey].Value as int?);
        }
        catch (ArgumentException) { return null; }
    }

    private static Task<Dictionary<string, RuntimeSettingRecord>> RowsAsync(AllstarrDbContext db, CancellationToken token) =>
        db.RuntimeSettings.AsNoTracking().Where(item => item.OwnerUserId == null && Keys.Contains(item.Key)).ToDictionaryAsync(item => item.Key, token);

    private static string Revision(Dictionary<string, RuntimeSettingRecord> rows) => rows.Count == 0 ? "" :
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(';', rows.Values.OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => item.Key + ":" + item.Id.ToString("N") + ":" + item.Revision)))));
}
