using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace PuddingPlatform.Data.Entities;

[Table("workspace_artifacts")]
public sealed class ArtifactFile
{
    [Key, Column("artifact_id")] public required string ArtifactId { get; init; }
    [Column("workspace_id")] public required string WorkspaceId { get; init; }
    [Column("task_id")] public string? TaskId { get; init; }
    [Column("release_id")] public string? ReleaseId { get; set; }
    [Column("name")] public required string Name { get; init; }
    [Column("platform")] public required string Platform { get; init; }
    [Column("version")] public string? Version { get; init; }
    [Column("commit_sha")] public string? CommitSha { get; init; }
    [Column("size_bytes")] public long SizeBytes { get; init; }
    [Column("sha256")] public required string Sha256 { get; init; }
    [Column("content_type")] public required string ContentType { get; init; }
    [JsonIgnore, Column("storage_rel_path")] public string StorageRelPath { get; init; } = "";
    [Column("channel")] public required string Channel { get; set; }
    [Column("uploaded_by")] public required string UploadedBy { get; init; }
    [Column("created_at_utc")] public DateTimeOffset CreatedAtUtc { get; init; }
    [Column("expires_at_utc")] public DateTimeOffset? ExpiresAtUtc { get; init; }
}

[Table("workspace_releases")]
public sealed class ArtifactRelease
{
    [Key, Column("release_id")] public required string ReleaseId { get; init; }
    [Column("workspace_id")] public required string WorkspaceId { get; init; }
    [Column("tag")] public required string Tag { get; init; }
    [Column("title")] public required string Title { get; init; }
    [Column("notes_markdown")] public required string NotesMarkdown { get; set; }
    [Column("is_prerelease")] public bool IsPrerelease { get; init; }
    [Column("published_by")] public string? PublishedBy { get; set; }
    [Column("published_at_utc")] public DateTimeOffset? PublishedAtUtc { get; set; }
}

[Table("workspace_artifact_share_links")]
public sealed class ArtifactShareLink
{
    [Key, Column("share_id")] public required string ShareId { get; init; }
    [Column("workspace_id")] public required string WorkspaceId { get; init; }
    [Column("artifact_id")] public required string ArtifactId { get; init; }
    [JsonIgnore, Column("token_hash")] public string TokenHash { get; init; } = "";
    [Column("max_downloads")] public int? MaxDownloads { get; init; }
    [Column("download_count")] public int DownloadCount { get; set; }
    [Column("expires_at_utc")] public DateTimeOffset ExpiresAtUtc { get; init; }
    [Column("created_by")] public required string CreatedBy { get; init; }
    [Column("revoked_at_utc")] public DateTimeOffset? RevokedAtUtc { get; set; }
}

internal static class ArtifactCatalogModel
{
    internal static void Configure(ModelBuilder model)
    {
        var instant = new ValueConverter<DateTimeOffset, long>(
            date => date.ToUnixTimeMilliseconds(), ms => DateTimeOffset.FromUnixTimeMilliseconds(ms));
        var files = model.Entity<ArtifactFile>();
        files.Property(x => x.CreatedAtUtc).HasConversion(instant);
        files.Property(x => x.ExpiresAtUtc).HasConversion(instant);
        files.HasIndex(x => new { x.WorkspaceId, x.CreatedAtUtc }).HasDatabaseName("ix_artifact_list");
        files.HasIndex(x => new { x.WorkspaceId, x.ReleaseId }).HasDatabaseName("ix_artifact_release");

        var releases = model.Entity<ArtifactRelease>();
        releases.Property(x => x.PublishedAtUtc).HasConversion(instant);
        releases.HasIndex(x => new { x.WorkspaceId, x.Tag }).IsUnique().HasDatabaseName("ix_release_tag");

        var shares = model.Entity<ArtifactShareLink>();
        shares.Property(x => x.ExpiresAtUtc).HasConversion(instant);
        shares.Property(x => x.RevokedAtUtc).HasConversion(instant);
        shares.HasIndex(x => new { x.WorkspaceId, x.ArtifactId }).HasDatabaseName("ix_artifact_links");
    }
}
