# Project website

`website/` is the project's public site, published to GitHub Pages at <https://sopat712.github.io/allstarr/>. It is
plain HTML and CSS with no build step, no scripts, no tracking and nothing loaded from other sites: the Roboto font
and the logo are served from `website/assets/`, and light and dark follow the visitor's system setting.

| Path | What it is |
| --- | --- |
| `index.html` | The home page: features, how it fits, install, screenshots, FAQ and links. |
| `privacy.html` | The privacy policy. It mirrors [`PRIVACY.md`](../../PRIVACY.md); change both together. |
| `assets/site.css` | The site's styles, using the dashboard's Material 3 colour roles from `webui/src/app.css`. |
| `assets/screens/` | Dashboard pictures, light and dark, made by the tools in this folder. |
| `tools/` | The screenshot tools. They are not published. |

## Preview

Serve the folder with any static file server and open it in a browser:

```bash
python3 -m http.server 8000 --directory website
```

Then browse to `http://localhost:8000/`. Opening `index.html` straight from disk also works.

## Publish

`.github/workflows/pages.yml` publishes `website/` (without `tools/`) when a change to it reaches `main`, and can be
run by hand from the Actions tab. The repository's **Settings → Pages → Build and deployment → Source** must be
set to **GitHub Actions**.

## Dashboard pictures

The pictures come from a production build of the WebUI with every API request answered in the browser by
invented showcase data in `showcase-data.ts`: made-up listeners and playlists, well-known released songs, and
generated abstract covers. No Allstarr server, account or personal data is involved, and requests to any other
host are refused. The browser encodes each picture as WebP, which carries no metadata.

```bash
# With Node 22 or newer and Playwright's Chromium on this machine:
website/tools/capture-screenshots.sh

# Or inside the Playwright image, from the repository root:
docker run --rm --ipc=host -v "$PWD":/repo -w /repo mcr.microsoft.com/playwright:v1.62.0-noble \
  website/tools/capture-screenshots.sh
```

The same tools make the light-theme pictures in the [user guide](../../docs/user-guide.md):
`ALLSTARR_SHOT_SET=guide` writes them to `docs/images/`, and `ALLSTARR_SHOT_SET=all` makes both sets.
`ALLSTARR_SHOT_ONLY=home,for-you` limits a run to some pictures, `ALLSTARR_SHOT_SCALE` sets the pixel density
(default 2) and `ALLSTARR_SHOT_PNG=1` also keeps a PNG of each picture for review. Look at every picture before
committing it: no overlapping or cut-off text, and nothing that looks like a real person's data.

When a dashboard page changes what it reads, add the new answers to `showcase-data.ts`; a run lists the requests
it left to the shared test fixtures.
