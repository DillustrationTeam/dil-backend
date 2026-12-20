using System.Text.Json;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Dispute.CommissionDispute.DTOs;
using ArtCommission.Domain.Entities.Identity;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.Dispute.CommissionDispute.Queries;

/// <summary>
/// Query lấy chi tiết hồ sơ trọng tài tranh chấp: claim, commission, escrow amount, milestones và chat snapshot (SCR-22 / UC30).
/// </summary>
public record GetDisputeArbitrationDetailQuery(Guid DisputeId) : IRequest<DisputeArbitrationDetailDto?>;

public class GetDisputeArbitrationDetailQueryHandler : IRequestHandler<GetDisputeArbitrationDetailQuery, DisputeArbitrationDetailDto?>
{
    private readonly IApplicationDbContext _db;

    public GetDisputeArbitrationDetailQueryHandler(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<DisputeArbitrationDetailDto?> Handle(GetDisputeArbitrationDetailQuery request, CancellationToken cancellationToken)
    {
        var dispute = await _db.Disputes
            .AsNoTracking()
            .Include(d => d.Commission)
                .ThenInclude(c => c.Milestones)
                    .ThenInclude(m => m.Submissions)
            .FirstOrDefaultAsync(d => d.Id == request.DisputeId && !d.IsDeleted, cancellationToken);

        if (dispute == null)
        {
            return null;
        }

        var commission = dispute.Commission;

        var creatorUserIdFromProfile = await _db.CreatorProfiles
            .AsNoTracking()
            .Where(p => p.Id == commission.CreatorId && !p.IsDeleted)
            .Select(p => p.UserId)
            .FirstOrDefaultAsync(cancellationToken);
        var resolvedCreatorUserId = creatorUserIdFromProfile != Guid.Empty ? creatorUserIdFromProfile : commission.CreatorId;

        var userIds = new[] { commission.ClientId, resolvedCreatorUserId, dispute.RaisedById }
            .Distinct()
            .ToList();

        var users = await _db.Set<ApplicationUser>()
            .AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u, cancellationToken);

        users.TryGetValue(commission.ClientId, out var client);
        users.TryGetValue(resolvedCreatorUserId, out var creator);
        users.TryGetValue(dispute.RaisedById, out var raisedBy);

        var raisedByRole = dispute.RaisedById == commission.ClientId ? "Client"
            : dispute.RaisedById == resolvedCreatorUserId ? "Creator"
            : "Other";

        var evidenceList = new List<string>();
        if (!string.IsNullOrWhiteSpace(dispute.EvidenceUrls))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(dispute.EvidenceUrls);
                if (parsed != null)
                {
                    evidenceList.AddRange(parsed);
                }
            }
            catch
            {
                evidenceList.AddRange(dispute.EvidenceUrls.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }

        var milestones = commission.Milestones
            .OrderBy(m => m.Sequence)
            .Select(m => new DisputeMilestoneDto
            {
                Id = m.Id,
                Sequence = m.Sequence,
                Title = m.Title,
                Price = m.Price,
                Status = m.Status.ToString(),
                WipPreviewUrl = m.WipPreviewUrl,
                WatermarkedUrl = m.WatermarkedUrl,
                FinalDeliverableUrl = m.FinalDeliverableUrl,
                RevisionCount = m.RevisionCount,
                SubmittedAt = m.SubmittedAt,
                ApprovedAt = m.ApprovedAt,
                Submissions = m.Submissions
                    .Where(s => !s.IsDeleted)
                    .OrderBy(s => s.Version)
                    .Select(s => new DisputeMilestoneSubmissionDto
                    {
                        Id = s.Id,
                        Version = s.Version,
                        Status = s.Status.ToString(),
                        WipPreviewUrl = s.WipPreviewUrl,
                        WatermarkedUrl = s.WatermarkedUrl,
                        CreatorNote = s.CreatorNote,
                        RevisionFeedback = s.RevisionFeedback,
                        RevisionFeedbackImageUrl = s.RevisionFeedbackImageUrl,
                        SubmittedAt = s.SubmittedAt,
                        ReviewedAt = s.ReviewedAt
                    })
                    .ToList()
            })
            .ToList();

        // Lấy lịch sử chat snapshot giữa 2 bên trong phòng làm việc Workroom
        var messages = await _db.Messages
            .AsNoTracking()
            .Where(m => m.CommissionId == commission.Id && !m.IsDeleted)
            .OrderBy(m => m.SentAt)
            .ToListAsync(cancellationToken);

        var chatSnapshot = messages.Select(m =>
        {
            string senderRole;
            string senderName;

            if (m.SenderId == commission.ClientId)
            {
                senderRole = "Client";
                senderName = client?.FullName ?? client?.UserName ?? "Client";
            }
            else if (m.SenderId == commission.CreatorId)
            {
                senderRole = "Creator";
                senderName = creator?.FullName ?? creator?.UserName ?? "Creator";
            }
            else
            {
                senderRole = "System";
                senderName = "Hệ thống";
            }

            return new DisputeChatSnapshotMessageDto
            {
                MessageId = m.Id,
                SenderId = m.SenderId,
                SenderName = senderName,
                SenderRole = senderRole,
                MessageType = m.MessageType,
                Body = m.Body,
                AttachmentUrl = m.AttachmentUrl,
                SentAt = m.SentAt
            };
        }).ToList();

        var effectiveEscrowHeld = commission.EscrowHeldAmount;
        var effectiveDisbursed = commission.DisbursedAmount;
        if (effectiveEscrowHeld == 0m)
        {
            var creatorUserId = await _db.CreatorProfiles
                .AsNoTracking()
                .Where(p => p.Id == commission.CreatorId && !p.IsDeleted)
                .Select(p => p.UserId)
                .FirstOrDefaultAsync(cancellationToken);

            if (creatorUserId != Guid.Empty)
            {
                var creatorWallet = await _db.Wallets
                    .AsNoTracking()
                    .FirstOrDefaultAsync(w => w.UserId == creatorUserId && !w.IsDeleted, cancellationToken);

                if (creatorWallet is not null && creatorWallet.LockedBalance > 0m)
                {
                    var holdRows = await _db.WalletTransactions
                        .AsNoTracking()
                        .Where(t => t.WalletId == creatorWallet.Id
                            && !t.IsDeleted
                            && t.RefType == "CommissionFinalHold"
                            && t.RefId == commission.Id)
                        .Select(t => new { t.Type, t.Amount })
                        .ToListAsync(cancellationToken);

                    var creatorHeld = holdRows.Where(t => t.Type == Domain.Enums.WalletTransactionType.EscrowHold).Sum(t => t.Amount)
                                    - holdRows.Where(t => t.Type == Domain.Enums.WalletTransactionType.RefundFromHold).Sum(t => t.Amount)
                                    - holdRows.Where(t => t.Type == Domain.Enums.WalletTransactionType.EscrowRelease).Sum(t => t.Amount);
                    var effectiveCreatorHold = Math.Min(creatorWallet.LockedBalance, Math.Max(0m, creatorHeld));
                    if (effectiveCreatorHold > 0m)
                    {
                        effectiveEscrowHeld = effectiveCreatorHold;
                        effectiveDisbursed = Math.Max(0m, commission.DisbursedAmount - effectiveCreatorHold);
                    }
                }
            }
        }

        return new DisputeArbitrationDetailDto
        {
            DisputeId = dispute.Id,
            CommissionId = commission.Id,
            CommissionTitle = commission.Title,
            CommissionDescription = commission.Description,
            CommissionStatus = commission.Status.ToString(),
            EscrowStatus = commission.EscrowStatus.ToString(),
            TotalPrice = commission.TotalPrice,
            DiscountAmount = commission.DiscountAmount,
            FinalPrice = commission.FinalPrice,
            EscrowHeldAmount = effectiveEscrowHeld,
            DisbursedAmount = effectiveDisbursed,
            CurrentStage = commission.CurrentStage,
            DeadlineAt = commission.DeadlineAt,

            Client = new DisputePartyDto
            {
                UserId = commission.ClientId,
                FullName = client?.FullName ?? "Unknown",
                UserName = client?.UserName ?? string.Empty,
                Email = client?.Email ?? string.Empty
            },

            Creator = new DisputePartyDto
            {
                UserId = commission.CreatorId,
                FullName = creator?.FullName ?? "Unknown",
                UserName = creator?.UserName ?? string.Empty,
                Email = creator?.Email ?? string.Empty
            },

            RaisedBy = new DisputeRaiserDto
            {
                UserId = dispute.RaisedById,
                FullName = raisedBy?.FullName ?? raisedBy?.UserName ?? "Unknown",
                Role = raisedByRole
            },

            Reason = dispute.Reason,
            EvidenceUrls = evidenceList,
            Status = dispute.Status,
            Resolution = dispute.Resolution,
            ClientRefundAmount = dispute.ClientRefundAmount,
            ArtistPayAmount = dispute.ArtistPayAmount,
            ClientRefundPercent = ParseClientRefundPercent(dispute.Resolution),
            AdminNote = dispute.AdminNote,
            CreatedAt = dispute.CreatedAt,
            ResolvedAt = dispute.ResolvedAt,

            Milestones = milestones,
            ChatSnapshot = chatSnapshot
        };
    }

    private static decimal? ParseClientRefundPercent(string? resolution)
    {
        if (resolution == "ClientWin100") return 100m;
        if (resolution == "ArtistWin100") return 0m;
        var value = resolution?.Split('_');
        return value is { Length: 3 } && decimal.TryParse(value[1], out var percent) ? percent : null;
    }
}
