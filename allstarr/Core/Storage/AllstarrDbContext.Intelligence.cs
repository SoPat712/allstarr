using allstarr.Core.ListeningHistory;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Storage;

public sealed partial class AllstarrDbContext
{
    public DbSet<IntelligencePolicyRecord> IntelligencePolicies => Set<IntelligencePolicyRecord>();
    public DbSet<ListeningEventRecord> ListeningEvents => Set<ListeningEventRecord>();
    public DbSet<ListeningHistoryImportRecord> ListeningHistoryImports => Set<ListeningHistoryImportRecord>();
}
