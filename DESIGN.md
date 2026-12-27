# Allstarr WebUI design system

## Product stance

I think of Allstarr as a music control room. Every route must quickly answer:

1. What is happening?
2. Which library, user, source, and account are involved?
3. Is it healthy and complete?
4. What can I safely do next?

## Visual system

Use Google Material 3 as the interaction and visual grammar, but adapt it to Allstarr instead of copying it component by component.

- Role-based `--md-sys-color-*` tokens own light and dark themes.
- Allstarr blue is the only general action accent. Provider marks and music artwork provide the wider palette.
- Tonal surfaces communicate grouping. General panels do not use decorative glass, glow, gradients, or heavy shadows.
- Use Roboto for text and Roboto Flex for headings (both ship with the dashboard), restrained type sizes, sentence case, and short operational copy.
- Shapes follow Material roles: 8px fields, 12px compact containers, 16px panels and dialogs, 24px sheets on phones, and full pills only for buttons, badges, and navigation indicators.
- Theme defaults to the operating-system preference and offers explicit System, Light, and Dark choices.

## Shared components

- Keep the existing Svelte, Bits UI, Tailwind, shadcn-style primitives, and Lucide stack. Don't add Material Web and end up duplicating the control layer.
- Routes compose shared Button, Checkbox, ChoiceGroup, Select, Dialog, Menu, Tabs, Badge, Progress, Skeleton, and table patterns. They do not restyle raw controls.
- Page-level patterns such as side panels, page status bars, empty and error states, advanced folds and row skeletons live in `webui/src/lib/components/patterns/`. Reuse them before writing route CSS.
- Each pattern has exactly one component, and pages don't rebuild it:
  - `DataTable` for every table: column list, sortable headers with a direction arrow, the action column and the narrow-screen layout. A table sorts from its headers, never from a separate sort list beside them; only a layout that hides the headers (a phone's stacked rows) offers the same orders in one compact sort list.
  - `Input` and `Textarea` (`ui/input`) inside `Field` (label, help, error) for every text box.
  - `AppDialog` for every dialog (sizes sm, md, lg); `ConfirmDialog` for every confirmation.
  - `OverflowMenu` for every "⋯" menu, named "Actions for …", destructive actions last. A menu holds only what has no visible control: an action with a button on the page, or a setting with a switch, stays out of it. Past five or so entries, give related actions the same `section` so a line separates the groups, and fold variants of one action (three exports, say) into one entry with a `submenu`.
  - `Notice` for every inline message (info, ok, warn, error).
  - `ChoiceGroup` for every set of answers where one applies (`ui/radio-group` underneath): a card per answer with its label and description, stacked or side by side, arrow keys to move. Artwork or a service mark goes in its `media` slot.
  - `ScopeChoice` whenever something applies to one listener or the whole household. Its two answers read the way Sources → Accounts describes an account: **Only you** (or **Only Alex** for someone else) and **Everyone in the household**. Menus that pick a scope use the same words (`scopeLabel`).
  - `PageHeader` for every section header; `InlineLoading` for a part of a page that is loading.
  - `Facts` (with `Fact` for a value that needs markup) for every label and value list. The grid layout keeps labels in one column as wide as the longest label and wraps a long value in its own column, with each label above its value on phones; `inline` puts the facts on one line; `tiles` is for counts and measurements; `dense` packs technical details closer; `code` marks identifiers and paths.
  - `CopyButton` for every copy action, and `copyText` for a copy from a menu. Both fall back to the browser's copy command where the Clipboard API is missing, as it is on a dashboard opened over plain HTTP, and highlight the value when nothing could be copied.
- When a page needs something a shared component can't do, extend the component; don't fork it.
- The component gallery shows every shared piece with normal text, long text and nothing in it, at the page's width and in 720, 480 and 320px boxes (the room a page has beside a side panel). Open it with `npm run gallery` in `webui/`. It's a separate page that isn't part of the dashboard's build. A new shared piece, or a new state of one, gets a gallery entry in `webui/tests/gallery/Gallery.svelte`, and its layout follows its own width, not the window's: give a grid column `minmax(0, 1fr)`, let long names wrap or cut off, and move actions under the text when the box is narrow.
- Provider identity uses the existing provider mark and artwork components.
- Creative canvas effects need a GPL-compatible implementation or license. I don't vendor Canvas UI, since its Commons Clause adds distribution restrictions that conflict with this repository's GPL terms.

## Geometry

- `--workspace-gutter` owns the outer content track, `--surface-gutter` owns panel insets, and `--section-gap` owns the vertical and horizontal rhythm between peer surfaces. Route CSS must reuse these tokens instead of introducing nearby fixed values.
- Route tabs span the same content track as the route header and primary surface. At compact widths they scroll horizontally with 44px minimum targets instead of shrinking labels or overflowing the viewport.
- Panel headings use two tracks: flexible title and context on the left, actions or status on the right. Below 650px, actions move to a full-width grid beneath the copy; an unpaired final action spans the grid.
- Peer dashboard cards use equal columns unless the task hierarchy documents a deliberate primary surface. A single grid item expands to the available track instead of retaining an empty half-column.
- Regular controls use the `--control-md` height: 36px, and 40px with a 44px tap area on touch screens and below 900px, where text fields are 44px themselves. Labels, controls, helper text, and footer actions align within a shared field grid.
- Settings rows (`.settings-row` inside a `.settings-card`) follow one rule in `app.css`; pages don't set their own row columns. A row names its control's width with `data-control`: `compact` (the default: switch, select, short field, button), `wide` (segmented choices such as the three-way switch) or `block` (lists, quality ladders, checklists). The card's own width decides the layout: a compact control sits beside its label from 36rem, a wide one only from 52rem, a block one always below. Below the label, a control starts at the label's edge, so a label is never squeezed into a narrow column. A switch stays beside its label at every width.
- The compact bottom navigation reserves `--mobile-nav-height` on the scrolling workspace so terminal content and actions remain fully visible above it.
- The compact bottom navigation keeps Home, Library, For you, Activity, and **More** in equal-width tracks derived from its contents. Listening settings, Sources, Settings (for administrators), Report a problem, appearance, and session controls live in the More sheet instead of crowding the primary bar.
- Only one primary navigation is visible at a time: the sidebar above 760px, or bottom navigation at 760px and below. Desktop sidebar styles must not target the mobile navigation. The More sheet closes when leaving the compact layout and restores focus to a visible navigation control.
- The desktop sidebar stays fixed to the viewport while the page scrolls. In short windows, its destination list scrolls independently so the logo, collapse control and profile remain reachable.
- Data surfaces grow with sparse content and cap their height only when a real list needs internal scrolling. Don't use empty viewport-filling panels as decoration.

## Information architecture

- **Home:** current playback and listeners first, each with its source and scrobble delivery. What needs attention follows, then the new-version notice and the setup overview for administrators or the first steps for a listener, this week and recent activity, and mixes.
- **Library:** Playlists, Smart playlists, Matches, Cached, Kept, To library, Duplicates, Damaged, Replace songs, Lyrics and covers, Wanted and Move your music share one task vocabulary and aligned tables. Duplicates lists songs the library holds more than once, opens a song's copies in a side panel, and confirms moving copies aside inside that panel; held copies are restored from the same page. Damaged lists library songs whose file has a part that can't be read, where it breaks and the file's path; it can check a file again or hide it, and never changes a file. Replace songs swaps one library song for another version: one panel holds the song, the reason and the versions with their length, sound and size, and beside them (below on a phone) plays both files at the same place with their lyrics; picking another version never leaves it; replacing, undoing and deleting the old file are separate buttons, and only deleting asks again. Lyrics and covers lists songs without lyrics and albums without a cover; it looks for a suggestion only when asked, shows it in a side panel, saves only the lyrics someone approves, and leaves adding a cover to the person. Listeners see Playlists, Smart playlists, Matches, To library, Wanted and Move your music.
- **For you:** owns mixes, New releases, Your taste, Recap and History. Listening-history import belongs under Recap; History lists, corrects and removes single plays. AudioMuse has no page of its own; its connection lives in **Settings → Mixes and discovery**. The old `#/intelligence` address opens For you.
- **Sources:** Services owns service configuration, diagnostics and extension packages (**Add extension**). Accounts lists one row per sign-in someone added and explains its scope, Personal or Shared, in plain language; a connection an extension makes by itself stays with its service. Source states use one vocabulary everywhere: Working, Partly working, Sign in needed, Not working, Off and Not checked yet, with a rate limit shown as **Paused by the service**. Source order lives in **Settings → Music sources**.
- **Activity:** outcome, actor, target, duration, and time are primary; technical payloads are progressive detail.
- **Settings:** one list of categories grouped as You, Everyone and This server, each with a line saying what's set, and one page per category. Listeners see only their own categories. Each page carries one scope chip (Just you, Everyone or This server). Changes save as they are made, with Undo for ordinary values. Controls for one playlist, match or account stay near the data they affect.

## Interaction rules

- One clear primary action per task area.
- Prefer dense lists and tables when comparison matters; save spacious guidance for onboarding and empty states.
- Modals protect destructive or interrupting work only. Routine configuration stays inline or in a route-level detail pane.
- Administrative Jellyfin controls appear only when the authenticated backend permission explicitly allows them. The UI never infers authorization.
- Loading uses skeletons; empty states explain the next action; errors name both the problem and recovery.

## Motion

- Use 150–250ms Material-style state transitions for selection, reveal, progress, and completion.
- No decorative page-load choreography, looping control animation, or movement that reorders content under the pointer.
- Respect reduced motion. Expensive media effects are lazy, bounded, paused off-screen, and disposable on unmount.

## Quality bar

- Core tasks work at 320px, keyboard-only, reduced-motion, light, and dark themes.
- Status is never color-only.
- Tables share gutters, row heights, alignment, and action placement.
- Playlist details distinguish the complete mapped listener view from the native backend playlist. Routes show one active choice plus verified alternatives; native materialization eligibility is supporting detail, not part of the track title.
- Shared-system changes should delete route-specific CSS over time and keep the current JS/CSS budgets green.
