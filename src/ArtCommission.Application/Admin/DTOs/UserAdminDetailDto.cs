namespace ArtCommission.Application.Admin.DTOs;

/// <summary>
/// DTO chứa thông tin chi tiết hồ sơ tài khoản, vai trò, số dư ví và lịch sử xử phạt (SCR-23 / UC31).
/// </summary>
public sealed record UserAdminDetailDto
{
    public Guid Id { get; set; }

    public string Email { get; set; } = string.Empty;

    public string UserName { get; set; } = string.Empty;

    public string FullName { get; set; } = string.Empty;

    public string? PhoneNumber { get; set; }

    public List<string> Roles { get; set; } = new();

    public bool IsVerified { get; set; }

    public bool IsLockedOut { get; set; }

    public DateTimeOffset? LockoutEnd { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public UserAdminWalletDto? Wallet { get; set; }

    public int TrustScore { get; set; } = 100;

    public string TrustTier { get; set; } = "Good";

    public string TrustTierLabel { get; set; } = "Tốt";

    public List<UserSanctionHistoryDto> SanctionsHistory { get; set; } = new();

    public List<UserTrustScoreLogDto> TrustScoreLogs { get; set; } = new();
}

public sealed record UserTrustScoreLogDto
{
    public Guid Id { get; set; }
    public int Delta { get; set; }
    public int ScoreBefore { get; set; }
    public int ScoreAfter { get; set; }
    public string ReasonCode { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string? SourceType { get; set; }
    public string? AutoPenaltyAction { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed record UserAdminWalletDto
{
    public decimal Balance { get; set; }

    public decimal LockedBalance { get; set; }

    public string Currency { get; set; } = "VND";
}

public sealed record UserSanctionHistoryDto
{
    public Guid Id { get; set; }

    public string ActionType { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    public int? DurationDays { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public Guid ActionByAdminId { get; set; }

    public string ActionByAdminName { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}
