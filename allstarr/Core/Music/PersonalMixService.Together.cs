using allstarr.Core.ClientEvents;
using allstarr.Core.Intelligence;
using allstarr.Core.Jobs;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

/// <summary>Another listener of the household, and whether each of the two has agreed to a shared mix.</summary>
public sealed record TogetherListener(Guid Id, string Name, bool YouShare, bool TheyShare);

public sealed partial class PersonalMixService
{
    private sealed record TogetherPartner(UserRecord User, ListeningEventRecord[] Events);

    private static IQueryable<UserRecord> Household(AllstarrDbContext db, UserRecord user) => db.Users.AsNoTracking().Where(item =>
        item.Id != user.Id && item.Enabled && !item.IsSynthetic && item.BackendType == user.BackendType && item.BackendInstanceId == user.BackendInstanceId);

    private async Task<IReadOnlyList<Guid>> SharesWithAsync(AllstarrDbContext db, UserRecord user, CancellationToken token)
    {
        var row = await RowAsync(db, user, token);
        return row == null ? [] : System.Text.Json.JsonSerializer.Deserialize<PersonalMixDocument>(row.PayloadJson)?.Together ?? [];
    }

    /// <summary>The other listeners of this household, and who has agreed to share a mix with whom.</summary>
    public async Task<IReadOnlyList<TogetherListener>> TogetherListenersAsync(Guid owner, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        var mine = await SharesWithAsync(db, user, token);
        var result = new List<TogetherListener>();
        foreach (var other in await Household(db, user).OrderBy(item => item.DisplayName).ThenBy(item => item.Id).ToArrayAsync(token))
            result.Add(new(other.Id, other.DisplayName, mine.Contains(other.Id), (await SharesWithAsync(db, other, token)).Contains(user.Id)));
        return result;
    }

    /// <summary>
    /// Agrees, or stops agreeing, to a shared mix with another listener. The mix is made only once both have agreed, and
    /// either one stopping clears it for both.
    /// </summary>
    public async Task SetTogetherAsync(Guid owner, Guid partnerId, bool enabled, CancellationToken token = default)
    {
        UserRecord user, partner;
        await using (var db = await factory.CreateDbContextAsync(token))
        {
            user = await UserAsync(db, owner, token);
            partner = await Household(db, user).SingleOrDefaultAsync(item => item.Id == partnerId, token) ?? throw new KeyNotFoundException();
        }
        bool mutual;
        var write = await writes.AcquireAsync(owner.ToString(), token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var document = await LoadAsync(db, user, token);
            var changed = enabled ? !document.Together.Contains(partnerId) : document.Together.Remove(partnerId);
            if (enabled && changed) document.Together.Add(partnerId);
            if (!enabled) document.Mixes.Remove(PersonalMixRules.Together(partnerId));
            if (changed) await SaveAsync(db, user, document, token);
            mutual = enabled && (await SharesWithAsync(db, partner, token)).Contains(owner);
        }
        finally { await write.DisposeAsync(); }
        if (!enabled) await ClearTogetherAsync(partner, owner, user.DisplayName, token);
        clientEvents?.Publish(owner, ClientEvent.Mix(Id(user, PersonalMixRules.Together(partnerId))));
        if (!mutual || jobQueue == null) return;
        foreach (var (listener, other) in new[] { (user, partnerId), (partner, owner) })
            await jobQueue.EnqueueAsync(new DurableJobEnqueueRequest<Guid>(JobType, $"together:{listener.Id:N}:{other:N}:{clock.UtcNow.ToUnixTimeSeconds() / 900}",
                Id(listener, PersonalMixRules.Together(other)), listener.Id, Priority: -50), token);
    }

    // The other listener keeps a card that says why it emptied, rather than songs chosen from history no longer shared.
    private async Task ClearTogetherAsync(UserRecord listener, Guid stopped, string name, CancellationToken token)
    {
        var write = await writes.AcquireAsync(listener.Id.ToString(), token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var document = await LoadAsync(db, listener, token);
            var kind = PersonalMixRules.Together(stopped);
            if (!document.Mixes.TryGetValue(kind, out var mix) || mix.Songs.Count == 0) return;
            document.Mixes[kind] = mix with { Songs = [], Readiness = new(false, $"{name} stopped sharing this mix.") };
            await SaveAsync(db, listener, document, token);
            clientEvents?.Publish(listener.Id, ClientEvent.Mix(mix.Id));
        }
        finally { await write.DisposeAsync(); }
    }

    /// <summary>Reads, for each listener who agreed back, their plays the shared mix may use.</summary>
    private async Task LoadPartnersAsync(AllstarrDbContext db, UserRecord user, PersonalMixDocument document, GenerationInputs inputs, CancellationToken token)
    {
        foreach (var partnerId in document.Together)
        {
            var kind = PersonalMixRules.Together(partnerId);
            var partner = await Household(db, user).SingleOrDefaultAsync(item => item.Id == partnerId, token);
            if (partner == null) continue;
            inputs.PartnerNames[kind] = partner.DisplayName;
            if (!(await SharesWithAsync(db, partner, token)).Contains(user.Id)) continue;
            var since = clock.UtcNow.AddDays(-MixRecipes.TogetherDays);
            var exclusions = await TasteService.ExclusionsAsync(db, partner.Id, token);
            // The other listener's private listening and left-out playlists stay out of the shared mix too.
            var events = (await Events(db, partner, await taste.UseImportedHistoryAsync(partner.Id, token))
                .Where(item => item.State == ListeningEventState.Completed && item.ListenedAt >= since && item.ListenedAt <= clock.UtcNow)
                .ToArrayAsync(token)).Where(item => !exclusions.Excludes(item)).ToArray();
            inputs.Partners[kind] = new(partner, events);
            foreach (var track in events.GroupBy(item => item.LibraryTrackId).Where(group => group.Key != null)
                .OrderByDescending(group => group.Count()).Take(300)) inputs.HouseholdTracks.Add(track.Key!.Value);
        }
    }
}
