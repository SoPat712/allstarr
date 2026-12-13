# Alerts and notifications

Allstarr can tell you about problems and good news outside the apps, through channels you set up under
**Settings → Alerts**. Problems are things that need fixing (a source sign-in, a failing source, low disk space, a
failing health check). Good news is everything else worth hearing: a request was approved, an addition finished,
a synced playlist changed, the weekly mixes are ready.

## Channels

| Kind | What you enter | What is sent |
| --- | --- | --- |
| ntfy | Topic URL | The text as the body, the heading as `Title`, the dashboard link as `Click` |
| Discord | Webhook URL | Heading and text as `content`, with mentions turned off |
| Telegram | Bot token and chat id; optionally your own Bot API server address | Heading and text as plain text to `sendMessage` |
| Gotify | Server address and application token | `title`, `message` and priority 5 to `/message` |
| Webhook | URL | The JSON described below |

The **household** channels belong to administrators. Every listener can add **personal** channels, in the
dashboard or from an app through the client API (`/allstarr/v1/me/preferences/notifications`, see
[the client API guide](../api/v1.md#notification-channels)). A listener's channel only uses a host an administrator
has listed under **Permitted destinations**; an administrator's own channels may use any address.

Destinations, bot tokens, chat ids and application tokens are encrypted like other saved secrets and are never shown
again, written to logs or put in a job. Leave them blank when editing to keep them; changing a channel to or from
Telegram or Gotify needs the destination entered again. A message only ever carries a heading, display names (song,
album, artist or playlist), counts and a link to the dashboard page: never a file path, address, token or account id.

Every request carries an `Idempotency-Key` header with the delivery id, so a retried delivery can be recognised.

## Choosing events

Each channel turns events on or off one by one. Problems are on everywhere by default. Good news defaults to:

| Event | Household channel | Personal channel |
| --- | --- | --- |
| `followed-artist-release`: a followed artist released something | off | on |
| `release-added`: a followed artist's release is on its way to the library by a follow rule | off | off |
| `library-request-approved`, `library-request-added`, `library-request-declined` | off | on |
| `library-addition-finished`: an addition reached the library | off | on |
| `library-addition-needs-review`: an addition stopped and needs a look | on | on |
| `playlist-changed`: a synced playlist gained or lost songs | off | on |
| `wanted-song-playable`: a song you wanted can be played | off | on |
| `weekly-mixes-ready`: the weekly mixes were refreshed | off | on |
| `yearly-recap-ready`: a yearly recap is ready | off | on |

A personal channel hears about its own listener; news about the whole household (such as an addition from a
request that needs an administrator's look) reaches a personal channel only when that event is turned
on there. A household channel hears about everyone. A requested addition that finishes is told once, as
`library-request-added`, not again as `library-addition-finished`. A playlist's first sync is not news. A song on the wanted
list is told as `wanted-song-playable` when a service can play it; a wanted addition that finishes is told by the
addition itself.

## Batching and quiet hours

Good news waits for the household's batching window (5 minutes by default, 0 to 60) before it goes out, and news of
the same kind that arrives meanwhile joins the same message: twenty additions in a few minutes make one message
saying twenty songs were added. Problems are never batched.

A channel can set quiet hours (for example 22:00 to 07:00 in its own time zone). Good news that falls inside them
waits until they end and then goes out as one message; problem alerts still arrive at once. Changing a channel's
events, quiet hours or address does not drop news already waiting: it goes out under the channel's current settings,
and an event turned off meanwhile is dropped.

## Message wording

Administrators can change the wording of each good-news event under **Settings → Alerts → Messages**: one line for a
single piece of news and one for a batch. The placeholders are:

| Placeholder | Value |
| --- | --- |
| `{title}` | The song, album, playlist or year (the first one in a batch) |
| `{artist}` | Its artist |
| `{count}` | How many: songs added, requests, playlists' added songs |
| `{removed}` | Songs a synced playlist lost |
| `{link}` | The dashboard page, when the dashboard address is set |

Any other `{word}` is refused. The preview beside the wording shows both lines filled with example values, and **Send
example** in a channel's **Events** panel sends any event's wording with example values. **Reset to default** puts back
the built-in wording.

The dashboard link uses the **Public Allstarr address** in the **Single sign-on** card under **Settings → People and
sign-in** (see [OIDC login](webui-access.md#oidc-login)). Without it, messages have no link. Discord, Telegram and Gotify messages add the link on its own line when the
wording does not already include `{link}`.

## Webhook JSON

Good news reaches a webhook channel as version 1 of this shape. New fields may be added; existing ones keep their
meaning.

```json
{
  "version": 1,
  "type": "allstarr.notification",
  "deliveryId": "0193b7a2-5c1e-7b10-9f00-2d1c3e4f5a6b",
  "event": "playlist-changed",
  "test": false,
  "occurredAt": "2026-03-10T12:00:00+00:00",
  "heading": "Playlist changed",
  "message": "Your synced playlists changed: 5 added, 2 removed.",
  "link": "https://music.example.com/#/library/playlists",
  "count": 5,
  "removed": 2,
  "items": [
    { "title": "Road trip", "artist": null, "count": 4, "removed": 2 },
    { "title": "Workout", "artist": null, "count": 1, "removed": 0 }
  ]
}
```

`event` is one of the event names above, `message` is the wording as configured, `count` and `removed` are totals
for the whole batch and `items` lists up to 20 of its pieces. `link` is null without a dashboard address. `test` is
true for **Send test** deliveries, which carry example values.

Problem alerts keep their own version 1 shape: `version`, `deliveryId`, `incidentId`, `event` (`opened`,
`escalated`, `resolved` or `test`), `kind`, `severity`, `message`, `action`, `occurredAt` and `detail`.

## Delivery log and retries

The channel list shows each channel's latest delivery, and **Recent deliveries** lists the last messages with how
many pieces of news each one gathered and when held news goes out. Every delivery runs as a durable job: a destination that is
down or rate limited is retried up to five times with growing waits (30 seconds up to an hour, longer when the
destination asks for it with `Retry-After`). A destination that refuses the message, or that has been removed, fails
at once. **Send again** on a failed delivery queues it once more with the channel's current destination, so fix the
channel first. A problem that has since resolved or changed is not sent late; it is cancelled instead.
