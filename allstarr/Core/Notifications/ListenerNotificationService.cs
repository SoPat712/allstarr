using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using allstarr.Core.Health;
using allstarr.Core.Operations;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Notifications;

/// <summary>The stable JSON a webhook channel receives for good news (version 1).</summary>
public sealed record ListenerNotificationMessage(int Version, string Type, Guid DeliveryId, string Event, bool Test,
    DateTimeOffset OccurredAt, string Heading, string Message, string? Link, int Count, int Removed,
    IReadOnlyList<ListenerNotificationItem> Items);
public sealed record ListenerNotificationItem(string? Title, string? Artist, int Count, int Removed);

/// <summary>
/// Good news shares the alert channels, their encrypted destinations, the delivery table, the durable delivery job and
/// its retry rules with problem alerts; this class adds only what problems don't need: per-event choices and batching
/// into one delivery. Messages use the built-in wording of each event.
/// </summary>
public sealed partial class ListenerNotificationService(IDbContextFactory<AllstarrDbContext> factory, ProblemAlertService alerts,
    IPlatformClock clock, IDurableRuntimeSettings? settings = null, ILogger<ListenerNotificationService>? logger = null) : IListenerNotifications
{
    public const string ListenerEvent = "listener";
    private const int ListedItems = 20;
    // News raised within this window of the first piece goes out as one message.
    private static readonly TimeSpan BatchWindow = TimeSpan.FromMinutes(5);
    private static readonly ListenerNotificationRecord Sample = new() { Title = "Example album", Artist = "Example artist", Count = 3, Removed = 1 };

    [GeneratedRegex(@"\{([^{}]*)\}")]
    private static partial Regex Placeholder();

    public async Task RaiseAsync(ListenerNotification notification, CancellationToken token = default)
    {
        try { await RaiseCoreAsync(notification, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // The news itself already happened; a notification that can't be queued must not undo or fail it.
            logger?.LogWarning("A {Kind} notification could not be queued ({Error}).", NotificationEvents.Name(notification.Kind), exception.GetType().Name);
        }
    }

    private async Task RaiseCoreAsync(ListenerNotification notification, CancellationToken token)
    {
        var kind = NotificationEvents.Name(notification.Kind);
        var keyHash = notification.Key == null ? null : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kind + ":" + notification.Key)));
        using var lease = await alerts.LockDeliveryAsync(token);
        await using var db = await factory.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var channels = await db.NotificationChannels.Where(item => item.Enabled && item.HealthScheduleId == null &&
            (item.Household || notification.UserId == null || item.OwnerUserId == notification.UserId)).ToArrayAsync(token);
        var now = clock.UtcNow;
        foreach (var channel in channels)
        {
            if (!NotificationEvents.Wants(ProblemAlertService.ReadEvents(channel), channel.Household, kind, notification.UserId == null) ||
                !await alerts.ChannelAuthorizedAsync(db, channel, token)) continue;
            if (keyHash != null && await db.ListenerNotifications.AnyAsync(item => item.ChannelId == channel.Id && item.KeyHash == keyHash, token)) continue;
            // News waits in a delivery that has not started sending; the delivery handler takes the same lock before it
            // starts, so nothing joins a message that is already on its way.
            var delivery = await db.NotificationDeliveries.Where(item => item.ChannelId == channel.Id && item.Kind == kind &&
                item.Event == ListenerEvent && item.Status == "pending").OrderByDescending(item => item.CreatedAt).FirstOrDefaultAsync(token);
            delivery ??= await alerts.EnqueueWithinAsync(db, channel, null, ListenerEvent, token, kind: kind, availableAt: now + BatchWindow);
            db.ListenerNotifications.Add(new()
            {
                Id = Guid.CreateVersion7(),
                ChannelId = channel.Id,
                DeliveryId = delivery.Id,
                Kind = kind,
                SubjectUserId = notification.UserId,
                Title = Clean(notification.Title),
                Artist = Clean(notification.Artist),
                Count = Math.Clamp(notification.Count ?? 1, 0, 1_000_000),
                Removed = Math.Clamp(notification.Removed ?? 0, 0, 1_000_000),
                KeyHash = keyHash,
                CreatedAt = now
            });
        }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    /// <summary>
    /// Builds the message for a good-news delivery, or null when nothing is left to say. A test delivery is filled
    /// with example values so a channel can be checked without waiting for real news.
    /// </summary>
    internal async Task<NotificationText?> RenderAsync(AllstarrDbContext db, NotificationDeliveryRecord row, CancellationToken token)
    {
        if (NotificationEvents.Find(row.Kind) is not { Template: not null } info) return null;
        var test = row.Event == "test";
        var items = test ? new[] { Sample } : await db.ListenerNotifications.AsNoTracking()
            .Where(item => item.DeliveryId == row.Id).OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).ToArrayAsync(token);
        if (items.Length == 0) return null;
        var link = await LinkAsync(info.Page, token);
        var body = Render(items.Length == 1 ? info.Template.Single : info.Template.Batch, items, link);
        var count = items.Sum(item => item.Count);
        var removed = items.Sum(item => item.Removed);
        return new(info.Heading, body, link, new ListenerNotificationMessage(1, "allstarr.notification", row.Id, row.Kind, test,
            row.CreatedAt, info.Heading, body, link, count, removed,
            items.Take(ListedItems).Select(item => new ListenerNotificationItem(item.Title, item.Artist, item.Count, item.Removed)).ToArray()));
    }

    internal static string Render(string template, IReadOnlyList<ListenerNotificationRecord> items, string? link)
    {
        var first = items[0];
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["title"] = first.Title ?? "something new",
            ["artist"] = first.Artist ?? "an artist",
            ["count"] = items.Sum(item => item.Count).ToString(CultureInfo.InvariantCulture),
            ["removed"] = items.Sum(item => item.Removed).ToString(CultureInfo.InvariantCulture),
            ["link"] = link ?? ""
        };
        return Placeholder().Replace(template, match => values.GetValueOrDefault(match.Groups[1].Value, match.Value)).Trim();
    }

    // The dashboard link uses the address set for dashboard sign-in, the only place the household names it.
    private async Task<string?> LinkAsync(string? page, CancellationToken token)
    {
        if (page == null || settings == null) return null;
        var address = (await settings.GetAsync("Admin:Oidc:PublicUrl", token)).NormalizedValue.Trim();
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri.AbsoluteUri.TrimEnd('/') + "/" + page : null;
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = string.Join(' ', new string(value.Select(character => char.IsControl(character) ? ' ' : character).ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= 120 ? text : text[..119] + "…";
    }

    /// <summary>The events a channel can send, for the dashboard's channel settings.</summary>
    public async Task<object> ReadSettingsAsync(AdminAuthSession session, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await alerts.RequireSessionAsync(db, session, token);
        return new
        {
            events = NotificationEvents.All.Select(item => new
            {
                kind = item.Kind,
                group = item.Group,
                heading = item.Heading,
                defaults = new { household = item.Household, personal = item.Personal }
            })
        };
    }
}
