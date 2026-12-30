using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Providers.Extensions;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Identity;

/// <summary>Takes a provider account out of use, whether somebody removes it or Allstarr drops a connection it made.</summary>
internal static class ProviderAccountRemoval
{
    internal static void MarkRemoved(ProviderAccountRecord account, bool usesSignedSession, DateTimeOffset now)
    {
        account.Enabled = false;
        account.UpdatedAt = now;
        account.Revision++;
        var settings = JsonNode.Parse(account.SettingsJson)?.AsObject() ?? [];
        settings[ProviderAccountSettings.RemovedSetting] = true;
        if (usesSignedSession) settings[ExtensionAccountLeftovers.SessionRemovedSetting] = true;
        account.SettingsJson = settings.ToJsonString();
    }

    // History, matches and scrobble deliveries keep pointing at a removed account, so only an unused one is deleted;
    // the rest stay archived and hidden.
    internal static async Task DeleteIfUnreferencedAsync(AllstarrDbContext context, ProviderAccountRecord account,
        CancellationToken cancellationToken)
    {
        if (await context.PlaybackDeliveryCheckpoints.AnyAsync(item => item.DestinationAccountId == account.Id, cancellationToken))
            return;
        try
        {
            context.ProviderAccounts.Remove(account);
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            context.Entry(account).State = EntityState.Detached;
        }
    }
}
