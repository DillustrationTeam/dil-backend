using ArtCommission.Domain.Common;
using ArtCommission.Domain.Enums;

namespace ArtCommission.Domain.Entities.Commission;

/// <summary>
/// Lưu lịch sử từng phiên bản bản vẽ WIP mà Creator đã nộp cho một Milestone
/// (bao gồm cả các phiên bản bị yêu cầu chỉnh sửa và phiên bản được duyệt).
/// </summary>
public class MilestoneSubmission : BaseEntity
{
    public Guid MilestoneId { get; set; }
    public int Version { get; set; } = 1;
    public MilestoneStatus Status { get; set; } = MilestoneStatus.Submitted;

    /// <summary>URL ảnh WIP gốc (không watermark) trong private bucket — chỉ lưu nội bộ, không trả ra client.</summary>
    public string? OriginalWipUrl { get; set; }

    /// <summary>URL ảnh WIP đã áp Watermark để xem trước an toàn.</summary>
    public string? WipPreviewUrl { get; set; }
    public string? WatermarkedUrl { get; set; }

    /// <summary>Ghi chú của Creator ở phiên bản nộp này.</summary>
    public string? CreatorNote { get; set; }

    /// <summary>Nhận xét yêu cầu sửa của Client (nếu phiên bản bị yêu cầu sửa).</summary>
    public string? RevisionFeedback { get; set; }

    /// <summary>Ảnh redline/khoanh vùng phản hồi của Client (nếu có).</summary>
    public string? RevisionFeedbackImageUrl { get; set; }

    /// <summary>JSON danh sách ghim chú thích (PinAnnotation) của Client (nếu có).</summary>
    public string? RevisionAnnotationsJson { get; set; }

    public DateTimeOffset SubmittedAt { get; set; }
    public DateTimeOffset? ReviewedAt { get; set; }

    // Navigation property
    public Milestone Milestone { get; set; } = null!;
}
