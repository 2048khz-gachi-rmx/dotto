using System.Reflection;
using Dotto.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Dotto.Infrastructure.Database;

public class DottoDbContext : DbContext
{
    public DbSet<ChannelFlags> ChannelFlags { get; init; }
    public DbSet<DownloadedMediaRecord> DownloadedMedia { get; init; }
    public DbSet<ConfigurationOverride> ConfigurationOverrides { get; init; }
    /// <summary>Stored AI transcripts; same-author continuations update a row in place.</summary>
    public DbSet<SessionHistory> SessionHistories { get; init; }

    /// <summary>Delivered Discord AI message ids mapped to their transcript (owner, session id).</summary>
    public DbSet<AiSessionMessage> AiSessionMessages { get; init; }
    public DbSet<McpServer> McpServers { get; init; }

    public DottoDbContext(DbContextOptions options) : base(options)
    {
    }
    
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(Assembly.GetExecutingAssembly());
    }
}