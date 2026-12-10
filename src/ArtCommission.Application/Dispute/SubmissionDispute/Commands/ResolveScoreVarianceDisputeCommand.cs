using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Dispute.SubmissionDispute.Validators;
using ArtCommission.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.Dispute.SubmissionDispute.Commands;

/// <summary>
/// Phân xử một hồ sơ chênh lệch điểm do hệ thống tự sinh.
/// <para>
/// Hồ sơ chênh lệch điểm được hệ thống tạo khi phát hiện chênh lệch chấm điểm giữa các giám khảo
/// vượt 25%. Lệnh này tự tìm hồ sơ hệ thống đang mở của bài dự thi tương ứng nên Trưởng ban
/// giám khảo không phải tạo thêm một hồ sơ trùng lặp.
/// </summary>
public record ResolveScoreVarianceDisputeCommand(
    Guid SubmissionId,
    Guid ModeratorId,
    string Resolution, // Dismiss, Disqualify, RequestReEvaluation, Other
    string? Note
) : IRequest<(bool Success, string Message, string[] Errors)>;

public class ResolveScoreVarianceDisputeCommandHandler
    : IRequestHandler<ResolveScoreVarianceDisputeCommand, (bool Success, string Message, string[] Errors)>
{
    private readonly IApplicationDbContext _db;
    private readonly IMediator _mediator;

    public ResolveScoreVarianceDisputeCommandHandler(IApplicationDbContext db, IMediator mediator)
    {
        _db = db;
        _mediator = mediator;
    }

    public async Task<(bool Success, string Message, string[] Errors)> Handle(
        ResolveScoreVarianceDisputeCommand request,
        CancellationToken cancellationToken)
    {
        var validator = new ResolveScoreVarianceDisputeCommandValidator();
        var validationResult = await validator.ValidateAsync(request, cancellationToken);

        if (!validationResult.IsValid)
        {
            return (false, "Dữ liệu không hợp lệ.", validationResult.Errors.Select(e => e.ErrorMessage).ToArray());
        }

        // Chỉ tìm hồ sơ do hệ thống tự sinh (Source = System) — không đụng tới hồ sơ của người dùng.
        var dispute = await _db.SubmissionDisputes
            .AsNoTracking()
            .Where(d =>
                !d.IsDeleted &&
                d.SubmissionId == request.SubmissionId &&
                d.Source == SubmissionDisputeSource.System &&
                (d.Status == "Pending" || d.Status == "UnderReview"))
            .OrderByDescending(d => d.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (dispute == null)
        {
            return (false, "Không tìm thấy hồ sơ chênh lệch điểm đang chờ xử lý cho bài dự thi này.",
                ["Không có hồ sơ chênh lệch điểm đang mở."]);
        }

        var (success, message, errors) = await _mediator.Send(
            new ResolveSubmissionDisputeCommand(
                DisputeId: dispute.Id,
                ModeratorId: request.ModeratorId,
                Resolution: request.Resolution,
                Note: request.Note),
            cancellationToken);

        return (success, message, errors);
    }
}
