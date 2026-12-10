using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Event.DTOs;
using ArtCommission.Domain.Entities.Event;
using ArtCommission.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using INotificationPublisher = ArtCommission.Application.Notifications.Common.INotificationPublisher;

namespace ArtCommission.Application.Event.Commands;

public record AdvanceEventPeriodCommand(
    Guid EventId,
    string? TargetPeriod = null
) : IRequest<(bool Success, EventDetailDto? Data, string[] Errors, string Message)>;

public class AdvanceEventPeriodCommandHandler
    : IRequestHandler<AdvanceEventPeriodCommand, (bool Success, EventDetailDto? Data, string[] Errors, string Message)>
{
    private readonly IApplicationDbContext _db;
    private readonly INotificationPublisher _notifications;
    private readonly ILogger<AdvanceEventPeriodCommandHandler> _logger;

    public AdvanceEventPeriodCommandHandler(
        IApplicationDbContext db,
        INotificationPublisher notifications,
        ILogger<AdvanceEventPeriodCommandHandler> logger)
    {
        _db = db;
        _notifications = notifications;
        _logger = logger;
    }

    public async Task<(bool Success, EventDetailDto? Data, string[] Errors, string Message)> Handle(
        AdvanceEventPeriodCommand request,
        CancellationToken cancellationToken)
    {
        var platformEvent = await _db.PlatformEvents
            .Include(e => e.Submissions)
            .Include(e => e.Criteria)
            .Include(e => e.CreatedByAdmin)
            .FirstOrDefaultAsync(e => e.Id == request.EventId && !e.IsDeleted, cancellationToken);

        if (platformEvent == null)
        {
            return (false, null, ["Sự kiện không tồn tại hoặc đã bị xóa."], string.Empty);
        }

        var now = DateTimeOffset.UtcNow;

        if (platformEvent.Status == EventStatus.Draft)
        {
            return (false, null, ["Không thể chuyển giai đoạn khi sự kiện đang ở trạng thái Nháp (Draft)."], string.Empty);
        }

        string currentPhase;
        string nextPhase;
        if (platformEvent.Status == EventStatus.Ended || now > platformEvent.VotingEndAt)
        {
            currentPhase = "Ended";
            nextPhase = "Ended";
        }
        else if (now < platformEvent.SubmissionStartAt)
        {
            currentPhase = "Upcoming";
            nextPhase = "Submission";
        }
        else if (now <= platformEvent.SubmissionEndAt)
        {
            currentPhase = "Submission";
            nextPhase = "Judging";
        }
        else if (now < platformEvent.JudgingStartAt)
        {
            currentPhase = "Submission";
            nextPhase = "Judging";
        }
        else if (now <= platformEvent.JudgingEndAt)
        {
            currentPhase = "Judging";
            nextPhase = "Voting";
        }
        else if (now < platformEvent.VotingStartAt)
        {
            currentPhase = "Judging";
            nextPhase = "Voting";
        }
        else
        {
            currentPhase = "Voting";
            nextPhase = "Ended";
        }

        if (currentPhase == "Ended")
        {
            return (false, null, ["Sự kiện đã kết thúc, không thể chuyển tiếp giai đoạn."], string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(request.TargetPeriod))
        {
            var normalizedTarget = request.TargetPeriod.Trim().ToLowerInvariant() switch
            {
                "submission" or "open" => "Submission",
                "judging" => "Judging",
                "voting" => "Voting",
                "ended" or "announcement" or "concluded" => "Ended",
                _ => null
            };

            if (normalizedTarget == null || normalizedTarget != nextPhase)
            {
                return (false, null, [$"Chỉ hỗ trợ chuyển tiến từng giai đoạn kế tiếp ({currentPhase} → {nextPhase})."], string.Empty);
            }
        }

        string message;
        switch (nextPhase)
        {
            case "Submission":
                platformEvent.Status = EventStatus.Open;
                platformEvent.SubmissionStartAt = now;
                if (platformEvent.SubmissionEndAt <= now)
                {
                    platformEvent.SubmissionEndAt = now.AddDays(7);
                }
                if (platformEvent.JudgingStartAt <= platformEvent.SubmissionEndAt)
                {
                    platformEvent.JudgingStartAt = platformEvent.SubmissionEndAt.AddHours(1);
                }
                if (platformEvent.JudgingEndAt <= platformEvent.JudgingStartAt)
                {
                    platformEvent.JudgingEndAt = platformEvent.JudgingStartAt.AddDays(5);
                }
                if (platformEvent.VotingStartAt <= platformEvent.JudgingEndAt)
                {
                    platformEvent.VotingStartAt = platformEvent.JudgingEndAt.AddHours(1);
                }
                if (platformEvent.VotingEndAt <= platformEvent.VotingStartAt)
                {
                    platformEvent.VotingEndAt = platformEvent.VotingStartAt.AddDays(3);
                }
                if (platformEvent.ResultAnnouncementAt <= platformEvent.VotingEndAt)
                {
                    platformEvent.ResultAnnouncementAt = platformEvent.VotingEndAt.AddHours(1);
                }
                message = "Đã mở cổng nhận bài thi (Submission) cho sự kiện.";
                break;

            case "Judging":
                platformEvent.Status = EventStatus.Judging;
                if (platformEvent.SubmissionEndAt >= now)
                {
                    platformEvent.SubmissionEndAt = now.AddSeconds(-1);
                }
                if (platformEvent.SubmissionStartAt >= platformEvent.SubmissionEndAt)
                {
                    platformEvent.SubmissionStartAt = platformEvent.SubmissionEndAt.AddSeconds(-1);
                }
                platformEvent.JudgingStartAt = now;
                if (platformEvent.JudgingEndAt <= now)
                {
                    platformEvent.JudgingEndAt = now.AddDays(5);
                }
                if (platformEvent.VotingStartAt <= platformEvent.JudgingEndAt)
                {
                    platformEvent.VotingStartAt = platformEvent.JudgingEndAt.AddHours(1);
                }
                if (platformEvent.VotingEndAt <= platformEvent.VotingStartAt)
                {
                    platformEvent.VotingEndAt = platformEvent.VotingStartAt.AddDays(3);
                }
                if (platformEvent.ResultAnnouncementAt <= platformEvent.VotingEndAt)
                {
                    platformEvent.ResultAnnouncementAt = platformEvent.VotingEndAt.AddHours(1);
                }
                message = "Đã đóng nhận bài và chuyển sang giai đoạn Ban giám khảo chấm điểm (Judging).";
                break;

            case "Voting":
                if (now < platformEvent.JudgingEndAt && !platformEvent.IsHeadJurySignedOff)
                {
                    var activeJuryIds = await _db.Juries.AsNoTracking()
                        .Where(j => j.EventId == request.EventId && !j.IsDeleted)
                        .Select(j => j.Id)
                        .ToListAsync(cancellationToken);

                    var activeSubmissionIds = platformEvent.Submissions
                        .Where(s => !s.IsDisqualified)
                        .Select(s => s.Id)
                        .ToList();

                    if (activeJuryIds.Count > 0 && activeSubmissionIds.Count > 0)
                    {
                        var scoredPairs = await _db.CriteriaScores.AsNoTracking()
                            .Where(cs => activeSubmissionIds.Contains(cs.SubmissionId) && activeJuryIds.Contains(cs.GradedByJuryId))
                            .Select(cs => new { cs.GradedByJuryId, cs.SubmissionId })
                            .Distinct()
                            .ToListAsync(cancellationToken);

                        var completedJuryCount = activeJuryIds.Count(jId =>
                            scoredPairs.Count(p => p.GradedByJuryId == jId) >= activeSubmissionIds.Count);

                        if (completedJuryCount < activeJuryIds.Count)
                        {
                            return (
                                false,
                                null,
                                [$"Không thể đóng giai đoạn Chấm điểm sớm khi Ban giám khảo chưa hoàn tất chấm toàn bộ bài thi ({completedJuryCount}/{activeJuryIds.Count} giám khảo đã hoàn tất)."],
                                string.Empty
                            );
                        }
                    }
                }

                platformEvent.Status = EventStatus.Open;
                if (platformEvent.JudgingEndAt >= now)
                {
                    platformEvent.JudgingEndAt = now.AddSeconds(-1);
                }
                if (platformEvent.JudgingStartAt >= platformEvent.JudgingEndAt)
                {
                    platformEvent.JudgingStartAt = platformEvent.JudgingEndAt.AddSeconds(-1);
                }
                if (platformEvent.SubmissionEndAt >= platformEvent.JudgingStartAt)
                {
                    platformEvent.SubmissionEndAt = platformEvent.JudgingStartAt.AddSeconds(-1);
                }
                if (platformEvent.SubmissionStartAt >= platformEvent.SubmissionEndAt)
                {
                    platformEvent.SubmissionStartAt = platformEvent.SubmissionEndAt.AddSeconds(-1);
                }
                platformEvent.VotingStartAt = now;
                if (platformEvent.VotingEndAt <= now)
                {
                    platformEvent.VotingEndAt = now.AddDays(3);
                }
                if (platformEvent.ResultAnnouncementAt <= platformEvent.VotingEndAt)
                {
                    platformEvent.ResultAnnouncementAt = platformEvent.VotingEndAt.AddHours(1);
                }
                message = "Đã hoàn tất chấm điểm và chuyển sang giai đoạn Bình chọn cộng đồng (Voting).";
                break;

            case "Ended":
            default:
                platformEvent.Status = EventStatus.Ended;
                if (platformEvent.VotingEndAt >= now)
                {
                    platformEvent.VotingEndAt = now.AddSeconds(-1);
                }
                if (platformEvent.VotingStartAt >= platformEvent.VotingEndAt)
                {
                    platformEvent.VotingStartAt = platformEvent.VotingEndAt.AddSeconds(-1);
                }
                if (platformEvent.JudgingEndAt >= platformEvent.VotingStartAt)
                {
                    platformEvent.JudgingEndAt = platformEvent.VotingStartAt.AddSeconds(-1);
                }
                if (platformEvent.JudgingStartAt >= platformEvent.JudgingEndAt)
                {
                    platformEvent.JudgingStartAt = platformEvent.JudgingEndAt.AddSeconds(-1);
                }
                if (platformEvent.SubmissionEndAt >= platformEvent.JudgingStartAt)
                {
                    platformEvent.SubmissionEndAt = platformEvent.JudgingStartAt.AddSeconds(-1);
                }
                if (platformEvent.SubmissionStartAt >= platformEvent.SubmissionEndAt)
                {
                    platformEvent.SubmissionStartAt = platformEvent.SubmissionEndAt.AddSeconds(-1);
                }
                platformEvent.ResultAnnouncementAt = now;
                message = "Đã kết thúc bình chọn và công bố kết quả sự kiện (Ended).";
                break;
        }

        platformEvent.UpdatedAt = now;
        await _db.SaveChangesAsync(cancellationToken);

        if (nextPhase == "Judging")
        {
            await NotifyJuriesJudgingStartedAsync(platformEvent, cancellationToken);
        }

        var data = new EventDetailDto
        {
            Id = platformEvent.Id,
            Title = platformEvent.Title,
            BannerUrl = platformEvent.BannerUrl,
            Description = platformEvent.Description,
            Rules = platformEvent.Rules,
            Prize = platformEvent.Prize,
            IsFeatured = platformEvent.IsFeatured,
            MaxVote = platformEvent.MaxVote,
            Status = platformEvent.Status.ToString(),
            SubmissionStartAt = platformEvent.SubmissionStartAt,
            SubmissionEndAt = platformEvent.SubmissionEndAt,
            JudgingStartAt = platformEvent.JudgingStartAt,
            JudgingEndAt = platformEvent.JudgingEndAt,
            VotingStartAt = platformEvent.VotingStartAt,
            VotingEndAt = platformEvent.VotingEndAt,
            ResultAnnouncementAt = platformEvent.ResultAnnouncementAt,
            CreatedByAdminName = platformEvent.CreatedByAdmin?.FullName,
            SubmissionCount = platformEvent.Submissions.Count,
            TotalVoteCount = platformEvent.Submissions.Sum(s => (int?)s.VoteCount) ?? 0,
            CreatedAt = platformEvent.CreatedAt,
            UpdatedAt = platformEvent.UpdatedAt,
            IsOpenForSubmission = platformEvent.Status == EventStatus.Open && platformEvent.SubmissionStartAt <= now && platformEvent.SubmissionEndAt >= now,
            Criteria = platformEvent.Criteria
                .Where(c => !c.IsDeleted)
                .OrderBy(c => c.DisplayOrder)
                .Select(c => new EventCriteriaDto
                {
                    Id = c.Id,
                    Name = c.Name,
                    Description = c.Description,
                    MaxScore = c.MaxScore,
                    Weight = c.Weight,
                    DisplayOrder = c.DisplayOrder
                }).ToList()
        };

        return (true, data, Array.Empty<string>(), message);
    }

    /// <summary>Báo cho mọi giám khảo (kể cả Head Jury) được phân công vào sự kiện biết giai đoạn chấm điểm đã mở.</summary>
    private async Task NotifyJuriesJudgingStartedAsync(PlatformEvent platformEvent, CancellationToken cancellationToken)
    {
        var juryUserIds = await _db.Juries
            .Where(j => j.EventId == platformEvent.Id && !j.IsDeleted)
            .Join(
                _db.CreatorProfiles.Where(c => !c.IsDeleted),
                jury => jury.CreatorId,
                creator => creator.Id,
                (jury, creator) => creator.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        foreach (var userId in juryUserIds)
        {
            try
            {
                await _notifications.PublishAsync(
                    userId: userId,
                    notificationType: NotificationType.JuryJudgingPhaseStarted,
                    title: "Sự kiện đã bước sang giai đoạn chấm điểm",
                    body: $"Sự kiện '{platformEvent.Title}' mà bạn được phân công làm giám khảo đã đóng cổng nhận bài và chuyển sang giai đoạn chấm điểm (Judging). Hãy vào chấm điểm các bài dự thi được phân công.",
                    refType: "EventJury",
                    refId: platformEvent.Id,
                    channel: NotificationChannel.InApp,
                    dedupKey: $"JuryJudgingPhaseStarted:{platformEvent.Id}:{userId}",
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Không thể gửi thông báo bắt đầu chấm điểm cho userId={UserId}, eventId={EventId}.", userId, platformEvent.Id);
            }
        }
    }
}
