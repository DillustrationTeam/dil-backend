using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Concurrency;
using ArtCommission.Application.Dispute.SubmissionDispute.Validators;
using ArtCommission.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using INotificationPublisher = ArtCommission.Application.Notifications.Common.INotificationPublisher;

namespace ArtCommission.Application.Dispute.SubmissionDispute.Commands;

public record ResolveSubmissionDisputeCommand(
    Guid DisputeId,
    Guid ModeratorId,
    string Resolution, // Dismiss, Disqualify, RequestReEvaluation, Other
    string? Note
) : IRequest<(bool Success, string Message, string[] Errors)>;

public class ResolveSubmissionDisputeCommandHandler
    : IRequestHandler<ResolveSubmissionDisputeCommand, (bool Success, string Message, string[] Errors)>
{
    private readonly IApplicationDbContext _db;
    private readonly INotificationPublisher? _notifPublisher;

    public ResolveSubmissionDisputeCommandHandler(
        IApplicationDbContext db,
        INotificationPublisher? notifPublisher = null)
    {
        _db = db;
        _notifPublisher = notifPublisher;
    }

    public async Task<(bool Success, string Message, string[] Errors)> Handle(
        ResolveSubmissionDisputeCommand request,
        CancellationToken cancellationToken)
    {
        var validator = new ResolveSubmissionDisputeCommandValidator();
        var validationResult = await validator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            return (false, "Dữ liệu không hợp lệ.", validationResult.Errors.Select(e => e.ErrorMessage).ToArray());
        }

        var lockKey = $"resolve_submission_dispute_{request.DisputeId:D}";

        using (await AsyncKeyedLockManager.LockAsync(lockKey, cancellationToken))
        {
            var isSqlServer = _db.Database.IsRelational() &&
                              _db.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true;

            await using var tx = isSqlServer
                ? await _db.Database.BeginTransactionAsync(cancellationToken)
                : null;

            try
            {
                if (isSqlServer)
                {
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"EXEC sp_getapplock @Resource = {lockKey}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;",
                        cancellationToken);
                }

                var dispute = await _db.SubmissionDisputes
                    .Include(d => d.Event)
                    .Include(d => d.Submission)
                        .ThenInclude(s => s!.Artwork)
                    .FirstOrDefaultAsync(d => d.Id == request.DisputeId, cancellationToken);

                if (dispute == null)
                {
                    return (false, "Không tìm thấy khiếu nại bài dự thi.", ["Khiếu nại không tồn tại."]);
                }

                if (string.Equals(dispute.Status, "Resolved", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(dispute.Status, "Rejected", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "Khiếu nại này đã được xử lý trước đó.", ["Khiếu nại đã đóng."]);
                }

                bool isDismissed = string.Equals(request.Resolution, "Dismiss", StringComparison.OrdinalIgnoreCase);

                // Hồ sơ do hệ thống tự sinh cho chênh lệch điểm (ScoreAppeal / không rõ danh mục)
                // không phản ánh vi phạm thể lệ / AI / bản quyền — vì vậy không được phép dẫn tới
                // truất quyền bài dự thi. Các danh mục vi phạm (AiArt, Copyright, VoteFraud, RuleViolation)
                // vẫn được phép truất quyền kể cả khi do hệ thống tự phát hiện.
                bool isScoreVarianceOnly = string.IsNullOrWhiteSpace(dispute.Category)
                    || string.Equals(dispute.Category, "ScoreAppeal", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(dispute.Category, "Other", StringComparison.OrdinalIgnoreCase);

                if (Domain.Enums.SubmissionDisputeSource.IsSystem(dispute.Source) &&
                    isScoreVarianceOnly &&
                    string.Equals(request.Resolution, "Disqualify", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, "Hồ sơ chênh lệch điểm do hệ thống tự phát hiện không thể dẫn tới truất quyền bài dự thi.", ["Phân xử không hợp lệ cho hồ sơ tự động."]);
                }

                dispute.Status = isDismissed ? "Rejected" : "Resolved";
                dispute.Resolution = request.Resolution.Trim();
                dispute.Note = request.Note?.Trim();
                dispute.ResolvedAt = DateTimeOffset.UtcNow;
                dispute.UpdatedAt = DateTimeOffset.UtcNow;

                // Nếu truất quyền thi đấu bài thi (Disqualify)
                if (string.Equals(request.Resolution, "Disqualify", StringComparison.OrdinalIgnoreCase) && dispute.Submission != null)
                {
                    var submission = dispute.Submission;
                    var now = DateTimeOffset.UtcNow;

                    submission.IsDisqualified = true;
                    submission.VoteCount = 0;
                    submission.Score = null;
                    submission.AdminNote = !string.IsNullOrWhiteSpace(request.Note)
                        ? $"[Bị truất quyền do khiếu nại]: {request.Note}"
                        : "[Bị truất quyền do khiếu nại]";

                    // Dọn dẹp điểm chấm của BGK và lượt bình chọn cho bài thi bị truất quyền
                    var criteriaScores = await _db.CriteriaScores
                        .Where(cs => cs.SubmissionId == submission.Id)
                        .ToListAsync(cancellationToken);
                    if (criteriaScores.Count > 0)
                    {
                        _db.CriteriaScores.RemoveRange(criteriaScores);
                    }

                    var votes = await _db.EventVotes
                        .Where(v => v.SubmissionId == submission.Id)
                        .ToListAsync(cancellationToken);
                    if (votes.Count > 0)
                    {
                        _db.EventVotes.RemoveRange(votes);
                    }

                    // Dọn dẹp tranh nếu tranh này được upload riêng cho bài thi này (không dùng ở bài khác, không có tương tác nào)
                    var artwork = submission.Artwork ?? await _db.Artworks
                        .FirstOrDefaultAsync(a => a.Id == submission.ArtworkId, cancellationToken);

                    if (artwork != null)
                    {
                        var isUsedInOtherSubmissions = await _db.EventSubmissions
                            .AnyAsync(s => s.ArtworkId == artwork.Id && s.Id != submission.Id && !s.IsDisqualified, cancellationToken);

                        var isInCollections = await _db.CollectionArtworks
                            .AnyAsync(c => c.ArtworkId == artwork.Id, cancellationToken);

                        var hasFavorites = await _db.ArtworkFavorites
                            .AnyAsync(f => f.ArtworkId == artwork.Id, cancellationToken);

                        var hasComments = await _db.ArtworkComments
                            .AnyAsync(c => c.ArtworkId == artwork.Id && !c.IsDeleted, cancellationToken);

                        if (!isUsedInOtherSubmissions && !isInCollections && !hasFavorites && !hasComments)
                        {
                            artwork.IsDeleted = true;
                            artwork.UpdatedAt = now;
                        }
                    }
                }
                // Nếu yêu cầu Ban Giám Khảo phúc khảo / chấm lại (RequestReEvaluation)
                else if (string.Equals(request.Resolution, "RequestReEvaluation", StringComparison.OrdinalIgnoreCase) && dispute.Submission != null)
                {
                    if (dispute.Submission.IsDisqualified)
                    {
                        return (false, "Không thể yêu cầu chấm lại cho bài thi đã bị truất quyền thi đấu.", ["Bài dự thi đã bị truất quyền."]);
                    }

                    dispute.Submission.AdminNote = !string.IsNullOrWhiteSpace(request.Note)
                        ? $"[Yêu cầu Ban Giám Khảo chấm lại]: {request.Note}"
                        : "[Yêu cầu Ban Giám Khảo chấm lại do khiếu nại]";
                }

                await _db.SaveChangesAsync(cancellationToken);

                if (tx != null)
                {
                    await tx.CommitAsync(cancellationToken);
                }

                if (string.Equals(request.Resolution, "Disqualify", StringComparison.OrdinalIgnoreCase)
                    && dispute.Submission != null
                    && _notifPublisher != null)
                {
                    try
                    {
                        var subTitle = string.IsNullOrWhiteSpace(dispute.Submission.Title)
                            ? "Bài dự thi"
                            : dispute.Submission.Title;
                        var eventTitle = string.IsNullOrWhiteSpace(dispute.Event?.Title)
                            ? "Sự kiện"
                            : dispute.Event.Title;
                        var reasonSuffix = string.IsNullOrWhiteSpace(request.Note)
                            ? string.Empty
                            : $" Lý do: {request.Note.Trim()}";

                        await _notifPublisher.PublishAsync(
                            userId: dispute.Submission.SubmitterId,
                            notificationType: NotificationType.DisputeStatusChanged,
                            title: "Bài dự thi đã bị truất quyền thi đấu",
                            body: $"Bài dự thi \"{subTitle}\" trong sự kiện \"{eventTitle}\" đã bị truất quyền thi đấu.{reasonSuffix}",
                            refType: "Event",
                            refId: dispute.EventId,
                            channel: NotificationChannel.InApp,
                            dedupKey: $"SubmissionDisqualified:{dispute.Submission.Id}:{dispute.Id}",
                            cancellationToken: cancellationToken);
                    }
                    catch
                    {
                        // Không làm gián đoạn kết quả phân xử nếu gửi thông báo thất bại
                    }
                }

                string message = isDismissed
                    ? "Đã bác bỏ khiếu nại bài dự thi."
                    : $"Đã xử lý khiếu nại bài dự thi theo phán quyết: {request.Resolution}.";

                return (true, message, Array.Empty<string>());
            }
            catch (Exception ex)
            {
                if (tx != null)
                {
                    await tx.RollbackAsync(cancellationToken);
                }
                return (false, "Lỗi xử lý khiếu nại bài dự thi.", [ex.Message]);
            }
        }
    }
}
