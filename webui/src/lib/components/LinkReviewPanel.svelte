<script lang="ts" generics="R extends LinkRow<S>, S extends LinkService">
  import Fact from "$lib/components/patterns/Fact.svelte";
  import Facts from "$lib/components/patterns/Facts.svelte";
  import type { ProviderDefinition } from "$lib/api";
  import { formatLocalDateTime } from "$lib/dates";
  import {
    linkScopes,
    linkSections,
    type LinkReview,
    type LinkRow,
    type LinkScope,
    type LinkService,
  } from "$lib/link-review";
  import { findProviderDefinition } from "$lib/sources";
  import MediaArtwork from "$lib/components/MediaArtwork.svelte";
  import ProviderMark from "$lib/components/ProviderMark.svelte";
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import SplitButton from "$lib/components/patterns/SplitButton.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import { Button } from "$lib/components/ui/button";

  let {
    open = $bindable(false),
    review,
    row,
    providers,
    loading = false,
    error = "",
    busy = "",
    onanswer,
    onundo,
    onretry,
    onPrevious,
    onNext,
  }: {
    open?: boolean;
    review: LinkReview<R, S>;
    row: R | null;
    providers: ProviderDefinition[];
    loading?: boolean;
    error?: string;
    busy?: string;
    onanswer: (service: S, same: boolean, scope: LinkScope) => void;
    onundo: (service: S) => void;
    onretry: () => void;
    onPrevious?: () => void;
    onNext?: () => void;
  } = $props();

  // One choice of who an answer is for covers both buttons, as song matches do.
  let scope = $state<string>("household");
  const words = $derived(review.words);
  const name = $derived(row ? review.name(row) : "");
  const sections = $derived(row ? linkSections(row.services, words) : []);
  const asking = $derived(sections.some(section => section.id === "ask"));
  const checkedAt = $derived(row?.checkedAt ?? row?.services.find(service => service.checkedAt)?.checkedAt);
  const key = (service: S) => `${service.providerId}:${review.key(service)}`;
</script>

<SidePanel
  bind:open
  title={name || (review.kind === "artists" ? "Artist" : "Album")}
  description={row ? review.facts(row) : undefined}
  navigationLabel={words.one}
  {onPrevious}
  {onNext}
>
  {#snippet artwork()}<MediaArtwork
      class={review.kind === "artists" ? "round-art" : ""}
      url={row?.imageUrl}
      fallback={name.trim()[0]?.toUpperCase() ?? "?"}
    />{/snippet}
  {#if error}<ErrorState administrator title={`This ${words.one} could not load`} detail={error} {onretry} />
  {:else if !row || (loading && !row.services.length)}<RowsSkeleton count={3} />
  {:else}
    <div class="link-review">
      {#if asking}<p class="how">
          <strong>How this works.</strong>
          {words.how}
        </p>{/if}
      {#each sections as section (section.id)}
        <section aria-label={section.label}>
          <h3 class="sec-label">{section.label}</h3>
          <ul class="links">
            {#each section.services as service (key(service))}
              {@const cover = review.serviceCover?.(service)}
              {#snippet mark(decorative: boolean)}<ProviderMark
                  {decorative}
                  id={service.providerId}
                  definition={findProviderDefinition(providers, service.providerId)}
                  label={service.providerName}
                />{/snippet}
              <li class="link" class:ask={section.id === "ask"} class:covered={cover}>
                {#if cover}<MediaArtwork
                    url={cover.url}
                    fallback={review.serviceName(service).trim()[0]?.toUpperCase() ?? "?"}
                  />{:else}{@render mark(false)}{/if}
                <div class="link-copy">
                  {#if cover}<strong>{review.serviceName(service)}</strong>
                    <small class="on-service">{@render mark(true)}{cover.facts}</small>
                  {:else}<strong>{review.serviceName(service)} · {service.providerName}</strong>{/if}
                  <small>{review.serviceDetail(service)}</small>
                  {#each section.id === "ask" ? (review.differences?.(service) ?? []) : [] as side (side.label)}
                    <div class="side">
                      <span>{side.label}</span>
                      <ul>
                        {#each side.items as item}<li>{item}</li>{/each}
                      </ul>
                    </div>
                  {/each}
                </div>
                <div class="link-actions">
                  {#if section.id === "ask"}
                    <SplitButton
                      label={words.same}
                      options={linkScopes}
                      bind:value={scope}
                      disabled={Boolean(busy)}
                      onclick={() => onanswer(service, true, scope as LinkScope)}
                    />
                    <Button
                      variant="outline"
                      size="sm"
                      disabled={Boolean(busy)}
                      onclick={() => onanswer(service, false, scope as LinkScope)}
                    >
                      Not the same
                    </Button>
                  {:else if section.id !== "decisions"}
                    <Button
                      variant="outline"
                      size="sm"
                      disabled={Boolean(busy)}
                      onclick={() => onanswer(service, false, scope as LinkScope)}
                    >
                      Not the same
                    </Button>
                  {:else}
                    <Button variant="text" size="sm" disabled={Boolean(busy)} onclick={() => onundo(service)}>
                      Undo
                    </Button>
                  {/if}
                </div>
              </li>
            {/each}
          </ul>
        </section>
      {:else}<p class="none">
          {words.none}
        </p>{/each}
      <Facts>
        <Fact label="In apps now">{review.inAppsNow(row)}</Fact>
        {#if checkedAt}<Fact label="Checked">
            <time datetime={checkedAt}>{formatLocalDateTime(checkedAt)}</time>
          </Fact>{/if}
      </Facts>
    </div>
  {/if}
</SidePanel>

<style>
  :global(.round-art) {
    border-radius: 50%;
  }
  .link-review {
    display: grid;
    gap: var(--space-5);
  }
  .how {
    margin: 0;
    border-radius: var(--radius-md);
    padding: var(--space-3);
    background: var(--color-panel-raised);
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .how strong {
    color: var(--color-ink);
    font-weight: 600;
  }
  .links {
    display: grid;
    gap: var(--space-2);
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .link {
    display: grid;
    grid-template-columns: 32px minmax(0, 1fr);
    gap: var(--space-2) var(--space-3);
    align-items: center;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    padding: var(--space-3);
  }
  .link.ask {
    border-color: color-mix(in srgb, var(--warning) 45%, var(--color-edge));
    box-shadow: inset 3px 0 var(--warning);
  }
  .link :global(.provider-mark) {
    width: 32px;
    height: 32px;
  }
  .link.covered {
    grid-template-columns: 56px minmax(0, 1fr);
    align-items: start;
  }
  .link > :global(.media-art) {
    width: 56px;
    height: 56px;
  }
  .on-service {
    display: flex !important;
    align-items: center;
    gap: var(--space-1);
  }
  .link .on-service :global(.provider-mark) {
    width: 16px;
    height: 16px;
  }
  .link-copy {
    min-width: 0;
  }
  .link-copy strong {
    display: block;
    font-weight: 500;
    overflow-wrap: anywhere;
  }
  .link-copy small {
    display: block;
    margin-top: 2px;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.45;
  }
  .side {
    margin-top: var(--space-2);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .side span {
    color: var(--color-ink-muted);
  }
  .side ul {
    margin: 0;
    padding: 0;
    list-style: none;
    overflow-wrap: anywhere;
  }
  .link-actions {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-2);
    align-items: center;
    grid-column: 2;
  }
  .link-actions :global(button) {
    min-height: 36px;
    height: auto;
    padding-inline: var(--space-3);
    font-size: 0.8125rem;
  }
  @media (max-width: 899px) {
    .link-actions :global(button) {
      min-height: 44px;
    }
  }
  .none {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
</style>
