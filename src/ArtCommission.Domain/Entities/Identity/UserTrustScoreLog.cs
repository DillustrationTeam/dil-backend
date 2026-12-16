using ArtCommission.Domain.Common;

namespace ArtCommission.Domain.Entities.Identity;

/// <summary>
/// Nhật ký biến động điểm uy tín của người dùng (0 - 100 điểm, mặc định 100).
/// Hoạt động theo cơ chế append-only để truy vết minh bạch mọi lần trừ/cộng điểm và chế tài đi kèm.
/// </summary>
public class UserTrustScoreLog : BaseEntity
{
    public Guid UserId { get; set; }
    public int Delta { get; set; }
    public int ScoreBefore { get; set; }
    public int ScoreAfter { get; set; }
    public string ReasonCode { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string? SourceType { get; set; }
    public Guid? SourceId { get; set; }
    public Guid? ActorUserId { get; set; }
    public string? AutoPenaltyAction { get; set; }

    public ApplicationUser User { get; set; } = null!;
}

public static class TrustScoreTiers
{
    public const string Good = "Good";           // 80 - 100
    public const string Warning = "Warning";     // 50 - 79
    public const string Restricted = "Restricted"; // 20 - 49
    public const string Suspended = "Suspended"; // 0 - 19

    public static string GetTier(int score)
    {
        if (score >= 80) return Good;
        if (score >= 50) return Warning;
        if (score >= 20) return Restricted;
        return Suspended;
    }

    public static string GetTierLabel(int score) => GetTier(score) switch
    {
        Good => "Tốt",
        Warning => "Cảnh báo",
        Restricted => "Hạn chế",
        _ => "Đình chỉ"
    };
}
