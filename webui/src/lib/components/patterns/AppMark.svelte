<script lang="ts">
  import { adminUrl } from "$lib/admin-url";

  // The Allstarr record. A file rather than inline markup, so it stays out of the first JavaScript download.
  let { size = 44, class: className = "" }: { size?: number; class?: string } = $props();
</script>

<img
  class="app-mark {className}"
  src={adminUrl("/images/providers/brands/allstarr/color.svg")}
  width={size}
  height={size}
  alt=""
  draggable="false"
/>

<style>
  .app-mark {
    display: block;
    flex: none;
  }
</style>
