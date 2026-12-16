using System.IO;
using ArtCommission.Application.Commission.DTOs;

namespace ArtCommission.Application.Commission.Interfaces;

public sealed record DeliverableUploadItem(Stream FileStream, string ContentType, string FileName, long Length);

public interface ICommissionService
{
    Task<CommissionDto> CreateCommissionAsync(CreateCommissionRequest request, Guid clientId, CancellationToken cancellationToken = default);
    Task<(List<CommissionDto> Items, int TotalItems)> GetCommissionsAsync(string? status, string? role, Guid userId, int page = 1, int pageSize = 10, CancellationToken cancellationToken = default);
    Task<CommissionDetailDto?> GetCommissionByIdAsync(Guid id, Guid userId, CancellationToken cancellationToken = default);
    Task<CommissionDto> RespondCommissionAsync(Guid id, RespondCommissionRequest request, Guid creatorId, CancellationToken cancellationToken = default);
    Task<CommissionDto> RespondToCounterofferAsync(Guid id, bool accept, Guid clientId, CancellationToken cancellationToken = default);
    Task<CommissionDto> DepositEscrowAsync(Guid id, Guid clientId, string paymentMethod, CancellationToken cancellationToken = default);
    Task<CommissionDto> AcceptWorkroomTermsAsync(Guid id, Guid userId, CancellationToken cancellationToken = default);
    
    Task<MilestoneDto> SubmitMilestoneWipAsync(Guid commissionId, Guid milestoneId, string? creatorNote, Stream? fileStream, string? contentType, Guid creatorId, CancellationToken cancellationToken = default);
    Task<string> GetMilestoneWipPreviewUrlAsync(Guid commissionId, Guid milestoneId, Guid userId, CancellationToken cancellationToken = default);
    
    Task<MilestoneDto> ApproveMilestoneAsync(Guid commissionId, Guid milestoneId, Guid clientId, CancellationToken cancellationToken = default);
    Task<MilestoneDto> RequestMilestoneRevisionAsync(Guid commissionId, Guid milestoneId, RequestRevisionRequest request, Guid clientId, CancellationToken cancellationToken = default);
    
    Task<CommissionDto> DeliverFinalWorkAsync(Guid id, Stream fileStream, string contentType, string fileName, Guid creatorId, CancellationToken cancellationToken = default);
    Task<CommissionDto> DeliverFinalWorkAsync(Guid id, IReadOnlyList<DeliverableUploadItem> files, Guid creatorId, CancellationToken cancellationToken = default);
    Task<DeliverablesManifestDto> GetDeliverablesManifestAsync(Guid id, Guid userId, CancellationToken cancellationToken = default);
    Task<(Stream Stream, string FileName)> OpenDeliverableStreamAsync(Guid id, string fileId, Guid userId, CancellationToken cancellationToken = default);
    Task<DeliverablesManifestDto> DeleteDeliverableFileAsync(Guid id, string fileId, Guid creatorId, CancellationToken cancellationToken = default);
    Task<CommissionDto> CompleteCommissionAsync(Guid id, Guid clientId, CancellationToken cancellationToken = default);
    Task<CommissionDto> CompleteCommissionAsync(Guid id, Guid clientId, string? expectedManifestVersion, CancellationToken cancellationToken = default);
    Task<FinalDownloadDto> GetFinalDownloadUrlAsync(Guid id, Guid userId, CancellationToken cancellationToken = default);
    Task<FinalDownloadDto> GetFinalDownloadUrlAsync(Guid id, Guid userId, string? fileId, CancellationToken cancellationToken = default);
    
    Task<CommissionDto> CancelCommissionAsync(Guid id, CancelWithPolicyRequest request, Guid userId, CancellationToken cancellationToken = default);
    Task<CommissionDto> RespondCancellationRequestAsync(Guid id, bool approve, Guid userId, CancellationToken cancellationToken = default);
    Task ProcessCancellationDeadlinesAsync(CancellationToken cancellationToken = default);
    Task ProcessMilestoneAutoAcceptDeadlinesAsync(CancellationToken cancellationToken = default);
    Task ProcessDeliveredAutoCompleteDeadlinesAsync(CancellationToken cancellationToken = default);
    
    Task<ArtCommission.Application.Dispute.CommissionDispute.DTOs.CommissionDisputeDto> CreateDisputeAsync(Guid id, CreateDisputeRequest request, Guid raisedById, CancellationToken cancellationToken = default);
    Task<ArtCommission.Application.Dispute.CommissionDispute.DTOs.CommissionDisputeDto?> GetDisputeByCommissionIdAsync(Guid id, Guid userId, CancellationToken cancellationToken = default);
    Task<ReviewDto> CreateReviewAsync(Guid id, CreateReviewRequest request, Guid reviewerId, CancellationToken cancellationToken = default);
    Task<ReviewDto> ReplyReviewAsync(Guid id, string replyComment, Guid creatorId, CancellationToken cancellationToken = default);
    Task<TipResultDto> SendTipAsync(Guid id, SendTipRequest request, Guid clientId, CancellationToken cancellationToken = default);
    Task<RenameCommissionResultDto> RenameCommissionAsync(Guid id, string newTitle, Guid userId, CancellationToken cancellationToken = default);
}
