<!-- What the switch for apps built for Allstarr is good for: a look at Songbird, the app made to go with it. -->
<script lang="ts">
  import { adminUrl } from "$lib/admin-url";
  import { Button } from "$lib/components/ui/button";

  const site = "https://projects.joshpatra.me/songbird/";
  const forYou = "Songbird's For You page with daily mixes, moods and new releases";
  const pictures = [
    { name: "for-you-light", alt: forYou, theme: "in-light" },
    { name: "for-you-dark", alt: forYou, theme: "in-dark" },
    { name: "player", alt: "Songbird's player, with lyrics that follow the song", theme: "" },
    { name: "lyrics-translated", alt: "Word-by-word lyrics in Songbird with a translation under each line", theme: "" },
  ];
</script>

<section class="settings-card" aria-labelledby="songbird-title">
  <header><h3 id="songbird-title">Songbird</h3></header>
  <div class="songbird">
    <div class="text">
      <p>
        The app made to go with Allstarr, for iPhone, iPad and Apple Watch: your mixes, word-by-word lyrics and the
        songs from all your services. It's free, and its page says when and where you can get it.
      </p>
      <div class="links">
        <Button variant="outline" size="sm" href={site} target="_blank" rel="noreferrer">See Songbird</Button>
        <a href={`${site}credits/`} target="_blank" rel="noreferrer">Picture credits</a>
      </div>
    </div>
    <div class="pictures">
      {#each pictures as { name, alt, theme } (name)}
        <img
          class={theme}
          src={adminUrl(`/images/songbird/${name}.webp`)}
          {alt}
          width="480"
          height="1044"
          loading="lazy"
        />
      {/each}
    </div>
  </div>
</section>

<style>
  .songbird {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-5) var(--space-6);
    padding: var(--space-5) var(--space-4);
  }
  .text {
    flex: 1 1 14rem;
    min-width: 0;
  }
  p {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .links {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-2) var(--space-4);
    margin-top: var(--space-4);
  }
  .links a:not([data-slot]) {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    text-decoration: underline;
  }
  .pictures {
    display: grid;
    flex: 1 1 18rem;
    max-width: 25rem;
    grid-template-columns: repeat(3, minmax(0, 1fr));
    gap: var(--space-3);
  }
  img {
    width: 100%;
    height: auto;
    border: 1px solid var(--color-edge);
    border-radius: 14px;
  }
  /* The For You page comes in both looks; the other two take their colors from the cover. */
  .in-dark,
  :global(.dark) .in-light {
    display: none;
  }
  :global(.dark) .in-dark {
    display: block;
  }
</style>
