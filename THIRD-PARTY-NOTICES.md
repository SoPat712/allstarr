# Third-party notices

Allstarr is licensed under the [GNU General Public License v3.0](LICENSE). It is built on, and ships with, the
third-party components listed here, each under its own license. The lists of packages are generated from the
packages themselves by [`tools/licenses/generate-notices.sh`](tools/licenses/generate-notices.sh); don't edit
them by hand. Each package's full license text and copyright notice is inside the package, at the address listed.

Allstarr's own image holds the .NET packages, the dashboard bundle, the fonts and the system packages of its base
image. The `session-verifier` image is published beside it, with Debian's Chromium and the Python packages listed for
it. The `apple-gateway` image is only ever built on your machine, from `sidecars/`.
Code that Allstarr adapted from other projects is described, with its notices, in the
[reference ledger](docs/architecture/reference-projects.md).

## Licenses at a glance

Packages, fonts and embedded components, counted once each:

| License | Count |
| --- | --- |
| MIT | 83 |
| Apache-2.0 | 14 |
| BSD-3-Clause | 14 |
| OFL-1.1 | 3 |
| BSD-2-Clause | 2 |
| GPL-2.0-or-later | 2 |
| PSF-2.0 | 2 |
| AGPL-3.0 | 1 |
| Apache-2.0 AND MIT | 1 |
| Apache-2.0 OR BSD-3-Clause | 1 |
| BSD-3-Clause AND LicenseRef-Public-Domain | 1 |
| CC-BY-NC-ND-4.0 | 1 |
| GPL-3.0-only | 1 |
| ISC | 1 |
| LGPL-2.1-only | 1 |
| LicenseRef-Public-Domain | 1 |
| MIT OR Apache-2.0 | 1 |
| MIT-0 | 1 |
| MIT-CMU | 1 |
| MPL-2.0 | 1 |
| Unlicense | 1 |

### Compatibility with GPL-3.0

Every listed license allows distribution together with GPL-3.0 code, except:

- **pyplayready 0.8.5** (`apple-gateway` image): CC-BY-NC-ND-4.0. It comes in as a dependency of gamdl, which the optional Apple gateway uses. The Allstarr project doesn't publish that image: `./allstarr.sh enable apple` builds it on your machine, so the package is downloaded from its own project at build time and never distributed by Allstarr. Its non-commercial, no-derivatives terms still apply to the copy on your machine.

Notes on the others:

- AGPL-3.0 code may be combined with GPL-3.0 code (section 13 of both); the AGPL part keeps its terms.
- LGPL-2.1 code may be distributed under the GPL (LGPL-2.1 section 3).
- Fonts under the OFL are separate works the program displays; the OFL does not apply to the program.
- Apache-2.0 is compatible with GPL-3.0 (not with GPL-2.0-only).

## .NET packages

Every NuGet package that puts a library into the published application, including packages that other packages
bring in, at the version restored for `allstarr/allstarr.csproj`. The Roslyn, MSBuild and composition packages
come with Entity Framework Core's design-time package, which the project copies into its output.

| Package | Version | License |
| --- | --- | --- |
| [Acornima](https://github.com/adams85/acornima) | 1.9.3 | BSD-3-Clause |
| [BouncyCastle.Cryptography](https://www.bouncycastle.org/stable/nuget/csharp/website) | 2.6.2 | MIT |
| [Cronos](https://github.com/HangfireIO/Cronos) | 0.11.1 | MIT |
| [Humanizer.Core](https://github.com/Humanizr/Humanizer) | 2.14.1 | MIT |
| [Jint](https://github.com/sebastienros/jint) | 4.19.0 | BSD-2-Clause |
| [Microsoft.AspNetCore.Authentication.OpenIdConnect](https://asp.net/) | 10.0.16 | MIT |
| [Microsoft.AspNetCore.OpenApi](https://asp.net/) | 10.0.16 | MIT |
| [Microsoft.Bcl.Cryptography](https://dot.net/) | 10.0.16 | MIT |
| [Microsoft.Build.Framework](http://go.microsoft.com/fwlink/?LinkId=624683) | 18.0.2 | MIT |
| [Microsoft.CodeAnalysis.Common](https://github.com/dotnet/roslyn) | 5.0.0 | MIT |
| [Microsoft.CodeAnalysis.CSharp](https://github.com/dotnet/roslyn) | 5.0.0 | MIT |
| [Microsoft.CodeAnalysis.CSharp.Workspaces](https://github.com/dotnet/roslyn) | 5.0.0 | MIT |
| [Microsoft.CodeAnalysis.Workspaces.Common](https://github.com/dotnet/roslyn) | 5.0.0 | MIT |
| [Microsoft.CodeAnalysis.Workspaces.MSBuild](https://github.com/dotnet/roslyn) | 5.0.0 | MIT |
| [Microsoft.Data.Sqlite.Core](https://docs.microsoft.com/dotnet/standard/data/sqlite/) | 10.0.16 | MIT |
| [Microsoft.EntityFrameworkCore](https://docs.microsoft.com/ef/core/) | 10.0.16 | MIT |
| [Microsoft.EntityFrameworkCore.Abstractions](https://docs.microsoft.com/ef/core/) | 10.0.16 | MIT |
| [Microsoft.EntityFrameworkCore.Design](https://docs.microsoft.com/ef/core/) | 10.0.16 | MIT |
| [Microsoft.EntityFrameworkCore.Relational](https://docs.microsoft.com/ef/core/) | 10.0.16 | MIT |
| [Microsoft.EntityFrameworkCore.Sqlite.Core](https://docs.microsoft.com/ef/core/) | 10.0.16 | MIT |
| [Microsoft.Extensions.DependencyModel](https://dot.net/) | 10.0.16 | MIT |
| [Microsoft.IdentityModel.Abstractions](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | 8.19.2 | MIT |
| [Microsoft.IdentityModel.JsonWebTokens](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | 8.19.2 | MIT |
| [Microsoft.IdentityModel.Logging](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | 8.19.2 | MIT |
| [Microsoft.IdentityModel.Protocols](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | 8.19.2 | MIT |
| [Microsoft.IdentityModel.Protocols.OpenIdConnect](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | 8.19.2 | MIT |
| [Microsoft.IdentityModel.Tokens](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | 8.19.2 | MIT |
| [Microsoft.OpenApi](https://github.com/Microsoft/OpenAPI.NET) | 2.13.0 | MIT |
| [Microsoft.VisualStudio.SolutionPersistence](https://github.com/microsoft/vs-solutionpersistence) | 1.0.52 | MIT |
| [Mono.TextTemplating](https://github.com/mono/t4) | 3.0.0 | MIT |
| [Newtonsoft.Json](https://www.newtonsoft.com/json) | 13.0.4 | MIT |
| [Otp.NET](https://github.com/kspearrin/Otp.NET) | 1.4.1 | MIT |
| [SkiaSharp](https://go.microsoft.com/fwlink/?linkid=868515) | 4.150.1 | MIT |
| [SkiaSharp.NativeAssets.Linux.NoDependencies](https://go.microsoft.com/fwlink/?linkid=868515) | 4.150.1 | MIT |
| [SkiaSharp.NativeAssets.macOS](https://go.microsoft.com/fwlink/?linkid=868515) | 4.150.1 | MIT |
| [SkiaSharp.NativeAssets.Win32](https://go.microsoft.com/fwlink/?linkid=868515) | 4.150.1 | MIT |
| [SQLitePCLRaw.bundle_e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.bundle_e_sqlite3/2.1.14) | 2.1.14 | Apache-2.0 |
| [SQLitePCLRaw.core](https://www.nuget.org/packages/SQLitePCLRaw.core/2.1.14) | 2.1.14 | Apache-2.0 |
| [SQLitePCLRaw.lib.e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.lib.e_sqlite3/2.1.14) | 2.1.14 | Apache-2.0 |
| [SQLitePCLRaw.provider.e_sqlite3](https://www.nuget.org/packages/SQLitePCLRaw.provider.e_sqlite3/2.1.14) | 2.1.14 | Apache-2.0 |
| [Swashbuckle.AspNetCore.Swagger](https://github.com/domaindrivendev/Swashbuckle.AspNetCore) | 10.2.3 | MIT |
| [Swashbuckle.AspNetCore.SwaggerGen](https://github.com/domaindrivendev/Swashbuckle.AspNetCore) | 10.2.3 | MIT |
| [Swashbuckle.AspNetCore.SwaggerUI](https://github.com/domaindrivendev/Swashbuckle.AspNetCore) | 10.2.3 | MIT |
| [System.CodeDom](https://dot.net/) | 6.0.0 | MIT |
| [System.Composition.AttributedModel](https://dot.net/) | 9.0.0 | MIT |
| [System.Composition.Convention](https://dot.net/) | 9.0.0 | MIT |
| [System.Composition.Hosting](https://dot.net/) | 9.0.0 | MIT |
| [System.Composition.Runtime](https://dot.net/) | 9.0.0 | MIT |
| [System.Composition.TypedParts](https://dot.net/) | 9.0.0 | MIT |
| [System.IdentityModel.Tokens.Jwt](https://github.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet) | 8.19.2 | MIT |
| [TagLibSharp](https://github.com/mono/taglib-sharp) | 2.3.0 | LGPL-2.1-only |
| [YamlDotNet](https://github.com/aaubry/YamlDotNet/wiki) | 18.1.2 | MIT |

## Dashboard packages

npm packages whose code is in the dashboard's production bundle, read from the build's source maps, at the
version `webui/package-lock.json` installs; "asks" is the range in `webui/package.json`. Build tools such as
Vite, TypeScript and the test runners are not shipped and are not listed.

| Package | Version | License |
| --- | --- | --- |
| [@floating-ui/core](https://floating-ui.com) | 1.8.0 | MIT |
| [@floating-ui/dom](https://floating-ui.com) | 1.8.0 | MIT |
| [@floating-ui/utils](https://floating-ui.com) | 0.2.12 | MIT |
| [@lucide/svelte](https://lucide.dev) | 1.31.0 (asks `^1.31.0`) | ISC |
| [@sveltejs/kit](https://svelte.dev) | 2.70.4 (asks `^2.70.2`) | MIT |
| [bits-ui](https://github.com/huntabyte/bits-ui) | 2.18.1 (asks `^2.18.1`) | MIT |
| [clsx](https://github.com/lukeed/clsx) | 2.1.1 | MIT |
| [inline-style-parser](https://github.com/remarkablemark/inline-style-parser) | 0.2.7 | MIT |
| [runed](https://github.com/svecosystem/runed) | 0.35.1 | MIT |
| [style-to-object](https://github.com/remarkablemark/style-to-object) | 1.0.14 | MIT |
| [svelte](https://svelte.dev) | 5.56.8 (asks `^5.56.8`) | MIT |
| [svelte-toolbelt](https://www.npmjs.com/package/svelte-toolbelt) | 0.10.6 | MIT |
| [tabbable](https://github.com/focus-trap/tabbable#readme) | 6.5.0 | MIT |
| [tailwind-variants](https://github.com/heroui-inc/tailwind-variants) | 3.3.1 (asks `^3.3.1`) | MIT |
| [tailwindcss](https://tailwindcss.com) | 4.3.3 (asks `^4.3.3`) | MIT |

## Fonts and icons

| Component | Version | License | Where |
| --- | --- | --- | --- |
| [Roboto](https://github.com/googlefonts/roboto-classic) | 3.015 (Latin subset) | OFL-1.1 | Dashboard and website text; `webui/src/lib/fonts/roboto-latin.woff2`, `website/assets/fonts/roboto-latin.woff2`, license beside each file |
| [Roboto Flex](https://github.com/googlefonts/roboto-flex) | 3.200 (Latin subset) | OFL-1.1 | Dashboard headings; `webui/src/lib/fonts/roboto-flex-latin.woff2`, license beside the file |
| [Inter](https://github.com/rsms/inter) | 4.001 | OFL-1.1 | Letters drawn on the fallback cover of a source that has no artwork; `allstarr/wwwroot/fonts/inter-cover.ttf`, license in `allstarr/wwwroot/licenses/fonts/` |
| [Lucide icons](https://lucide.dev) | from `@lucide/svelte` (Dashboard packages) | ISC | Every icon in the dashboard, bundled from `@lucide/svelte` |
| [Service and source marks](allstarr/wwwroot/images/providers/brands/NOTICE.md) | - | Trademarks of their owners; some marks CC BY-SA 4.0, MIT, Apache-2.0 or AGPL-3.0 | Logos that show which service a song comes from. Each mark's source and terms are in its notice; trademarks are used only to name the service |
| [Songbird screenshots](allstarr/wwwroot/images/songbird/credits.txt) | - | Covers CC-BY-4.0 and CC0-1.0 | The pictures of Songbird in the setup guide. The credits link to the list of every cover's musician, license and page |

## Embedded components

Code that arrives inside the packages above or the base image and carries its own license.

| Component | Version | License | Where |
| --- | --- | --- | --- |
| [.NET and ASP.NET Core runtime](https://github.com/dotnet/dotnet) | 10.0.16 | MIT | From the `mcr.microsoft.com/dotnet/aspnet` base image |
| [SQLite](https://sqlite.org/copyright.html) | bundled by `SQLitePCLRaw.lib.e_sqlite3` | LicenseRef-Public-Domain | The database engine, compiled into the `e_sqlite3` native library |
| [Skia](https://skia.org) | bundled by `SkiaSharp` native assets | BSD-3-Clause | Image drawing for covers; SkiaSharp's own third-party notices list Skia's dependencies |
| [Swagger UI](https://github.com/swagger-api/swagger-ui) | bundled by `Swashbuckle.AspNetCore.SwaggerUI` | Apache-2.0 | The API explorer page on the dashboard port |

## Container images and system packages

| Component | Version | License | Where |
| --- | --- | --- | --- |
| [mcr.microsoft.com/dotnet/aspnet](https://github.com/dotnet/dotnet-docker) | 10.0.16 (Ubuntu 24.04) | MIT (image); Ubuntu packages under their own licenses | Base of the `allstarr` image |
| [python](https://github.com/docker-library/python) | 3.12.16-slim-bookworm (Debian 12) | PSF-2.0 (Python); Debian packages under their own licenses | Base of the `session-verifier` and `apple-gateway` images |
| [node](https://github.com/nodejs/docker-node) | 22.24.0-alpine3.25 | MIT | Build stage only: builds the dashboard; nothing from it is in the final image |
| [mcr.microsoft.com/dotnet/sdk](https://github.com/dotnet/dotnet-docker) | 10.0.405 | MIT | Build stage only: compiles Allstarr; nothing from it is in the final image |

System packages installed in the images by their Dockerfiles, at the version the base image's distribution
provides when the image is built:

| Component | Version | License | Where |
| --- | --- | --- | --- |
| [FFmpeg](https://ffmpeg.org/legal.html) | Ubuntu 24.04 package | GPL-2.0-or-later | `allstarr` image: audio checks and conversion. Distribution builds enable FFmpeg's GPL parts, so the package as a whole is GPL-2.0-or-later |
| [curl](https://curl.se/docs/copyright.html) | Ubuntu 24.04 package | curl | `allstarr` image: the container health check |
| [ca-certificates](https://salsa.debian.org/debian/ca-certificates) | Ubuntu 24.04 and Debian 12 packages | MPL-2.0 AND GPL-2.0-or-later | All images: trusted certificate authorities (the Mozilla list is MPL-2.0, the package scripts GPL-2.0-or-later) |
| [FFmpeg](https://ffmpeg.org/legal.html) | Debian 12 package | GPL-2.0-or-later | `apple-gateway` image: remuxing downloaded songs |
| [FLAC](https://xiph.org/flac/license.html) | Debian 12 package | BSD-3-Clause AND GPL-2.0-or-later | `apple-gateway` image: the library is BSD-3-Clause, the command-line tools GPL-2.0-or-later |
| [Chromium](https://www.chromium.org/) | Debian 12 package | BSD-3-Clause AND others | `session-verifier` image: the private browser that completes sign-in checks; Debian's package lists its many bundled licenses |
| [Xvfb](https://gitlab.freedesktop.org/xorg/xserver) | Debian 12 package | MIT | `session-verifier` image: a virtual display for the browser |
| [tini](https://github.com/krallin/tini) | Debian 12 package | MIT | `session-verifier` image: the container's init process |

## apple-gateway sidecar

Python packages installed from `sidecars/apple-gateway/uv.lock` (runtime dependencies only), read from each
package's metadata and license file.

| Package | Version | License |
| --- | --- | --- |
| [aiohappyeyeballs](https://github.com/aio-libs/aiohappyeyeballs) | 2.7.1 | PSF-2.0 |
| [aiohttp](https://github.com/aio-libs/aiohttp) | 3.14.4 | Apache-2.0 AND MIT |
| [aiosignal](https://github.com/aio-libs/aiosignal) | 1.4.0 | Apache-2.0 |
| [annotated-doc](https://github.com/fastapi/annotated-doc) | 0.0.7 | MIT |
| [annotated-types](https://github.com/annotated-types/annotated-types) | 0.7.0 | MIT |
| [anyio](https://github.com/agronholm/anyio) | 4.14.2 | MIT |
| [async-lru](https://github.com/aio-libs/async-lru) | 2.3.0 | MIT |
| [attrs](https://github.com/python-attrs/attrs) | 26.1.0 | MIT |
| [certifi](https://github.com/certifi/python-certifi) | 2026.11.20 | MPL-2.0 |
| [cffi](https://github.com/python-cffi/cffi) | 2.1.1 | MIT-0 |
| [charset-normalizer](https://github.com/jawah/charset_normalizer) | 3.4.9 | MIT |
| [click](https://github.com/pallets/click/) | 8.4.2 | BSD-3-Clause |
| [colorama](https://github.com/tartley/colorama) | 0.4.6 | BSD-3-Clause |
| [construct](http://construct.readthedocs.org) | 2.8.8 | MIT |
| [cryptography](https://github.com/pyca/cryptography/) | 45.0.7 | Apache-2.0 OR BSD-3-Clause |
| [dataclass-click](https://pypi.org/project/dataclass-click/) | 1.0.4 | BSD-3-Clause |
| [ECPy](https://github.com/cslashm/ECPy) | 1.2.5 | Apache-2.0 |
| [fastapi](https://github.com/fastapi/fastapi) | 0.170.8 | MIT |
| [frozenlist](https://github.com/aio-libs/frozenlist) | 1.8.0 | Apache-2.0 |
| [gamdl](https://github.com/glomatico/gamdl) | 3.9.1 | MIT |
| [h11](https://github.com/python-hyper/h11) | 0.16.0 | MIT |
| [httpcore](https://github.com/encode/httpcore) | 1.0.9 | BSD-3-Clause |
| [httpx](https://github.com/encode/httpx) | 0.28.1 | BSD-3-Clause |
| [httpx-retries](https://github.com/will-ockmore/httpx-retries) | 0.6.0 | MIT |
| [idna](https://github.com/kjd/idna) | 3.18 | BSD-3-Clause |
| [inquirerpy](https://github.com/kazhala/InquirerPy) | 0.3.4 | MIT |
| [m3u8](https://github.com/globocom/m3u8) | 6.0.0 | MIT |
| [multidict](https://github.com/aio-libs/multidict) | 6.9.1 | Apache-2.0 |
| [mutagen](https://github.com/quodlibet/mutagen) | 1.48.1 | GPL-2.0-or-later |
| [opentelemetry-api](https://github.com/open-telemetry/opentelemetry-python) | 1.46.2 | Apache-2.0 |
| [pfzy](https://github.com/kazhala/pfzy) | 0.3.4 | MIT |
| [pillow](https://github.com/python-pillow/Pillow) | 13.0.0 | MIT-CMU |
| [platformdirs](https://github.com/tox-dev/platformdirs) | 4.12.4 | MIT |
| [prompt_toolkit](https://github.com/prompt-toolkit/python-prompt-toolkit) | 3.0.52 | BSD-3-Clause |
| [propcache](https://github.com/aio-libs/propcache) | 0.5.4 | Apache-2.0 |
| [protobuf](https://developers.google.com/protocol-buffers/) | 6.33.6 | BSD-3-Clause |
| [pycparser](https://github.com/eliben/pycparser) | 3.1 | BSD-3-Clause |
| [pycryptodome](https://github.com/Legrandin/pycryptodome/) | 3.23.0 | BSD-3-Clause AND LicenseRef-Public-Domain |
| [pydantic](https://github.com/pydantic/pydantic) | 2.11.7 | MIT |
| [pydantic_core](https://github.com/pydantic/pydantic-core) | 2.33.2 | MIT |
| [pymp4](https://github.com/beardypig/pymp4) | 1.4.0 | Apache-2.0 |
| [pyplayready](https://git.gay/ready-dl/pyplayready) | 0.8.5 | CC-BY-NC-ND-4.0 |
| [pywidevine](https://github.com/devine-dl/pywidevine) | 1.9.0 | GPL-3.0-only |
| [PyYAML](https://github.com/yaml/pyyaml) | 6.0.3 | MIT |
| [requests](https://github.com/psf/requests) | 2.34.2 | Apache-2.0 |
| [starlette](https://github.com/Kludex/starlette) | 1.11.2 | BSD-3-Clause |
| [structlog](https://github.com/hynek/structlog) | 26.1.0 | MIT OR Apache-2.0 |
| [typing-inspection](https://github.com/pydantic/typing-inspection) | 0.4.2 | MIT |
| [typing_extensions](https://github.com/python/typing_extensions) | 4.16.0 | PSF-2.0 |
| [Unidecode](https://pypi.org/project/Unidecode/) | 1.4.0 | GPL-2.0-or-later |
| [urllib3](https://github.com/urllib3/urllib3) | 2.8.1 | MIT |
| [uvicorn](https://github.com/encode/uvicorn) | 0.35.0 | BSD-3-Clause |
| [wcwidth](https://github.com/jquast/wcwidth) | 0.8.2 | MIT |
| [yarl](https://github.com/aio-libs/yarl) | 1.25.1 | Apache-2.0 |
| [yt-dlp](https://github.com/yt-dlp/yt-dlp) | 2026.7.4 | Unlicense |

## session-verifier sidecar

Python packages installed from `sidecars/session-verifier/uv.lock` (runtime dependencies only), read from each
package's metadata and license file.

| Package | Version | License |
| --- | --- | --- |
| [Deprecated](https://github.com/laurent-laporte-pro/deprecated) | 3.0.0 | MIT |
| [mss](https://github.com/BoboTiG/python-mss) | 10.2.0 | MIT |
| [nodriver](https://github.com/UltrafunkAmsterdam/nodriver) | 0.50.6 | AGPL-3.0 |
| [websockets](https://github.com/python-websockets/websockets) | 17.3 | BSD-3-Clause |
| [wrapt](https://github.com/GrahamDumpleton/wrapt) | 2.5.1 | BSD-2-Clause |

## Built on your machine

Components that an optional extra downloads and builds on your own machine. Allstarr doesn't distribute them.

| Component | Version | License | Where |
| --- | --- | --- | --- |
| [wrapper-v2](https://github.com/glomatico/wrapper-v2) | 0.0.2 (`tools/apple-provider/source-lock.json`) | Not distributed by Allstarr; see the project | Optional Apple download service. `./allstarr.sh enable apple` builds it on your machine, with the Apple Music package you supply, from the revision pinned in the lock file; Allstarr ships neither |

## Adapted source code

Allstarr contains code adapted from these projects. The files, revisions, changes and the upstream copyright
and license notices are in the [reference ledger](docs/architecture/reference-projects.md).

| Project | License | What Allstarr uses |
| --- | --- | --- |
| [Octo-Fiesta](https://github.com/V1ck3s/octo-fiesta) | GPL-3.0 | Deezer media handling, the built-in Tidal source and track-label normalization. Allstarr grew out of this project by way of the octo-fiestarr fork |
| [hifi and hifi-api](https://github.com/binimum/hifi-api) | MIT | Tidal catalog endpoints |
| [SpotiFLAC-Mobile](https://github.com/zarzet/SpotiFLAC-Mobile) | MIT | Extension compatibility runtime, signed sessions and the platform link resolver |
| [Mornye](https://github.com/mornyeapp/Mornye) | LGPL-3.0 | The sign-in that extensions of one service share |
| [QQMusicDecoder](https://github.com/WXRIW/QQMusicDecoder) | MIT | The QRC lyrics cipher |

## Data and services

Allstarr asks these services for data from your own server, under each service's terms. It doesn't include or
republish their data. Extensions you add bring their own services.

### Lyrics

| Project | License | What Allstarr uses |
| --- | --- | --- |
| [LRCLIB](https://lrclib.net) | No license stated for its data; lyrics belong to their rights holders | Lyrics with line and word times. Allstarr identifies itself to LRCLIB as its documentation asks |
| [lrc.red](https://lrc.red) | Its own terms | Lyrics with word times |
| [LyricsPlus](https://github.com/ibratabian17/LyricsPlus) | Apache-2.0 (code) | Lyrics with word times, from its public servers or your own |
| [Musixmatch](https://www.musixmatch.com) | Its own terms | Lyrics with line and word times |
| [AMLL TTML DB](https://github.com/amll-dev/amll-ttml-db) | CC0-1.0 | Lyrics with word times, timed by its community |
| [Zarz-LRC](https://api.zarz.moe) | Its own terms | Apple Music's lyrics with word times |
| [Paxsenix](https://lyrics.paxsenix.org) | Its own terms | Apple Music's lyrics with word times |
| [NetEase Cloud Music](https://music.163.com) | Its own terms | Lyrics with word times |
| [QQ Music](https://y.qq.com) | Its own terms | Lyrics with word times |
| [Kugou](https://www.kugou.com) | Its own terms | Lyrics with word times |
| [lrcmux](https://lrcmux.dev) | MIT (code) | Lyrics with word times, collected from several services |
| [Unison](https://unison.betterlyrics.org) | Unison Community License 1.0 | Lyrics from Unison, written and timed by its community |
| [Genius](https://genius.com) | Its own terms | Lyrics without times, through the public Genius worker by samidy |
| [Spicy Lyrics](https://spicylyrics.org) | Its own terms | Lyrics with word times, with a free key |
| [Google Translate](https://translate.google.com) | Its own terms | Translated and romanized lyrics, when somebody asks for them |
| [MyMemory](https://mymemory.translated.net) | Its own terms | Translated lyrics, when somebody asks for them |

### Music

| Project | License | What Allstarr uses |
| --- | --- | --- |
| [Spotify](https://www.spotify.com) | Its own terms | Playlists, liked songs, lyrics and song details through your own account |
| [Apple Music](https://music.apple.com) | Its own terms | The public catalog, charts and covers; lyrics, playlists and downloads through your own account |
| [Deezer](https://www.deezer.com) | Its own terms | The public catalog, charts and similar songs; playing and downloads through your own account |
| [Qobuz](https://www.qobuz.com) | Its own terms | The catalog; playing and downloads through your own account |
| [Tidal](https://tidal.com) | Its own terms | The catalog and your own playlists |
| [Monochrome](https://monochrome.st) | Its own terms | Search and playing |
| [ArtistGrid](https://artistgrid.cx) | Its own terms | Its trackers of unreleased songs, and the file hosts they link to |

### Song details, links and listening

| Project | License | What Allstarr uses |
| --- | --- | --- |
| [MusicBrainz](https://musicbrainz.org/doc/About/Data_License) | CC0-1.0 (core data); CC BY-NC-SA 3.0 (supplementary data) | Recording, release and label identification, MusicBrainz tags on added songs, genres and label releases. Data from MusicBrainz, provided by the MetaBrainz Foundation |
| [VideoLAN's MusicBrainz mirror](https://mb.videolan.org) | CC0-1.0 (core data); CC BY-NC-SA 3.0 (supplementary data) | The same MusicBrainz data, asked beside musicbrainz.org to keep the load on both low |
| [ListenBrainz](https://listenbrainz.org) | Its own terms; data published by the MetaBrainz Foundation | Scrobbling, playlists and similar-song suggestions. Data from ListenBrainz, provided by the MetaBrainz Foundation |
| [Last.fm](https://www.last.fm/api/tos) | Last.fm API terms of service | Scrobbling, loved and top tracks, similar songs and tag charts. Data provided by Last.fm |
| [AudioMuse-AI](https://github.com/NeptuneHub/AudioMuse-AI) | AGPL-3.0 | Mixes and similar songs from how your music sounds, when you connect your own copy |
| [song.link (Odesli)](https://odesli.co) | Its own terms | The same song on other services, when turned on |
| [UniTune](https://unitune.art) | Its own terms | The same song on other services, when turned on |
| [MusicLink](https://musiclink.one) | Its own terms | The same song on other services, with your own key |
| [SongPort](https://songport.link) | Its own terms | The same song on other services, with your own key |
| [Telegram](https://telegram.org) | Its own terms | Alerts, when you send them there |
| [GitHub](https://github.com) | Its own terms | The check for a new version, and extensions you add |

## Projects Allstarr builds on

No code of these is in Allstarr, except octo-fiestarr's, which Allstarr began as.

| Project | License | What Allstarr uses |
| --- | --- | --- |
| [Jellyfin](https://jellyfin.org) | GPL-2.0 | A media server Allstarr runs in front of |
| [Navidrome](https://www.navidrome.org) | GPL-3.0 | A media server Allstarr runs in front of |
| [OpenSubsonic](https://opensubsonic.netlify.app) | Apache-2.0 | The API that Subsonic apps speak |
| [octo-fiestarr](https://github.com/bransoned/octo-fiestarr) | GPL-3.0 | The fork of Octo-Fiesta that Allstarr began as |
| [Jellyfin Spotify Import](https://github.com/Viperinius/jellyfin-plugin-spotify-import) | GPL-3.0 | Showed how playlists can be imported |
| [Multi-Scrobbler](https://github.com/FoxxMD/multi-scrobbler) | MIT | Showed how scrobbles can be delivered reliably |
| [Music Assistant](https://github.com/music-assistant/server) | Apache-2.0 | Showed how several music sources can act as one library |

## Refreshing this file

Run `tools/licenses/generate-notices.sh` from the repository root after changing a package, a lock file, a
Dockerfile's base image or system packages, or a font. Components the package managers can't list (fonts, images,
system packages, embedded code, adapted code and services) live in `tools/licenses/curated.json`.
