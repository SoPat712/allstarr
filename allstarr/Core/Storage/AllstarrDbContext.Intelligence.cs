using allstarr.Core.Intelligence;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

public sealed partial class AllstarrDbContext
{
    public DbSet<IntelligencePolicyRecord> IntelligencePolicies => Set<IntelligencePolicyRecord>();
    public DbSet<ListeningEventRecord> ListeningEvents => Set<ListeningEventRecord>();
    public DbSet<ListeningIntakeTokenRecord> ListeningIntakeTokens => Set<ListeningIntakeTokenRecord>();
    public DbSet<ListeningHistoryImportRecord> ListeningHistoryImports => Set<ListeningHistoryImportRecord>();
}
