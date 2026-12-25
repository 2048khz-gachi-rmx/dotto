using Dotto.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dotto.Infrastructure.Database.Configuration;

public class AiSessionMessageConfiguration : IEntityTypeConfiguration<AiSessionMessage>
{
    public void Configure(EntityTypeBuilder<AiSessionMessage> builder)
    {
        builder.ToTable("AiSessionMessages");

        builder.HasKey(message => message.MessageId);

        builder.Property(message => message.TranscriptOwnerId)
            .IsRequired();

        builder.Property(message => message.TranscriptSessionId)
            .IsRequired()
            .HasMaxLength(6);
    }
}
