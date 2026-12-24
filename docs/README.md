# Allstarr documentation

Pick the guide for what you're trying to do. These pages describe Allstarr as it works right now.

## Run Allstarr

- [User guide](user-guide.md): the dashboard, first setup, playlists, matches, cache and For you.
- [Configuration](operations/configuration.md): deployment values, dashboard settings and saved secrets.
- [Deployment profiles](operations/deployment-profiles.md): install (also with a new Jellyfin or Navidrome), update, optional services, backup and rollback.
- [Connect a music app](operations/connect-apps.md): steps for Feishin, Finamp, Symfonium and others, and how far each has been checked.
- [Frequently asked questions](operations/faq.md): short answers, with links to the full ones.
- [Troubleshooting](operations/troubleshooting.md): problems with the media-server address, the dashboard, music apps, search, scrobbling and library additions.
- [Storage](operations/storage.md): the data folder, backups, restore and moving an installation.
- [HTTPS, private dashboard access and SSO](operations/webui-access.md): reverse proxies, remote music apps and single sign-on.
- [Upgrade from version 2](operations/deployment-profiles.md#upgrade-from-version-2): steps, what comes across, playlists, going back and tidying up.
- [Legacy `.env` import](operations/legacy-env-import.md): bringing settings over from version 2.
- [Lyrics sources](operations/lyrics.md): where lyrics come from and how to set their order.
- [Alerts and notifications](operations/notifications.md): channels, events, batching and the webhook JSON.
- [Scrobble delivery and recovery](operations/scrobbling.md): Last.fm and ListenBrainz delivery, retries and repair.
- [Client compatibility](operations/client-compatibility.md): which music apps work and their known limits.
- [Music Assistant](operations/music-assistant.md): connecting Music Assistant's Jellyfin or OpenSubsonic provider.
- [Apple download provider](operations/apple-download-provider.md): optional Apple Music playback and downloads.
- [Apple download gateway](../sidecars/apple-gateway/README.md): the optional gateway service behind Apple downloads.
- [Session verifier](../sidecars/session-verifier/README.md): the session helper, on by default, that renews extension sign-ins and passes Monochrome's browser check.
- [AudioMuse](operations/audiomuse.md): optional AudioMuse connection for mixes built from how songs sound.
- [Privacy policy](../PRIVACY.md): what stays on your server and what each connected service receives.
- [Security policy](../SECURITY.md): reporting a vulnerability privately.

## Build on Allstarr

- [Client API](api/README.md): authentication, versions, errors and limits for apps built for Allstarr.
  The [API guide](api/v1.md) describes every route under `/allstarr/v1`, and [worked examples](api/examples.md) shows a whole app session.
- [Extension SDK v1](extensions/sdk-v1.md): package, capability, permission and account contracts for extensions.
- [Extension hooks](extensions/hooks.md): a complete example extension, and what every hook receives and returns.
- [Jellyfin music surface](operations/jellyfin-music-surface-v12.md): the Jellyfin requests Allstarr allows and how it answers them.

## Contributors and maintainers

- [Contributing](../CONTRIBUTING.md): building from source, tests and the code layout.
- [Project website](../website/tools/README.md): the GitHub Pages site in `website/` and how its pictures are made.
- [WebUI design system](../DESIGN.md)
- [Architecture overview](architecture/overview.md): runtime boundaries and code ownership.
- [Music ecosystem reference ledger](architecture/reference-projects.md): upstream projects, reuse and license notices, and rejected ideas.
- [Provider capability module](../allstarr/Providers/Contracts/README.md)
- [Test and qualification tools](../tools/tests/README.md)
- [Release checklist](contributing/release-checklist.md)

## Documentation rules

If you write or change a page here, please follow these:

1. Describe current behavior. Mark shelved or development-only functionality plainly.
2. Use the names the dashboard shows today for pages, tabs and settings.
3. Link to the owning code or page instead of copying long lists that can drift.
4. Keep deployment choices in operator guides, and keep unfinished work out of user documentation.
5. When code and documentation disagree, fix the documentation in the same change.
