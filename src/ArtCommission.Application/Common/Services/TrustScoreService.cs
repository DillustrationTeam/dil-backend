using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Domain.Entities.Identity;
using ArtCommission.Domain.Entities.Notifications;
using ArtCommission.Domain.Enums;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.Common.Services;

public sealed record TrustScoreChangeResult(
    bool Applied,
    bool CooldownSkipped,
    int Delta,
    int ScoreBefore,
    int ScoreAfter,
    string Tier,
    string TierLabel,
    string? AutoPenaltyAction,
    int ViolationCount = 0,
    string? WarningMessage = null);

public interface ITrustScoreService
{
    Task<TrustScoreChangeResult> ApplySecurityEventPenaltyAsync(
        Guid userId,
        string eventType,
        Guid targetId,
        Guid securityEventId,
        CancellationToken ct = default);

    Task<TrustScoreChangeResult> AdjustScoreAsync(
        Guid userId,
        int delta,
        string reasonCode,
        string reason,
        string? sourceType = null,
        Guid? sourceId = null,
        Guid? actorUserId = null,
        bool triggerAutoEscalation = true,
        CancellationToken ct = default);
}

public sealed class TrustScoreService : ITrustScoreService
{
    private readonly IApplicationDbContext _db;

    public TrustScoreService(IApplicationDbContext db)
    {
        _db = db;
    }

    public static int GetSecurityEventPenaltyDelta(string eventType) => eventType.Trim().ToLowerInvariant() switch
    {
        "print_screen" => -5,
        "snipping_shortcut" => -5,
        "save_or_inspect" => -3,
        "context_menu" => -1,
        "drag_attempt" => -1,
        _ => 0
    };

    public static string GetSecurityEventReason(string eventType) => eventType.Trim().ToLowerInvariant() switch
    {
        "print_screen" => "Vi phạm bảo mật: Nhấn phím PrintScreen khi xem tác phẩm (-5 điểm)",
        "snipping_shortcut" => "Vi phạm bảo mật: Dùng phím tắt chụp màn hình khi xem tác phẩm (-5 điểm)",
        "save_or_inspect" => "Vi phạm bảo mật: Cố gắng lưu ảnh hoặc mở DevTools kiểm tra (-3 điểm)",
        "context_menu" => "Vi phạm bảo mật: Mở menu chuột phải trên tác phẩm được bảo vệ (-1 điểm)",
        "drag_attempt" => "Vi phạm bảo mật: Kéo thả ảnh tác phẩm được bảo vệ (-1 điểm)",
        _ => "Hành vi nghi vấn khi xem tác phẩm"
    };

    public async Task<TrustScoreChangeResult> ApplySecurityEventPenaltyAsync(
        Guid userId,
        string eventType,
        Guid targetId,
        Guid securityEventId,
        CancellationToken ct = default)
    {
        var normalized = eventType.Trim().ToLowerInvariant();
        var delta = GetSecurityEventPenaltyDelta(normalized);
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId && !u.IsDeleted, ct);
        if (user is null)
        {
            return new TrustScoreChangeResult(false, false, 0, 100, 100, TrustScoreTiers.Good, TrustScoreTiers.GetTierLabel(100), null);
        }

        if (delta == 0)
        {
            return new TrustScoreChangeResult(
                false,
                false,
                0,
                user.TrustScore,
                user.TrustScore,
                TrustScoreTiers.GetTier(user.TrustScore),
                TrustScoreTiers.GetTierLabel(user.TrustScore),
                null);
        }

        // Không tự động trừ điểm Admin
        var adminRoleId = await _db.Set<IdentityRole<Guid>>()
            .Where(r => r.Name == UserRoleNames.Administrator)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(ct);

        if (adminRoleId != Guid.Empty)
        {
            var isAdmin = await _db.Set<IdentityUserRole<Guid>>()
                .AnyAsync(ur => ur.UserId == userId && ur.RoleId == adminRoleId, ct);
            if (isAdmin)
            {
                return new TrustScoreChangeResult(
                    false,
                    false,
                    0,
                    user.TrustScore,
                    user.TrustScore,
                    TrustScoreTiers.GetTier(user.TrustScore),
                    TrustScoreTiers.GetTierLabel(user.TrustScore),
                    null);
            }
        }

        // Chống spam trừ điểm trùng lặp trong vòng 60 giây cho cùng loại hành vi
        var reasonCode = $"forensic_{normalized}";
        var cooldownThreshold = DateTimeOffset.UtcNow.AddSeconds(-60);
        var recentSameEvent = await _db.UserTrustScoreLogs
            .AsNoTracking()
            .AnyAsync(l =>
                l.UserId == userId &&
                l.ReasonCode == reasonCode &&
                l.CreatedAt >= cooldownThreshold,
                ct);

        var priorViolations = await _db.UserTrustScoreLogs
            .AsNoTracking()
            .CountAsync(l => l.UserId == userId && l.SourceType == "ArtworkSecurityEvent" && !l.IsDeleted, ct);

        if (recentSameEvent)
        {
            return new TrustScoreChangeResult(
                false,
                true,
                0,
                user.TrustScore,
                user.TrustScore,
                TrustScoreTiers.GetTier(user.TrustScore),
                TrustScoreTiers.GetTierLabel(user.TrustScore),
                null,
                priorViolations,
                BuildSecurityWarningMessage(priorViolations, 0, user.TrustScore));
        }

        return await AdjustScoreInternalAsync(
            user,
            delta,
            reasonCode,
            GetSecurityEventReason(normalized),
            sourceType: "ArtworkSecurityEvent",
            sourceId: securityEventId,
            actorUserId: null,
            triggerAutoEscalation: true,
            violationCount: priorViolations + 1,
            ct: ct);
    }

    private static string BuildSecurityWarningMessage(int violationCount, int delta, int scoreAfter)
    {
        var deltaText = delta < 0 ? $" ({delta} điểm uy tín, còn {scoreAfter}/100)" : $" (điểm uy tín: {scoreAfter}/100)";
        if (violationCount <= 1)
        {
            return $"Cảnh báo lần 1: Hành vi chụp/lưu tác phẩm đã được ghi nhận{deltaText}. Vui lòng tôn trọng bản quyền họa sĩ.";
        }
        if (violationCount == 2)
        {
            return $"Cảnh báo lần 2: Tái phạm hành vi bảo mật{deltaText}. Tiếp tục vi phạm sẽ bị hạn chế quyền xem tranh hoặc đình chỉ.";
        }
        return $"Cảnh báo nghiêm trọng (lần {violationCount}): Đã ghi nhận vi phạm bảo mật{deltaText}. Tài khoản có thể bị hạn chế hoặc tạm đình chỉ!";
    }

    public async Task<TrustScoreChangeResult> AdjustScoreAsync(
        Guid userId,
        int delta,
        string reasonCode,
        string reason,
        string? sourceType = null,
        Guid? sourceId = null,
        Guid? actorUserId = null,
        bool triggerAutoEscalation = true,
        CancellationToken ct = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId && !u.IsDeleted, ct);
        if (user is null)
        {
            return new TrustScoreChangeResult(false, false, 0, 0, 0, TrustScoreTiers.Suspended, TrustScoreTiers.GetTierLabel(0), null);
        }

        return await AdjustScoreInternalAsync(
            user,
            delta,
            reasonCode,
            reason,
            sourceType,
            sourceId,
            actorUserId,
            triggerAutoEscalation,
            violationCount: 0,
            ct: ct);
    }

    private async Task<TrustScoreChangeResult> AdjustScoreInternalAsync(
        ApplicationUser user,
        int delta,
        string reasonCode,
        string reason,
        string? sourceType,
        Guid? sourceId,
        Guid? actorUserId,
        bool triggerAutoEscalation,
        int violationCount,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var before = Math.Clamp(user.TrustScore, 0, 100);
        var after = Math.Clamp(before + delta, 0, 100);
        var actualDelta = after - before;

        user.TrustScore = after;
        user.TrustScoreUpdatedAt = now;

        string? autoAction = null;

        var thresholdNotified = false;
        if (triggerAutoEscalation && actualDelta < 0)
        {
            if (before >= 20 && after < 20)
            {
                autoAction = "AutoSuspend7Days";
                thresholdNotified = true;

                if (user.LockoutEnd is null || user.LockoutEnd <= now)
                {
                    user.LockoutEnabled = true;
                    user.LockoutEnd = now.AddDays(7);
                    user.UpdatedAt = now;

                    var activeTokens = await _db.RefreshTokens
                        .Where(t => t.UserId == user.Id && t.RevokedAt == null)
                        .ToListAsync(ct);
                    foreach (var token in activeTokens)
                    {
                        token.RevokedAt = now;
                    }

                    // Ghi nhận UserSanction nếu tìm được tài khoản Admin hệ thống
                    var systemAdminId = await GetSystemAdminIdAsync(ct);
                    if (systemAdminId.HasValue)
                    {
                        _db.UserSanctions.Add(new UserSanction
                        {
                            UserId = user.Id,
                            ActionType = SanctionActionTypes.Suspend,
                            Reason = $"Tự động đình chỉ 7 ngày do điểm uy tín tụt xuống {after}/100 ({reason})",
                            DurationDays = 7,
                            ExpiresAt = user.LockoutEnd,
                            ActionByAdminId = systemAdminId.Value,
                            CreatedAt = now
                        });
                    }
                }

                _db.Notifications.Add(new Notification
                {
                    UserId = user.Id,
                    NotificationType = NotificationType.UserSanctionAlert,
                    NotificationTitle = "Tài khoản bị đình chỉ tự động (7 ngày)",
                    Body = $"Điểm uy tín của bạn đã giảm xuống {after}/100 (dưới ngưỡng 20). Tài khoản tạm thời bị đình chỉ 7 ngày.",
                    Channel = NotificationChannel.InApp,
                    RefType = "TrustScore",
                    RefId = user.Id,
                    CreatedAt = now
                });
            }
            else if (before >= 50 && after < 50)
            {
                autoAction = "RestrictView";
                thresholdNotified = true;

                _db.Notifications.Add(new Notification
                {
                    UserId = user.Id,
                    NotificationType = NotificationType.UserSanctionAlert,
                    NotificationTitle = "Tài khoản bị hạn chế quyền xem tranh",
                    Body = $"Điểm uy tín của bạn đã giảm xuống {after}/100 (dưới ngưỡng 50). Quyền xem tác phẩm bảo vệ bị hạn chế.",
                    Channel = NotificationChannel.InApp,
                    RefType = "TrustScore",
                    RefId = user.Id,
                    CreatedAt = now
                });
            }
            else if (before >= 80 && after < 80)
            {
                autoAction = "WarningThreshold";
                thresholdNotified = true;

                _db.Notifications.Add(new Notification
                {
                    UserId = user.Id,
                    NotificationType = NotificationType.UserSanctionAlert,
                    NotificationTitle = "Cảnh báo giảm điểm uy tín",
                    Body = $"Điểm uy tín của bạn hiện còn {after}/100. Vui lòng tuân thủ quy định bảo vệ bản quyền để tránh bị hạn chế tài khoản.",
                    Channel = NotificationChannel.InApp,
                    RefType = "TrustScore",
                    RefId = user.Id,
                    CreatedAt = now
                });
            }
        }

        string? warningMessage = null;
        if (sourceType == "ArtworkSecurityEvent" && actualDelta < 0)
        {
            warningMessage = BuildSecurityWarningMessage(violationCount, actualDelta, after);

            // Gửi thông báo In-App ngay cho người dùng ở mỗi lần vi phạm (nếu chưa gửi thông báo vượt ngưỡng ở trên)
            if (!thresholdNotified)
            {
                _db.Notifications.Add(new Notification
                {
                    UserId = user.Id,
                    NotificationType = NotificationType.UserSanctionAlert,
                    NotificationTitle = violationCount <= 1
                        ? "Cảnh báo bảo mật tác phẩm (Lần 1)"
                        : $"Cảnh báo vi phạm bảo mật (Lần {violationCount})",
                    Body = warningMessage,
                    Channel = NotificationChannel.InApp,
                    RefType = "TrustScore",
                    RefId = user.Id,
                    CreatedAt = now
                });
            }
        }

        _db.UserTrustScoreLogs.Add(new UserTrustScoreLog
        {
            UserId = user.Id,
            Delta = actualDelta,
            ScoreBefore = before,
            ScoreAfter = after,
            ReasonCode = reasonCode,
            Reason = reason,
            SourceType = sourceType,
            SourceId = sourceId,
            ActorUserId = actorUserId,
            AutoPenaltyAction = autoAction,
            CreatedAt = now
        });

        await _db.SaveChangesAsync(ct);

        return new TrustScoreChangeResult(
            Applied: true,
            CooldownSkipped: false,
            Delta: actualDelta,
            ScoreBefore: before,
            ScoreAfter: after,
            Tier: TrustScoreTiers.GetTier(after),
            TierLabel: TrustScoreTiers.GetTierLabel(after),
            AutoPenaltyAction: autoAction,
            ViolationCount: violationCount,
            WarningMessage: warningMessage);
    }

    private async Task<Guid?> GetSystemAdminIdAsync(CancellationToken ct)
    {
        var adminRoleId = await _db.Set<IdentityRole<Guid>>()
            .Where(r => r.Name == UserRoleNames.Administrator)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(ct);

        if (adminRoleId == Guid.Empty)
        {
            return null;
        }

        return await _db.Set<IdentityUserRole<Guid>>()
            .Where(ur => ur.RoleId == adminRoleId)
            .Select(ur => (Guid?)ur.UserId)
            .FirstOrDefaultAsync(ct);
    }
}
