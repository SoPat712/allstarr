using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Favorites;

internal static class FavoriteOwner
{
    // Event keys and records of moved hearts store this, so the same listener always has to get the same text.
    internal static string Fingerprint(UserRecord user)
    {
        string[] values = ["member-v1", user.Id.ToString("N"), user.BackendType.ToLowerInvariant(), user.BackendInstanceId, user.BackendPrincipalId];
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Concat(values.Select(value => $"{Encoding.UTF8.GetByteCount(value)}:{value}")))));
    }

    /// <summary>Whether the listener who changed a heart on service music may still have it carried out.</summary>
    /// <param name="writeFence">Also keeps the listener as they are until the caller's transaction ends.</param>
    internal static async Task<bool> IsCurrentAsync(AllstarrDbContext db, FavoriteEventRecord favorite, bool writeFence,
        bool allowSynthetic, CancellationToken token)
    {
        if (FavoriteDisplaySnapshot.Resource(favorite.ItemId) == null) return true;
        var owner = db.Users.Where(user => user.Id == favorite.OwnerUserId && user.Enabled &&
            user.BackendType == favorite.Protocol && user.BackendInstanceId == favorite.BackendInstanceId &&
            user.BackendPrincipalId == favorite.BackendPrincipalId);
        var synthetic = await owner.Select(user => (bool?)user.IsSynthetic).SingleOrDefaultAsync(token);
        if (synthetic == null || synthetic.Value && !allowSynthetic) return false;
        if (!writeFence) return true;
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Favorite publication requires its write transaction.");
        return await owner.Where(user => user.IsSynthetic == synthetic)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.UpdatedAt, user => user.UpdatedAt), token) == 1;
    }
}
