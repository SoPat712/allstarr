using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Core.Health;

namespace allstarr.Core.Notifications;

/// <summary>Where one channel sends, opened from its encrypted destination. Never logged or returned.</summary>
public sealed record NotificationEndpoint(string Kind, Uri Uri, string? Token = null, string? ChatId = null)
{
    /// <summary>Two channels with the same key reach the same place, so one message is enough.</summary>
    public string Key => Kind + ":" + Uri.AbsoluteUri + (ChatId == null ? "" : "#" + ChatId);
}

/// <summary>A message ready for any channel: a short heading, the text, an optional dashboard link and the webhook body.</summary>
public sealed record NotificationText(string Heading, string Body, string? Link, object WebhookBody);

/// <summary>How each kind of channel's destination is checked and stored, and how a message becomes one HTTP request.</summary>
public static partial class NotificationDestination
{
    public static readonly string[] Kinds = ["ntfy", "discord", "webhook", "telegram", "gotify", "apprise"];
    public const string TelegramApi = "https://api.telegram.org";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^[0-9]{3,20}:[A-Za-z0-9_-]{20,100}$")]
    private static partial Regex TelegramToken();
    [GeneratedRegex("^(-?[0-9]{1,20}|@[A-Za-z0-9_]{5,64})$")]
    private static partial Regex TelegramChat();
    [GeneratedRegex("^[A-Za-z0-9._-]{6,128}$")]
    private static partial Regex GotifyToken();

    internal sealed record Stored(string Url, string? Token, string? ChatId);

    /// <summary>Kinds whose destination holds more than one address, so it is entered again when the kind changes.</summary>
    public static bool HasCredentials(string kind) => kind is "telegram" or "gotify";

    /// <summary>Checks what was entered and returns the text to encrypt. Messages never repeat the values.</summary>
    public static string Compose(string kind, string? destination, string? token, string? chatId)
    {
        switch (kind)
        {
            case "telegram":
                if (token == null || !TelegramToken().IsMatch(token.Trim()))
                    throw new ArgumentException("Enter the bot token Telegram's BotFather gave you.");
                if (chatId == null || !TelegramChat().IsMatch(chatId.Trim()))
                    throw new ArgumentException("Enter a Telegram chat id (a number) or a public channel name starting with @.");
                var api = ProblemAlertService.ValidateDestination(string.IsNullOrWhiteSpace(destination) ? TelegramApi : destination);
                return JsonSerializer.Serialize(new Stored(api.AbsoluteUri, token.Trim(), chatId.Trim()), Json);
            case "gotify":
                if (string.IsNullOrWhiteSpace(destination)) throw new ArgumentException("Enter the Gotify server address.");
                var server = ProblemAlertService.ValidateDestination(destination);
                if (token == null || !GotifyToken().IsMatch(token.Trim()))
                    throw new ArgumentException("Enter the Gotify application token.");
                return JsonSerializer.Serialize(new Stored(server.AbsoluteUri, token.Trim(), null), Json);
            default:
                if (string.IsNullOrWhiteSpace(destination)) throw new ArgumentException("Enter a destination.");
                if (token != null || chatId != null) throw new ArgumentException("This channel kind takes only an address.");
                return ProblemAlertService.ValidateDestination(destination).AbsoluteUri;
        }
    }

    public static NotificationEndpoint Parse(string kind, string secret)
    {
        if (!HasCredentials(kind)) return new(kind, ProblemAlertService.ValidateDestination(secret));
        var stored = JsonSerializer.Deserialize<Stored>(secret, Json) ?? throw new ArgumentException("The destination is unreadable.");
        var uri = ProblemAlertService.ValidateDestination(stored.Url);
        if (stored.Token == null || kind == "telegram" && stored.ChatId == null) throw new ArgumentException("The destination is incomplete.");
        return new(kind, uri, stored.Token, stored.ChatId);
    }

    public static HttpRequestMessage Build(NotificationEndpoint endpoint, NotificationText text, Guid deliveryId)
    {
        var withLink = text.Link == null || text.Body.Contains(text.Link, StringComparison.Ordinal) ? text.Body : text.Body + "\n" + text.Link;
        var request = endpoint.Kind switch
        {
            "telegram" => new HttpRequestMessage(HttpMethod.Post, endpoint.Uri.AbsoluteUri.TrimEnd('/') + "/bot" + endpoint.Token + "/sendMessage")
            {
                // Plain text: names in a message can't turn into formatting or links.
                Content = JsonContent.Create(new { chat_id = endpoint.ChatId, text = Cap(text.Heading + "\n" + withLink, 4000), disable_web_page_preview = true })
            },
            "gotify" => new HttpRequestMessage(HttpMethod.Post, endpoint.Uri.AbsoluteUri.TrimEnd('/') + "/message")
            {
                Content = JsonContent.Create(new { title = text.Heading, message = Cap(withLink, 4000), priority = 5 })
            },
            "discord" => new HttpRequestMessage(HttpMethod.Post, endpoint.Uri)
            {
                Content = JsonContent.Create(new { content = Cap(text.Heading + "\n" + withLink, 2000), allowed_mentions = new { parse = Array.Empty<string>() } })
            },
            "ntfy" => new HttpRequestMessage(HttpMethod.Post, endpoint.Uri) { Content = new StringContent(text.Body) },
            "apprise" => new HttpRequestMessage(HttpMethod.Post, endpoint.Uri)
            {
                // Without a tag, Apprise leaves out every service that has one.
                Content = JsonContent.Create(new { title = text.Heading, body = Cap(withLink, 4000), format = "text", tag = "all" })
            },
            _ => new HttpRequestMessage(HttpMethod.Post, endpoint.Uri) { Content = JsonContent.Create(text.WebhookBody, options: Json) }
        };
        if (endpoint.Kind == "gotify") request.Headers.TryAddWithoutValidation("X-Gotify-Key", endpoint.Token);
        if (endpoint.Kind == "ntfy")
        {
            request.Headers.TryAddWithoutValidation("Title", text.Heading);
            if (text.Link != null) request.Headers.TryAddWithoutValidation("Click", text.Link);
        }
        request.Headers.TryAddWithoutValidation("Idempotency-Key", deliveryId.ToString("N"));
        return request;
    }

    private static string Cap(string value, int length) => value.Length <= length ? value : value[..(length - 1)] + "…";
}
