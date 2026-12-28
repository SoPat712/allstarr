import { adminUrl } from "./admin-url";

export type SongClipState = "idle" | "loading" | "playing";

/** One player for every play button in the dashboard, so a second song stops the first. */
class SongClip {
  itemId = $state("");
  status = $state<SongClipState>("idle");
  /** From 0 to 1. */
  progress = $state(0);
  #audio: HTMLAudioElement | null = null;

  stateOf(itemId: string): SongClipState {
    return this.itemId === itemId ? this.status : "idle";
  }

  /** Plays the song's clip, or stops it when it is the one playing. False when the browser or the server refused it. */
  async toggle(itemId: string): Promise<boolean> {
    const same = this.itemId === itemId && this.status !== "idle";
    this.stop();
    if (same) return true;
    const audio = new Audio(adminUrl(`/api/admin/downloads/clip/${encodeURIComponent(itemId)}`));
    this.#audio = audio;
    this.itemId = itemId;
    this.status = "loading";
    const mine = () => this.#audio === audio;
    audio.addEventListener("playing", () => mine() && (this.status = "playing"));
    audio.addEventListener("ended", () => mine() && this.stop());
    audio.addEventListener("timeupdate", () => {
      if (mine() && audio.duration > 0) this.progress = Math.min(1, audio.currentTime / audio.duration);
    });
    try {
      await audio.play();
      return true;
    } catch {
      // Stopping a song that is still loading ends here too, and isn't a failure.
      if (!mine()) return true;
      this.stop();
      return false;
    }
  }

  stop() {
    const audio = this.#audio;
    this.#audio = null;
    this.itemId = "";
    this.status = "idle";
    this.progress = 0;
    if (!audio) return;
    audio.pause();
    audio.removeAttribute("src");
    audio.load();
  }
}

export const songClip = new SongClip();
