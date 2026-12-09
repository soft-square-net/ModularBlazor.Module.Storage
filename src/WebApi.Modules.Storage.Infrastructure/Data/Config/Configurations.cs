using soft.square.net.WebApi.Modules.Storage.Core.ConnectionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.CostAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RestoreAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PlacementAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.HoldAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ImportAggregate;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using soft.square.net.WebApi.Modules.Storage.Core.AccessControl;
using soft.square.net.WebApi.Modules.Storage.Core.BlobAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.Common;
using soft.square.net.WebApi.Modules.Storage.Core.GroupAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ItemAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.OfficeAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.PersonAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.RenditionAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.QuotaAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.ShareAggregate;
using soft.square.net.WebApi.Modules.Storage.Core.UploadAggregate;

namespace soft.square.net.WebApi.Modules.Storage.Infrastructure.Data.Config;

/// <summary>Column lengths shared by several mappings.</summary>
public static class DataSchemaConstants
{
    public const int EnumLength = 20;
}

public sealed class ItemConfiguration : IEntityTypeConfiguration<Item>
{
    public void Configure(EntityTypeBuilder<Item> item)
    {
        item.ToTable("items");
        item.Property(i => i.Id).ValueGeneratedNever();
        item.Property(i => i.Kind).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        item.Property(i => i.Role).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        item.Property(i => i.Scan).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        item.Property(i => i.Name).HasMaxLength(ItemNames.MaxLength);
        item.Property(i => i.NameKey).HasMaxLength(ItemNames.MaxLength);
        item.Property(i => i.Path).HasMaxLength(Item.PathLength);
        item.Property(i => i.OwnerId).HasMaxLength(Item.UserIdLength);
        item.Property(i => i.CreatedBy).HasMaxLength(Item.UserIdLength);
        item.Property(i => i.ModifiedBy).HasMaxLength(Item.UserIdLength);
        item.Property(i => i.DeletedBy).HasMaxLength(Item.UserIdLength);
        item.Property(i => i.ContentType).HasMaxLength(Item.ContentTypeLength);
        item.Property(i => i.Version).IsConcurrencyToken();

        // A name once per folder (deleted items get a key of their own, so no filtered index is needed on any engine).
        item.HasIndex(i => new { i.TenantId, i.ParentId, i.NameKey }).IsUnique();
        item.HasIndex(i => new { i.TenantId, i.Role });
        item.HasIndex(i => new { i.TenantId, i.UnitId });

        item.OwnsMany(i => i.Entries, entry =>
        {
            entry.ToTable("access_entries");
            entry.WithOwner().HasForeignKey("ItemId");
            entry.Property<int>("Id").ValueGeneratedOnAdd();
            entry.HasKey("Id");
            entry.Property(e => e.PrincipalKind).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
            entry.Property(e => e.PrincipalId).HasMaxLength(AccessEntry.PrincipalIdLength);
            entry.Property(e => e.PrincipalScope).HasMaxLength(AccessEntry.PrincipalScopeLength);
            entry.Property(e => e.Type).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
            // "Who has access where": the principal's entries (shared with me, removing a user).
            entry.HasIndex(e => new { e.PrincipalKind, e.PrincipalId });
        });

        item.OwnsMany(i => i.Versions, version =>
        {
            version.ToTable("file_versions");
            version.WithOwner().HasForeignKey("ItemId");
            version.HasKey("ItemId", nameof(FileVersion.Number));
            version.Property(v => v.Number).ValueGeneratedNever();
            version.Property(v => v.BlobKey).HasMaxLength(FileVersion.BlobKeyLength);
            version.Property(v => v.ContentType).HasMaxLength(Item.ContentTypeLength);
            version.Property(v => v.CreatedBy).HasMaxLength(Item.UserIdLength);
            version.HasIndex(v => v.BlobKey);
        });

        // Takedowns, the ended ones too (the file's history); few per file, loaded with it like its versions.
        item.OwnsMany(i => i.Withdrawals, withdrawal =>
        {
            withdrawal.ToTable("file_withdrawals");
            withdrawal.WithOwner().HasForeignKey("ItemId");
            withdrawal.HasKey(w => w.Id);
            withdrawal.Property(w => w.Id).ValueGeneratedNever();
            withdrawal.Property(w => w.Reason).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
            withdrawal.Property(w => w.Note).HasMaxLength(Withdrawal.NoteLength);
            withdrawal.Property(w => w.By).HasMaxLength(Item.UserIdLength);
            withdrawal.Property(w => w.ReinstatedBy).HasMaxLength(Item.UserIdLength);
        });
    }
}

public sealed class StorageGroupConfiguration : IEntityTypeConfiguration<StorageGroup>
{
    public void Configure(EntityTypeBuilder<StorageGroup> group)
    {
        group.ToTable("groups");
        group.Property(g => g.Id).ValueGeneratedNever();
        group.Property(g => g.Name).HasMaxLength(StorageGroup.NameLength);
        group.Property(g => g.NameKey).HasMaxLength(StorageGroup.NameLength);
        group.Property(g => g.Description).HasMaxLength(StorageGroup.DescriptionLength);
        group.Property(g => g.Version).IsConcurrencyToken();
        group.HasIndex(g => new { g.TenantId, g.NameKey }).IsUnique();

        group.OwnsMany(g => g.Members, member =>
        {
            member.ToTable("group_members");
            member.WithOwner().HasForeignKey("GroupId");
            member.HasKey("GroupId", nameof(GroupMember.UserId));
            member.Property(m => m.UserId).HasMaxLength(GroupMember.UserIdLength);
            member.HasIndex(m => m.UserId);
        });
    }
}

public sealed class BlobConfiguration : IEntityTypeConfiguration<Blob>
{
    public void Configure(EntityTypeBuilder<Blob> blob)
    {
        blob.ToTable("blobs");
        blob.Property(b => b.Id).HasMaxLength(FileVersion.BlobKeyLength).ValueGeneratedNever();
        blob.Property(b => b.Location).HasMaxLength(Blob.LocationLength);
        blob.Property(b => b.References).IsConcurrencyToken();
        // Existing rows (before scanning and thumbnails) are clean and have none.
        blob.Property(b => b.Scan).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength).HasDefaultValue(ScanStatus.Clean);
        blob.Property(b => b.Thumbnail).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength).HasDefaultValue(ThumbnailState.None);
        blob.Property(b => b.Threat).HasMaxLength(Blob.ThreatLength);
        blob.Property(b => b.Tier).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength).HasDefaultValue(StorageTier.Hot);
        blob.Property(b => b.RestoreRequired).HasDefaultValue(false);
        blob.Property(b => b.TargetTier).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        blob.Property(b => b.Moves).IsConcurrencyToken();
        blob.Property(b => b.Sha256).HasMaxLength(Blob.Sha256Length);
        blob.Property(b => b.FixityError).HasMaxLength(Blob.FixityErrorLength);
        blob.Ignore(b => b.FixityBroken);
        // The fixity job's queues: blobs without a checksum, and blobs by when they were last verified.
        blob.HasIndex(b => b.Sha256);
        blob.HasIndex(b => b.FixityCheckedAt);
        blob.HasIndex(b => b.PlacementId);
        // The processor's queues.
        blob.HasIndex(b => b.TargetTier);
        blob.HasIndex(b => b.Scan);
        blob.HasIndex(b => b.Thumbnail);
    }
}

public sealed class RenditionConfiguration : IEntityTypeConfiguration<Rendition>
{
    public void Configure(EntityTypeBuilder<Rendition> rendition)
    {
        rendition.ToTable("renditions");
        rendition.Property(r => r.Id).HasMaxLength(Rendition.KeyLength).ValueGeneratedNever();
        rendition.Property(r => r.Version).HasMaxLength(Renditions.VersionLength);
        rendition.Property(r => r.Location).HasMaxLength(Blob.LocationLength);
        // The sweeper's queue.
        rendition.HasIndex(r => r.CheckedAt);
    }
}

public sealed class WopiLockConfiguration : IEntityTypeConfiguration<WopiLock>
{
    public void Configure(EntityTypeBuilder<WopiLock> wopiLock)
    {
        wopiLock.ToTable("wopi_locks");
        wopiLock.Property(l => l.Id).ValueGeneratedNever(); // the file's id: one lock per file
        wopiLock.Property(l => l.Value).HasMaxLength(WopiLock.LockLength);
        wopiLock.Property(l => l.UserId).HasMaxLength(Item.UserIdLength);
        wopiLock.Property(l => l.Revision).IsConcurrencyToken();
    }
}

public sealed class UploadSessionConfiguration : IEntityTypeConfiguration<UploadSession>
{
    public void Configure(EntityTypeBuilder<UploadSession> upload)
    {
        upload.ToTable("uploads");
        upload.Property(u => u.Id).ValueGeneratedNever();
        upload.Property(u => u.Name).HasMaxLength(ItemNames.MaxLength);
        upload.Property(u => u.ContentType).HasMaxLength(Item.ContentTypeLength);
        upload.Property(u => u.Conflict).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        upload.Property(u => u.BlobKey).HasMaxLength(FileVersion.BlobKeyLength);
        upload.Property(u => u.Location).HasMaxLength(Blob.LocationLength);
        upload.Property(u => u.ProviderUploadId).HasMaxLength(1024);
        upload.HasIndex(u => u.PlacementId);
        upload.Property(u => u.Parts).HasMaxLength(UploadSession.PartsLength);
        upload.Property(u => u.CreatedBy).HasMaxLength(Item.UserIdLength);
        upload.Property(u => u.Version).IsConcurrencyToken();
        upload.HasIndex(u => u.ExpiresAt);
    }
}

public sealed class ShareLinkConfiguration : IEntityTypeConfiguration<ShareLink>
{
    public void Configure(EntityTypeBuilder<ShareLink> link)
    {
        link.ToTable("share_links");
        link.Property(l => l.Id).ValueGeneratedNever();
        link.Property(l => l.Token).HasMaxLength(ShareLink.TokenLength);
        link.Property(l => l.CreatedBy).HasMaxLength(Item.UserIdLength);
        link.Property(l => l.PasswordHash).HasMaxLength(200);
        link.Property(l => l.Version).IsConcurrencyToken();
        link.HasIndex(l => l.Token).IsUnique();
        link.HasIndex(l => l.ItemId);
    }
}

public sealed class StorageEventConfiguration : IEntityTypeConfiguration<StorageEvent>
{
    public void Configure(EntityTypeBuilder<StorageEvent> e)
    {
        e.ToTable("events");
        e.Property(x => x.Id).ValueGeneratedOnAdd();
        e.Property(x => x.Type).HasMaxLength(StorageEvent.TypeLength);
        e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        e.Property(x => x.Name).HasMaxLength(ItemNames.MaxLength);
        e.Property(x => x.By).HasMaxLength(Item.UserIdLength);
        e.Property(x => x.Detail).HasMaxLength(StorageEvent.DetailLength);
        e.HasIndex(x => x.At); // retention
    }
}

public sealed class StoragePersonConfiguration : IEntityTypeConfiguration<StoragePerson>
{
    public void Configure(EntityTypeBuilder<StoragePerson> person)
    {
        person.ToTable("people");
        person.Property(p => p.Id).ValueGeneratedNever();
        person.Property(p => p.UserId).HasMaxLength(StoragePerson.UserIdLength);
        person.Property(p => p.Name).HasMaxLength(StoragePerson.NameLength);
        person.Property(p => p.Email).HasMaxLength(StoragePerson.EmailLength);
        person.Property(p => p.SearchKey).HasMaxLength(StoragePerson.NameLength + StoragePerson.EmailLength + 1);
        person.HasIndex(p => new { p.TenantId, p.UserId }).IsUnique();
    }
}

public sealed class HoldConfiguration : IEntityTypeConfiguration<Hold>
{
    public void Configure(EntityTypeBuilder<Hold> hold)
    {
        hold.ToTable("holds");
        hold.Property(h => h.Id).ValueGeneratedNever();
        hold.Property(h => h.Owner).HasMaxLength(Hold.OwnerLength);
        hold.Property(h => h.Reference).HasMaxLength(Hold.ReferenceLength);
        hold.Property(h => h.Reason).HasMaxLength(Hold.ReasonLength);
        hold.Property(h => h.CreatedBy).HasMaxLength(Item.UserIdLength);
        hold.HasIndex(h => h.ItemId);
        hold.HasIndex(h => new { h.Owner, h.Reference });
    }
}

public sealed class PlacementSettingConfiguration : IEntityTypeConfiguration<PlacementSetting>
{
    public void Configure(EntityTypeBuilder<PlacementSetting> placement)
    {
        placement.ToTable("placement_settings");
        placement.Property(p => p.Id).ValueGeneratedNever();
        placement.Property(p => p.Connection).HasMaxLength(PlacementSetting.ConnectionLength);
        placement.Property(p => p.Bucket).HasMaxLength(PlacementSetting.BucketLength);
        placement.Property(p => p.Prefix).HasMaxLength(PlacementSetting.PrefixLength);
        placement.Property(p => p.CoolConnection).HasMaxLength(PlacementSetting.ConnectionLength);
        placement.Property(p => p.CoolBucket).HasMaxLength(PlacementSetting.BucketLength);
        placement.Property(p => p.CoolPrefix).HasMaxLength(PlacementSetting.PrefixLength);
        placement.Property(p => p.ArchiveConnection).HasMaxLength(PlacementSetting.ConnectionLength);
        placement.Property(p => p.ArchiveBucket).HasMaxLength(PlacementSetting.BucketLength);
        placement.Property(p => p.ArchivePrefix).HasMaxLength(PlacementSetting.PrefixLength);
        placement.Property(p => p.DeepConnection).HasMaxLength(PlacementSetting.ConnectionLength);
        placement.Property(p => p.DeepBucket).HasMaxLength(PlacementSetting.BucketLength);
        placement.Property(p => p.DeepPrefix).HasMaxLength(PlacementSetting.PrefixLength);
        placement.Property(p => p.UpdatedBy).HasMaxLength(PlacementSetting.UserIdLength);
        placement.Ignore(p => p.IsEmpty);
        placement.Ignore(p => p.HasTiers);
    }
}

public sealed class ConnectionSettingConfiguration : IEntityTypeConfiguration<ConnectionSetting>
{
    public void Configure(EntityTypeBuilder<ConnectionSetting> connection)
    {
        connection.ToTable("connection_settings");
        connection.Property(c => c.Id).ValueGeneratedNever();
        connection.Property(c => c.Name).HasMaxLength(ConnectionSetting.NameLength);
        connection.Property(c => c.Provider).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        connection.Property(c => c.Mode).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        connection.Property(c => c.ServiceUrl).HasMaxLength(ConnectionSetting.UrlLength);
        connection.Property(c => c.PublicUrl).HasMaxLength(ConnectionSetting.UrlLength);
        connection.Property(c => c.Region).HasMaxLength(ConnectionSetting.RegionLength);
        connection.Property(c => c.StorageClass).HasMaxLength(ConnectionSetting.StorageClassLength);
        connection.Property(c => c.AccessKey).HasMaxLength(ConnectionSetting.AccessKeyLength);
        connection.Property(c => c.SecretRef).HasMaxLength(ConnectionSetting.SecretRefLength);
        connection.Property(c => c.RoleArn).HasMaxLength(ConnectionSetting.RoleArnLength);
        connection.Property(c => c.ExternalId).HasMaxLength(ConnectionSetting.ExternalIdLength);
        connection.Property(c => c.CreatedBy).HasMaxLength(ConnectionSetting.UserIdLength);
        connection.Property(c => c.UpdatedBy).HasMaxLength(ConnectionSetting.UserIdLength);
        connection.Ignore(c => c.HasSecret);
        connection.Ignore(c => c.Stamp);
        connection.HasIndex(c => new { c.TenantId, c.Name }).IsUnique();
    }
}

public sealed class MoveJobConfiguration : IEntityTypeConfiguration<MoveJob>
{
    public void Configure(EntityTypeBuilder<MoveJob> job)
    {
        job.ToTable("move_jobs");
        job.Property(j => j.Id).ValueGeneratedNever();
        job.Property(j => j.Status).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        job.Property(j => j.Source).HasMaxLength(MoveJob.SourceLength);
        job.Property(j => j.LastError).HasMaxLength(MoveJob.ErrorLength);
        job.Property(j => j.StartedBy).HasMaxLength(MoveJob.UserIdLength);
        job.HasIndex(j => new { j.TenantId, j.Status });
    }
}

public sealed class QuotaNodeConfiguration : IEntityTypeConfiguration<QuotaNode>
{
    public void Configure(EntityTypeBuilder<QuotaNode> node)
    {
        node.ToTable("quota_nodes");
        node.Property(n => n.Id).ValueGeneratedNever();
        node.Property(n => n.Scope).HasMaxLength(QuotaNode.ScopeLength);
        node.Property(n => n.Kind).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        node.Property(n => n.Mode).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        node.Property(n => n.Name).HasMaxLength(QuotaNode.NameLength);
        node.Property(n => n.UnitPath).HasMaxLength(QuotaNode.PathLength);
        node.Property(n => n.ParentScope).HasMaxLength(QuotaNode.ScopeLength);
        node.Property(n => n.WarnAt).HasMaxLength(QuotaNode.WarnLength);
        node.Property(n => n.SetBy).HasMaxLength(QuotaNode.UserIdLength);
        node.Property(n => n.Version).IsConcurrencyToken();
        node.Ignore(n => n.WarnLevels);
        node.Ignore(n => n.IsEmpty);
        node.HasIndex(n => new { n.TenantId, n.Scope }).IsUnique();
    }
}

public sealed class UsageCounterConfiguration : IEntityTypeConfiguration<UsageCounter>
{
    public void Configure(EntityTypeBuilder<UsageCounter> counter)
    {
        counter.ToTable("usage_counters");
        counter.HasKey(c => c.Id);
        counter.Property(c => c.Id).ValueGeneratedNever();
        counter.Property(c => c.Scope).HasMaxLength(QuotaNode.ScopeLength);
        counter.HasIndex(c => new { c.TenantId, c.Scope }).IsUnique();
    }
}

public sealed class QuotaReconcileRunConfiguration : IEntityTypeConfiguration<QuotaReconcileRun>
{
    public void Configure(EntityTypeBuilder<QuotaReconcileRun> run)
    {
        run.ToTable("quota_runs");
        run.Property(r => r.Id).ValueGeneratedNever();
        run.Property(r => r.By).HasMaxLength(QuotaNode.UserIdLength);
        run.Property(r => r.Detail).HasMaxLength(QuotaReconcileRun.DetailLength);
        run.HasIndex(r => new { r.TenantId, r.At });
    }
}

public sealed class FolderPlacementConfiguration : IEntityTypeConfiguration<FolderPlacement>
{
    public void Configure(EntityTypeBuilder<FolderPlacement> placement)
    {
        placement.ToTable("folder_placements");
        placement.Property(p => p.Id).ValueGeneratedNever();
        placement.Property(p => p.Connection).HasMaxLength(FolderPlacement.ConnectionLength);
        placement.Property(p => p.Bucket).HasMaxLength(FolderPlacement.BucketLength);
        placement.Property(p => p.Prefix).HasMaxLength(FolderPlacement.PrefixLength);
        placement.Property(p => p.CoolConnection).HasMaxLength(FolderPlacement.ConnectionLength);
        placement.Property(p => p.CoolBucket).HasMaxLength(FolderPlacement.BucketLength);
        placement.Property(p => p.CoolPrefix).HasMaxLength(FolderPlacement.PrefixLength);
        placement.Property(p => p.ArchiveConnection).HasMaxLength(FolderPlacement.ConnectionLength);
        placement.Property(p => p.ArchiveBucket).HasMaxLength(FolderPlacement.BucketLength);
        placement.Property(p => p.ArchivePrefix).HasMaxLength(FolderPlacement.PrefixLength);
        placement.Property(p => p.DeepConnection).HasMaxLength(FolderPlacement.ConnectionLength);
        placement.Property(p => p.DeepBucket).HasMaxLength(FolderPlacement.BucketLength);
        placement.Property(p => p.DeepPrefix).HasMaxLength(FolderPlacement.PrefixLength);
        placement.Property(p => p.UpdatedBy).HasMaxLength(FolderPlacement.UserIdLength);
        placement.Property(p => p.Version).IsConcurrencyToken();
        placement.HasIndex(p => new { p.TenantId, p.FolderId }).IsUnique();
    }
}

public sealed class ImportJobConfiguration : IEntityTypeConfiguration<ImportJob>
{
    public void Configure(EntityTypeBuilder<ImportJob> job)
    {
        job.ToTable("import_jobs");
        job.Property(j => j.Id).ValueGeneratedNever();
        job.Property(j => j.Status).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        job.Property(j => j.Mode).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        job.Property(j => j.Conflict).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        job.Property(j => j.SourceTenant).HasMaxLength(100);
        job.Property(j => j.FileName).HasMaxLength(ImportJob.NameLength);
        job.Property(j => j.ContentType).HasMaxLength(Item.ContentTypeLength);
        job.Property(j => j.Sha256).HasMaxLength(Blob.Sha256Length);
        job.Property(j => j.Ticket).HasMaxLength(ImportJob.TicketLength);
        job.Property(j => j.LastError).HasMaxLength(ImportJob.ErrorLength);
        job.Property(j => j.RequestedBy).HasMaxLength(ImportJob.UserIdLength);
        job.Property(j => j.Version).IsConcurrencyToken();
        job.Ignore(j => j.IsActive);
        // One import per ticket, ever: the second one fails at the database even if two requests raced past the check.
        job.HasIndex(j => new { j.TenantId, j.TicketId }).IsUnique();
        job.HasIndex(j => new { j.TenantId, j.Status });
    }
}

public sealed class RestoreRequestConfiguration : IEntityTypeConfiguration<RestoreRequest>
{
    public void Configure(EntityTypeBuilder<RestoreRequest> request)
    {
        request.ToTable("restore_requests");
        request.Property(r => r.Id).ValueGeneratedNever();
        request.Property(r => r.BlobKey).HasMaxLength(FileVersion.BlobKeyLength);
        request.Property(r => r.Speed).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        request.Property(r => r.Status).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        request.Property(r => r.Provider).HasMaxLength(RestoreRequest.ProviderLength);
        request.Property(r => r.RequestedBy).HasMaxLength(Item.UserIdLength);
        request.Property(r => r.Reason).HasMaxLength(RestoreRequest.ReasonLength);
        request.Property(r => r.Detail).HasMaxLength(RestoreRequest.DetailLength);
        request.HasIndex(r => new { r.TenantId, r.Status });
        request.HasIndex(r => r.BlobKey);
        request.HasIndex(r => r.ItemId);
    }
}

public sealed class PriceEntryConfiguration : IEntityTypeConfiguration<PriceEntry>
{
    public void Configure(EntityTypeBuilder<PriceEntry> price)
    {
        price.ToTable("price_entries");
        price.Property(p => p.Id).ValueGeneratedNever();
        price.Property(p => p.Provider).HasMaxLength(PriceEntry.ProviderLength);
        price.Property(p => p.Tier).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        price.Property(p => p.Currency).HasMaxLength(PriceEntry.CurrencyLength);
        price.Property(p => p.Note).HasMaxLength(PriceEntry.NoteLength);
        price.Property(p => p.UpdatedBy).HasMaxLength(Item.UserIdLength);
        price.Property(p => p.StoragePerGbMonth).HasPrecision(18, 6);
        price.Property(p => p.RestoreBulkPerGb).HasPrecision(18, 6);
        price.Property(p => p.RestoreStandardPerGb).HasPrecision(18, 6);
        price.Property(p => p.RestoreExpeditedPerGb).HasPrecision(18, 6);
        price.Property(p => p.RestoreRequestsPer1000).HasPrecision(18, 6);
        price.HasIndex(p => new { p.TenantId, p.Provider, p.Tier }).IsUnique();
    }
}

public sealed class UsageSnapshotConfiguration : IEntityTypeConfiguration<UsageSnapshot>
{
    public void Configure(EntityTypeBuilder<UsageSnapshot> snapshot)
    {
        snapshot.ToTable("usage_snapshots");
        snapshot.Property(s => s.Id).ValueGeneratedNever();
        snapshot.Property(s => s.ScopeKind).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        snapshot.Property(s => s.ScopeId).HasMaxLength(UsageSnapshot.ScopeIdLength);
        snapshot.Property(s => s.Tier).HasConversion<string>().HasMaxLength(DataSchemaConstants.EnumLength);
        snapshot.Property(s => s.Provider).HasMaxLength(PriceEntry.ProviderLength);
        snapshot.HasIndex(s => new { s.TenantId, s.Day, s.ScopeKind, s.ScopeId, s.Tier, s.Provider }).IsUnique();
        snapshot.HasIndex(s => new { s.TenantId, s.Day });
    }
}
