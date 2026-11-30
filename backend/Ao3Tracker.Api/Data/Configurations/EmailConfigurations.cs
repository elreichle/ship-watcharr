using Ao3Tracker.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ao3Tracker.Api.Data.Configurations;

public class EmailSettingsConfiguration : IEntityTypeConfiguration<EmailSettings>
{
    public void Configure(EntityTypeBuilder<EmailSettings> entity)
    {
        entity.HasKey(s => s.Id);

        // The fixed singleton id, never generated — see Ao3InstanceCredentialConfiguration.
        entity.Property(s => s.Id).ValueGeneratedNever();

        entity.Property(s => s.SmtpHost).HasMaxLength(255).IsRequired();
        entity.Property(s => s.SmtpUsername).HasMaxLength(320).IsRequired();
        entity.Property(s => s.EncryptedSmtpPassword).IsRequired();
        entity.Property(s => s.FromAddress).HasMaxLength(320);
        entity.Property(s => s.SiteAddress).HasMaxLength(2048).IsRequired();

        // One mail account per deployment, held by the database. Added with the table, because
        // SQLite cannot add a check constraint to an existing one without rebuilding it.
        entity.ToTable(t => t.HasCheckConstraint(
            "CK_EmailSettings_SingleRow",
            $"\"Id\" = {EmailSettings.SingletonId}"));
    }
}
