// What the Extensions pages ask before an extension or a catalog changes, all in one confirmation dialog.
import type { ExtensionPackage, ExtensionRegistry } from "./api";
import { goBackKeepsSignIn, type GoBack } from "./extensions";

export type ExtensionQuestion =
  | { kind: "goBack"; choice: GoBack }
  | { kind: "reviewAccess"; item: ExtensionPackage }
  | { kind: "activate"; item: ExtensionPackage }
  | { kind: "uninstall"; item: ExtensionPackage }
  | { kind: "removeRegistry"; registry: ExtensionRegistry };

type QuestionText = {
  title: string;
  description: string;
  /** What stays as it is, said in its own line. */
  safe?: string;
  destructive?: boolean;
  confirm: string;
  busy: string;
  /** The toast afterwards; going back opens the review instead. */
  done?: string;
};

export function questionText(question: ExtensionQuestion | null): QuestionText {
  switch (question?.kind) {
    case "goBack": {
      const { from, to } = question.choice;
      const keepsSignIn = goBackKeepsSignIn(question.choice);
      return {
        title: `Go back to ${to.displayName} ${to.version}?`,
        description: `Version ${to.version} replaces version ${from.version} after you review its access. Allstarr won't offer ${from.version} again, only versions after it.${keepsSignIn ? "" : ` Its settings stay. Version ${to.version} came from another catalog, so it uses the sign-in it had there, or asks you to sign in again.`}`,
        safe: keepsSignIn ? "Its accounts and settings stay." : "",
        confirm: "Review and go back",
        busy: "Checking…",
      };
    }
    case "reviewAccess":
      return {
        title: `Review access for ${question.item.displayName}?`,
        description:
          "The extension runtime will stop now and remain disabled until you save a fresh permission review and reactivate it.",
        confirm: "Stop and review",
        busy: "Stopping…",
        done: "Permissions reset. Complete the review before re-enabling.",
      };
    case "activate": {
      const { displayName, previousPackageId, installed } = question.item;
      return {
        title: `Turn on ${displayName}?`,
        description:
          "This starts the extension with the access you approved. You can turn it off or remove it from its source page.",
        confirm: "Turn on",
        busy: "Turning on…",
        done: `${displayName} ${previousPackageId ? "updated and enabled" : installed ? "enabled" : "installed and enabled"}.`,
      };
    }
    case "uninstall":
      return {
        title: `Uninstall ${question.item.displayName}?`,
        description:
          "The package and runtime are removed. Encrypted Source accounts remain available for a later reinstall.",
        destructive: true,
        confirm: "Uninstall",
        busy: "Removing…",
        done: "Extension uninstalled. Saved Source accounts were retained.",
      };
    default:
      return {
        title: `Remove ${question?.registry.name ?? "this registry"}?`,
        description: "You can add this registry URL again later.",
        destructive: true,
        confirm: "Remove registry",
        busy: "Removing…",
        done: "Extension registry removed.",
      };
  }
}
