// Builds the site's guide and API pages from the Markdown in docs/, so the guides have one source.
//
//   node build-docs.mjs <output folder>
//
// docs/README.md becomes docs/, docs/api/* becomes api/, every other guide keeps its path under docs/. Links between
// guides become links between pages, links to other files in the repository go to GitHub, and a link to a guide or
// picture that doesn't exist fails the build.
import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { Marked } from "marked";

const repo = path.resolve(import.meta.dirname, "../..");
const out = path.resolve(process.argv[2] ?? "");
if (!process.argv[2]) throw new Error("usage: node build-docs.mjs <output folder>");

const site = "https://projects.joshpatra.me/allstarr/";
const github = "https://github.com/SoPat712/allstarr";
const sources = execFileSync("git", ["ls-files", "docs/*.md", "docs/**/*.md"], { cwd: repo, encoding: "utf8" })
  .split("\n").filter(Boolean).sort();

// Where a guide lives on the site, as a path from the site's root that ends in a slash.
function pageOf(source) {
  if (source === "docs/README.md") return "docs/";
  if (source === "docs/api/README.md") return "api/";
  const name = source.slice("docs/".length, -".md".length);
  return name.startsWith("api/") ? `${name}/` : `docs/${name}/`;
}
const pages = new Map(sources.map(source => [source, pageOf(source)]));

const escape = text => text.replace(/&/g, "&amp;").replace(/</g, "&lt;").replace(/>/g, "&gt;").replace(/"/g, "&quot;");
const up = page => "../".repeat(page.split("/").length - 1);

// GitHub's heading anchors, so the links the guides already use keep working.
function anchors() {
  const seen = new Map();
  return text => {
    const base = text.trim().toLowerCase().replace(/[^\p{L}\p{N}\s_-]/gu, "").replace(/\s/g, "-");
    const count = seen.get(base) ?? 0;
    seen.set(base, count + 1);
    return count ? `${base}-${count}` : base;
  };
}
const plain = tokens => tokens.map(token => token.tokens ? plain(token.tokens) : token.text ?? "").join("");

const problems = [];
const pictures = new Set();
const wanted = [];

function rewrite(href, source) {
  if (!href || /^([a-z][a-z0-9+.-]*:|\/\/|#)/i.test(href)) return href;
  const [file, anchor] = href.split("#");
  const target = path.posix.normalize(path.posix.join(path.posix.dirname(source), decodeURI(file)));
  const hash = anchor ? `#${anchor}` : "";
  const page = pages.get(target) ?? pages.get(`${target.replace(/\/$/, "")}/README.md`);
  if (page !== undefined) {
    if (anchor) wanted.push({ from: source, page, anchor });
    return (up(pages.get(source)) + page || "./") + hash;
  }
  if (target.startsWith("docs/images/")) {
    if (!fs.existsSync(path.join(repo, target))) problems.push(`${source}: picture ${href} doesn't exist`);
    pictures.add(target);
    return up(pages.get(source)) + target;
  }
  if (target.startsWith("..") || !fs.existsSync(path.join(repo, target))) {
    problems.push(`${source}: link ${href} leads nowhere`);
    return href;
  }
  const kind = fs.statSync(path.join(repo, target)).isDirectory() ? "tree" : "blob";
  return `${github}/${kind}/main/${target.replace(/\/$/, "")}${hash}`;
}

function render(source) {
  const slug = anchors();
  const ids = new Set();
  const headings = [];
  const marked = new Marked({
    gfm: true,
    walkTokens(token) {
      if (token.type === "link" || token.type === "image") token.href = rewrite(token.href, source);
      if (token.type === "html") {
        token.text = token.text.replace(/\b(src|href)="([^"]+)"/g, (_, name, value) => `${name}="${rewrite(value, source)}"`);
      }
    },
    renderer: {
      heading({ tokens, depth }) {
        const text = plain(tokens);
        const id = slug(text);
        ids.add(id);
        headings.push({ depth, text, id });
        return `<h${depth} id="${id}">${this.parser.parseInline(tokens)}</h${depth}>\n`;
      },
      table(token) {
        // A wide table scrolls by itself, not the page.
        const row = (cells, tag) => `<tr>${cells.map(cell =>
          `<${tag}${cell.align ? ` style="text-align:${cell.align}"` : ""}>${this.parser.parseInline(cell.tokens)}</${tag}>`).join("")}</tr>`;
        return `<div class="table-scroll" tabindex="0" role="region" aria-label="Table"><table><thead>${row(token.header, "th")}</thead>` +
          `<tbody>${token.rows.map(cells => row(cells, "td")).join("")}</tbody></table></div>\n`;
      },
    },
  });
  const text = fs.readFileSync(path.join(repo, source), "utf8");
  const html = marked.parse(text);
  const title = headings.find(heading => heading.depth === 1)?.text ?? path.basename(source, ".md");
  const first = marked.lexer(text).find(token => token.type === "paragraph");
  const summary = first ? plain(first.tokens).replace(/\s+/g, " ").trim() : title;
  return { html, title, ids, headings, summary: summary.length > 155 ? `${summary.slice(0, 152).replace(/\s+\S*$/, "")}…` : summary };
}

// The menu is the documentation map itself: its sections and the guides each one lists.
function menu() {
  const groups = [];
  for (const line of fs.readFileSync(path.join(repo, "docs/README.md"), "utf8").split("\n")) {
    const section = /^## (.+)$/.exec(line);
    const item = /^- \[([^\]]+)\]\(([^)#]+\.md)\)/.exec(line);
    if (section) groups.push({ title: section[1], items: [] });
    else if (item && groups.length) {
      const source = path.posix.normalize(path.posix.join("docs", item[2]));
      if (pages.has(source) && !groups.some(group => group.items.some(entry => entry.source === source))) {
        groups.at(-1).items.push({ title: item[1].replace(/`/g, ""), source });
      }
    }
  }
  return groups.filter(group => group.items.length);
}

function shell({ page, title, summary, body, groups, source }) {
  const root = up(page);
  const link = (target, label, current) =>
    `<li><a href="${root}${target}"${current ? ' aria-current="page"' : ""}>${label}</a></li>`;
  const side = groups.map(group => `<h2>${escape(group.title)}</h2>\n<ul>\n${group.items.map(item =>
    `<li><a href="${root + pages.get(item.source) || "./"}"${item.source === source ? ' aria-current="page"' : ""}>${escape(item.title)}</a></li>`)
    .join("\n")}\n</ul>`).join("\n");
  const inApi = page.startsWith("api/");
  return `<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>${escape(title)} · Allstarr</title>
  <meta name="description" content="${escape(summary)}">
  <meta name="color-scheme" content="light dark">
  <meta name="theme-color" content="#f8fafd" media="(prefers-color-scheme: light)">
  <meta name="theme-color" content="#111318" media="(prefers-color-scheme: dark)">
  <meta name="referrer" content="strict-origin-when-cross-origin">
  <link rel="canonical" href="${site}${page}">
  <link rel="icon" href="${root}assets/logo.svg" type="image/svg+xml">
  <link rel="preload" href="${root}assets/fonts/roboto-latin.woff2" as="font" type="font/woff2" crossorigin>
  <link rel="stylesheet" href="${root}assets/site.css">
</head>
<body>
  <a class="skip-link" href="#main">Skip to content</a>

  <header class="site-header">
    <div class="wrap">
      <a class="brand" href="${root || "./"}" aria-label="Allstarr home">
        <img src="${root}assets/logo.svg" alt="" width="32" height="32">
        <span>Allstarr</span>
      </a>
      <nav class="site-nav" aria-label="Main">
        <ul>
          <li class="optional"><a href="${root}#install">Install</a></li>
          ${link("docs/", "Guides", !inApi)}
          ${link("api/", "API", inApi)}
          <li class="secondary"><a href="${root}privacy/">Privacy</a></li>
          <li><a href="${github}">GitHub</a></li>
        </ul>
      </nav>
    </div>
  </header>

  <div class="wrap guide">
    <nav class="guide-menu" aria-label="Guides">
      <details>
        <summary>All guides</summary>
${side}
      </details>
    </nav>
    <main id="main">
      <article class="prose guide-text">
${body}
      </article>
    </main>
  </div>

  <footer class="site-footer">
    <div class="wrap">
      <ul>
        <li><a href="${root}docs/">Guides</a></li>
        <li><a href="${root}api/">API</a></li>
        <li><a href="${root}privacy/">Privacy</a></li>
        <li><a href="${github}/blob/main/SECURITY.md">Security</a></li>
        <li><a href="${github}/blob/main/LICENSE">License (GPL-3.0)</a></li>
        <li><a href="${github}">GitHub</a></li>
        <li><a href="mailto:allstarr@joshpatra.me">Contact</a></li>
      </ul>
      <p>Allstarr is free software under the GPL-3.0 license. Service names belong to their owners; Allstarr isn't affiliated with them. This site sets no cookies and has no tracking.</p>
    </div>
  </footer>
  <script>
    // The menu is open beside the text on a wide screen and folded above it on a narrow one.
    const menu = document.querySelector(".guide-menu details");
    const wide = matchMedia("(min-width: 900px)");
    const place = () => { menu.open = wide.matches; };
    place();
    wide.addEventListener("change", place);
  </script>
</body>
</html>
`;
}

const groups = menu();
const built = new Map();
for (const source of sources) built.set(source, render(source));

for (const { from, page, anchor } of wanted) {
  const target = [...pages].find(([, value]) => value === page)[0];
  if (!built.get(target).ids.has(decodeURIComponent(anchor))) problems.push(`${from}: no heading #${anchor} in ${target}`);
}
if (problems.length) {
  console.error(problems.join("\n"));
  process.exit(1);
}

for (const [source, page] of pages) {
  const { html, title, summary } = built.get(source);
  const file = path.join(out, page, "index.html");
  fs.mkdirSync(path.dirname(file), { recursive: true });
  fs.writeFileSync(file, shell({ page, title, summary, body: html, groups, source }));
}
for (const picture of pictures) {
  fs.mkdirSync(path.dirname(path.join(out, picture)), { recursive: true });
  fs.copyFileSync(path.join(repo, picture), path.join(out, picture));
}
console.log(`${pages.size} pages and ${pictures.size} pictures written to ${out}`);
