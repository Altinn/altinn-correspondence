using Altinn.Correspondence.Core.Models.Entities;
using Altinn.Correspondence.Persistence.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Altinn.Correspondence.Persistence;

public class ApplicationDbContext : DbContext
{
    public ApplicationDbContext(DbContextOptions options) : base(options)
    {
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        optionsBuilder.ConfigureWarnings(warnings =>
            warnings.Ignore(RelationalEventId.PendingModelChangesWarning));
    }

    public DbSet<AttachmentEntity> Attachments { get; set; }
    public DbSet<AttachmentStatusEntity> AttachmentStatuses { get; set; }
    public DbSet<CorrespondenceAttachmentEntity> CorrespondenceAttachments { get; set; }
    public DbSet<CorrespondenceContentEntity> CorrespondenceContents { get; set; }
    public DbSet<CorrespondenceEntity> Correspondences { get; set; }
    public DbSet<CorrespondenceStatusEntity> CorrespondenceStatuses { get; set; }
    public DbSet<CorrespondenceForwardingEventEntity> CorrespondenceForwardingEvents { get; set; }
    public DbSet<CorrespondenceNotificationEntity> CorrespondenceNotifications { get; set; }
    public DbSet<CorrespondenceReplyOptionEntity> CorrespondenceReplyOptions { get; set; }
    public DbSet<CorrespondenceDeleteEventEntity> CorrespondenceDeleteEvents { get; set; }
    public DbSet<ExternalReferenceEntity> ExternalReferences { get; set; }
    public DbSet<NotificationTemplateEntity> NotificationTemplates { get; set; }
    public DbSet<IdempotencyKeyEntity> IdempotencyKeys { get; set; } = null!;
    public DbSet<ServiceOwnerEntity> ServiceOwners { get; set; }
    public DbSet<StorageProviderEntity> StorageProviders { get; set; }
    public DbSet<CorrespondenceStatusFetchedEntity> CorrespondenceFetches { get; set; }
    public DbSet<ConfidentialReminderEntity> ConfidentialReminders { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("correspondence");

        // Configure StorageProviderEntity to use ServiceOwnerId as FK to ServiceOwnerEntity.Id
        modelBuilder.Entity<ServiceOwnerEntity>()
            .HasMany(so => so.StorageProviders)
            .WithOne()
            .HasForeignKey(sp => sp.ServiceOwnerId)
            .HasPrincipalKey(so => so.Id);

        modelBuilder.Entity<CorrespondenceEntity>()
            .HasIndex(c => new { c.Recipient, c.ResourceId, c.RequestedPublishTime, c.Id })
            .IsDescending(false, false, true, false)
            .HasDatabaseName("IX_Correspondences_Recipient_ResourceId_RequestedPublishTime");

        modelBuilder.Entity<CorrespondenceEntity>()
            .HasIndex(c => new { c.Sender, c.ResourceId, c.RequestedPublishTime, c.Id })
            .IsDescending(false, false, true, false)
            .HasDatabaseName("IX_Correspondences_Sender_ResourceId_RequestedPublishTime");

        modelBuilder.Entity<CorrespondenceEntity>()
            .HasIndex(c => new { c.ServiceOwnerId, c.ResourceId, c.RequestedPublishTime, c.Id })
            .IsDescending(false, false, true, false)
            .HasDatabaseName("IX_Correspondences_ServiceOwnerId_ResourceId_PublishTime");

        // Partial index for the unopened-confidential-correspondence reminder query.
        modelBuilder.Entity<CorrespondenceEntity>()
            .HasIndex(c => new { c.Recipient, c.RequestedPublishTime })
            .HasFilter("\"IsConfidential\" = true")
            .HasDatabaseName("IX_Correspondences_Confidential_Recipient_PublishTime");

        // Ensure simple FK indexes exist for query performance (these are separate from the unique expression indexes)
        modelBuilder.Entity<CorrespondenceDeleteEventEntity>()
            .HasIndex(e => e.CorrespondenceId);
            
        modelBuilder.Entity<CorrespondenceNotificationEntity>()
            .HasIndex(e => e.CorrespondenceId);
            
        modelBuilder.Entity<CorrespondenceForwardingEventEntity>()
            .HasIndex(e => e.CorrespondenceId);

        // Configure unique indexes for event deduplication
        // These indexes enforce uniqueness at full timestamp precision
        
        // CorrespondenceStatusEntity - unique on (CorrespondenceId, Status, StatusChanged, PartyUuid)
        modelBuilder.Entity<CorrespondenceStatusEntity>()
            .HasIndex(nameof(CorrespondenceStatusEntity.CorrespondenceId), 
                     nameof(CorrespondenceStatusEntity.Status), 
                     nameof(CorrespondenceStatusEntity.StatusChanged), 
                     nameof(CorrespondenceStatusEntity.PartyUuid))
            .IsUnique()
            .HasDatabaseName("IX_CorrespondenceStatuses_Unique");

        // CorrespondenceDeleteEventEntity - unique on (CorrespondenceId, EventType, EventOccurred, PartyUuid)
        modelBuilder.Entity<CorrespondenceDeleteEventEntity>()
            .HasIndex(nameof(CorrespondenceDeleteEventEntity.CorrespondenceId),
                     nameof(CorrespondenceDeleteEventEntity.EventType),
                     nameof(CorrespondenceDeleteEventEntity.EventOccurred),
                     nameof(CorrespondenceDeleteEventEntity.PartyUuid))
            .IsUnique()
            .HasDatabaseName("IX_CorrespondenceDeleteEvents_Unique");

        // CorrespondenceNotificationEntity - unique index for synced notifications only
        // Prevents duplicate event syncing from Altinn2
        // Regular notifications (via API) have no uniqueness constraint, allowing multiple notifications/reminders
        modelBuilder.Entity<CorrespondenceNotificationEntity>()
            .HasIndex(nameof(CorrespondenceNotificationEntity.CorrespondenceId),
                     nameof(CorrespondenceNotificationEntity.Altinn2NotificationId),
                     nameof(CorrespondenceNotificationEntity.NotificationAddress),
                     nameof(CorrespondenceNotificationEntity.NotificationChannel),
                     nameof(CorrespondenceNotificationEntity.NotificationSent))
            .IsUnique()
            .HasFilter("\"Altinn2NotificationId\" IS NOT NULL")
            .HasDatabaseName("IX_CorrespondenceNotifications_Synced");

        // CorrespondenceForwardingEventEntity - unique on (CorrespondenceId, ForwardedOnDate, ForwardedByPartyUuid)
        modelBuilder.Entity<CorrespondenceForwardingEventEntity>()
            .HasIndex(nameof(CorrespondenceForwardingEventEntity.CorrespondenceId),
                     nameof(CorrespondenceForwardingEventEntity.ForwardedOnDate),
                     nameof(CorrespondenceForwardingEventEntity.ForwardedByPartyUuid))
            .IsUnique()
            .HasDatabaseName("IX_CorrespondenceForwardingEvents_Unique");

        // CorrespondenceForwardingEventEntity - unique on (CorrespondenceId, ForwardedToEmailAddress, IncludeAttachments)
        // Ensures a correspondence can only be forwarded to a given email address once with and once without attachments
        modelBuilder.Entity<CorrespondenceForwardingEventEntity>()
            .HasIndex(nameof(CorrespondenceForwardingEventEntity.CorrespondenceId),
                     nameof(CorrespondenceForwardingEventEntity.ForwardedToEmailAddress),
                     nameof(CorrespondenceForwardingEventEntity.IncludeAttachments))
            .IsUnique()
            .HasFilter("\"ForwardedToEmailAddress\" IS NOT NULL")
            .HasDatabaseName("IX_CorrespondenceForwardingEvents_CorrespondenceId_ForwardedToEmailAddress_IncludeAttachments_Unique");

        // One active confidential-reminder dialog idempotency key per recipient party
        modelBuilder.Entity<IdempotencyKeyEntity>()
            .HasIndex(k => k.PartyUrn)
            .IsUnique()
            .HasFilter("\"IdempotencyType\" = 7 AND \"PartyUrn\" IS NOT NULL")
            .HasDatabaseName("IX_IdempotencyKeys_PartyUrn_ConfidentialReminderDialog");
    }
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder
            .Properties<DateTimeOffset>()
            .HaveConversion<DateTimeOffsetConverter>();
    }
}
