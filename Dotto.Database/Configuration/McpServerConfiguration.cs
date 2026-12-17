using Dotto.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Dotto.Infrastructure.Database.Configuration;

public class McpServerConfiguration : IEntityTypeConfiguration<McpServer>
{
    public void Configure(EntityTypeBuilder<McpServer> builder)
    {
        builder.ToTable("McpServers");

        builder.HasKey(server => new { server.UserId, server.Name });

        builder.Property(server => server.Name)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(server => server.Url)
            .IsRequired()
            .HasMaxLength(2048);

        builder.Property(server => server.ApiKey)
            .HasMaxLength(4096);

        builder.Property(server => server.AuthHeader)
            .HasMaxLength(64);

        builder.Property(server => server.Enabled)
            .IsRequired();

        builder.Property(server => server.CreatedOn)
            .IsRequired();

        builder.Property(server => server.UpdatedOn)
            .IsRequired();
    }
}
