using Dotto.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dotto.Infrastructure.Database.Configuration;

public class SessionHistoryConfiguration : IEntityTypeConfiguration<SessionHistory>
{
    public void Configure(EntityTypeBuilder<SessionHistory> builder)
    {
        builder.ToTable("SessionHistories");

        builder.HasKey(h => new { h.AuthorId, h.SessionId });

        builder.Property(h => h.SessionId)
            .IsRequired()
            .HasMaxLength(6);

        builder.Property(h => h.Data)
            .IsRequired()
            .HasColumnType("jsonb");

        // Same-author continuations update Data in place with WHERE CreatedOn = original CreatedOn.
        builder.Property(h => h.CreatedOn)
            .IsRequired();
    }
}
