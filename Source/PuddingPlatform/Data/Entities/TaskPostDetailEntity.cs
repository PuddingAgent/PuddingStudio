using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PuddingPlatform.Data.Entities;

// Join to task_comments by its unique business key. Existing plain comments need no side row.
[Table("task_post_details")]
public sealed class TaskPostDetailEntity
{
    [Key, Column("comment_id")] public required string CommentId { get; set; }
    [Column("reply_to")] public string? ReplyTo { get; set; }
    [Column("mention")] public string? Mention { get; set; }
    [Column("deliverable")] public bool Deliverable { get; set; }
    [Column("file_name")] public string? FileName { get; set; }
    [Column("file_size")] public int FileSize { get; set; }
    [Column("file_data")] public byte[]? FileData { get; set; }
}
