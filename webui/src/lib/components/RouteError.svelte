<!-- A view or form that could not load: the shared error state, named by what is unavailable. -->
<script lang="ts">
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";

  let {
    eyebrow,
    title,
    message,
    onRetry,
  }: {
    eyebrow: string;
    title: string;
    message: string;
    onRetry: () => void | Promise<void>;
  } = $props();
</script>

<ErrorState {title} label={eyebrow} detail={message} onretry={onRetry} />
