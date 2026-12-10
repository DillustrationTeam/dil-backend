using ArtCommission.Domain.Common;

namespace ArtCommission.Domain.Entities.Dispute;

public class SubmissionDispute : BaseEntity
{
    public Guid EventId { get; set; }
    public Guid? SubmissionId { get; set; }
    public string? SubmissionTitleSnapshot { get; set; }
    public string? ArtworkImageUrlSnapshot { get; set; }
    public Guid RaisedById { get; set; }
    public string Category { get; set; } = "Other";    // AiArt, Copyright, VoteFraud, RuleViolation, ScoreAppeal, Other
    /// <summary>
    /// Nguồn gốc hồ sơ: "User" (người dùng gửi) hoặc "System" (hệ thống tự phát hiện
    /// chênh lệch điểm chấm). Dùng để tách quy trình phân xử.
    /// </summary>
    public string Source { get; set; } = Enums.SubmissionDisputeSource.User;
    public string Priority { get; set; } = "Low";      // Derived server-side from Category: Low, Medium, High
    public string Reason { get; set; } = string.Empty;
    public string? EvidenceUrls { get; set; }
    public string Status { get; set; } = "Pending";      // Pending, UnderReview, Resolved, Rejected
    public string? Resolution { get; set; }              // Dismiss, Disqualify, RequestReEvaluation, Other
    public string? Note { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }

    // Navigation properties
    public Event.PlatformEvent Event { get; set; } = null!;
    public Event.EventSubmission? Submission { get; set; }
}
