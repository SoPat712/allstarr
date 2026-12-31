<script lang="ts">
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import credits from "$lib/credits.json";

  type Credit = { name: string; url?: string; version?: string; license?: string; about?: string };
  type Group = { title: string; kind: string; items: Credit[] };

  const groups: Group[] = credits;
  const services = groups.filter(group => group.kind === "service");
  const projects = groups.filter(group => group.kind === "project");
  const software = groups.filter(group => group.kind === "software");
  const repository = "https://github.com/SoPat712/allstarr";
  const allstarr: Credit[] = [
    {
      name: "Allstarr",
      url: "https://projects.joshpatra.me/allstarr",
      license: "GPL-3.0",
      about: "Free and open source",
    },
    { name: "Source code", url: repository, about: "On GitHub, with its issues and releases" },
    { name: "Contributors", url: `${repository}/graphs/contributors`, about: "Everyone whose code is in Allstarr" },
  ];
</script>

{#snippet list(items: Credit[])}
  <ul class="credits">
    {#each items as item (`${item.name} ${item.version ?? ""}`)}
      <li>
        <div>
          {#if item.url}<a href={item.url} target="_blank" rel="noreferrer">{item.name}</a>{:else}<span>
              {item.name}
            </span>{/if}
          {#if item.version}<small>{item.version}</small>{/if}
          {#if item.about}<p>{item.about}</p>{/if}
        </div>
        {#if item.license}<small>{item.license}</small>{/if}
      </li>
    {/each}
  </ul>
{/snippet}

{#snippet card(title: string, description: string, items: Credit[])}
  <section class="settings-card">
    <PageHeader level={3} {title} {description} />
    {@render list(items)}
  </section>
{/snippet}

{@render card("Allstarr", "", allstarr)}
{#each services as group (group.title)}
  {@render card(group.title, "Allstarr asks these from your server, each under its own terms.", group.items)}
{/each}
{#each projects as group (group.title)}
  {@render card(
    group.title,
    "Code Allstarr adapted, servers it works with, and projects that showed how.",
    group.items,
  )}
{/each}
<section class="settings-card">
  <PageHeader
    level={3}
    title="Software inside"
    description="Every package in Allstarr and its helpers, with its license."
  />
  {#each software as group (group.title)}
    <AdvancedFold label={`${group.title} (${group.items.length})`}>{@render list(group.items)}</AdvancedFold>
  {/each}
</section>

<style>
  .credits {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  li {
    display: grid;
    grid-template-columns: minmax(0, 1fr) fit-content(40%);
    align-items: baseline;
    gap: var(--space-4);
    padding: var(--space-3) var(--space-4);
  }
  li + li,
  :global(details) li {
    border-top: 1px solid var(--color-edge);
  }
  li > div {
    min-width: 0;
    overflow-wrap: break-word;
  }
  a,
  span {
    font-size: var(--text-sm);
    font-weight: 500;
  }
  a {
    color: var(--color-signal-text);
    text-decoration: none;
  }
  a:hover {
    text-decoration: underline;
  }
  p,
  small {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  li > small {
    text-align: right;
  }
</style>
