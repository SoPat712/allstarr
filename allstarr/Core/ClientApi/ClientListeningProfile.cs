using allstarr.Core.Music;

namespace allstarr.Core.ClientApi;

public sealed record ClientTasteStrength(string Name, int Strength);
public sealed record ClientTasteLayer(IReadOnlyList<ClientTasteStrength> Tags, IReadOnlyList<ClientTasteStrength> Artists)
{
    public static ClientTasteLayer From(TasteLayer layer) => new(
        layer.Tags.Select(item => new ClientTasteStrength(item.Name, item.Strength)).ToArray(),
        layer.Artists.Select(item => new ClientTasteStrength(item.Name, item.Strength)).ToArray());
}
