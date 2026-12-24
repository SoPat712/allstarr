<!-- A step's place in a list of things to do: its number, or a tick once it is done. -->
<script lang="ts">
  let { number, done = false }: { number: number; done?: boolean } = $props();
</script>

<span class="step-mark">{done ? "✓" : number}</span>

<style>
  .step-mark {
    display: grid;
    width: 28px;
    height: 28px;
    flex: 0 0 auto;
    place-items: center;
    border-radius: 50%;
    background: var(--color-panel-raised);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-variant-numeric: tabular-nums;
  }
</style>
