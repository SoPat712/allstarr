using System.ComponentModel;
using System.Text.Json.Serialization;
using allstarr.Core.Enrichment;
using allstarr.Core.Protocols;

namespace allstarr.Core.ClientApiV2;

public sealed record V2LibraryAllowance(
    [property: JsonPropertyName("limited"), Description("False when the household sets no allowance for this listener; the other counts are then 0.")] bool Limited,
    [property: JsonPropertyName("used"), Description("Additions in the current window; an album counts as one. Declined, cancelled and failed ones do not count.")] int Used,
    [property: JsonPropertyName("usedBytes"), Description("Bytes those additions placed in the library.")] long UsedBytes,
    [property: JsonPropertyName("periodDays"), Description("The length of the rolling window.")] int PeriodDays,
    [property: JsonPropertyName("waiting"), Description("Additions in state `waitingForAllowance`; they start by themselves, oldest first, once there is room.")] int Waiting)
{
    [JsonPropertyName("limit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Limit { get; init; }

    [JsonPropertyName("storageBytes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StorageBytes { get; init; }

    [JsonPropertyName("freesAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull),
     Description("While the allowance is used up: when enough of the window's additions leave it for the next one to start.")]
    public DateTimeOffset? FreesAt { get; init; }
}

/// <summary>The listener's add allowance, shared by its route and batched reads.</summary>
public sealed class V2LibraryAllowanceReader(LibraryPromotionService promotions)
{
    public async Task<V2Result> ReadAsync(ProtocolExecutionContext execution)
    {
        try
        {
            var status = await promotions.AllowanceAsync(execution, execution.CancellationToken);
            return new(200, new V2LibraryAllowance(status.Limited, status.Used, status.UsedBytes, status.PeriodDays, status.Waiting)
            {
                Limit = status.Limit,
                StorageBytes = status.StorageBytes,
                FreesAt = status.UsedUp ? status.FreesAt : null
            });
        }
        catch (UnauthorizedAccessException) { return new(404, null); }
    }
}
