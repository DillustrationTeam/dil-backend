using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Event.DTOs;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.Event.Queries;

public record GetSubmissionsByEventIdQuery(
    Guid EventId,
    string? Title = null,
    string? SubmitterName = null,
    string? Search = null,
    bool? AiScanPassed = null,
    string? SortBy = "date",
    int Page = 1,
    int PageSize = 10,
    Guid? CurrentUserId = null,
    bool IsAdmin = false
) : IRequest<(IReadOnlyList<EventSubmissionDto> Items, int TotalCount)>;

public class GetSubmissionsByEventIdQueryHandler 
    : IRequestHandler<GetSubmissionsByEventIdQuery, (IReadOnlyList<EventSubmissionDto> Items, int TotalCount)>
{
    private const int MaxPageSize = 50;
    private readonly IApplicationDbContext _db;

    public GetSubmissionsByEventIdQueryHandler(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<(IReadOnlyList<EventSubmissionDto> Items, int TotalCount)> Handle(
        GetSubmissionsByEventIdQuery request,
        CancellationToken cancellationToken)
    {
        var platformEvent = await _db.PlatformEvents
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == request.EventId && !e.IsDeleted, cancellationToken);

        if (platformEvent == null
            || (platformEvent.Status == Domain.Enums.EventStatus.Draft
                && (!request.CurrentUserId.HasValue
                    || request.CurrentUserId.Value == Guid.Empty
                    || platformEvent.CreatedByAdminId != request.CurrentUserId.Value)))
        {
            return (Array.Empty<EventSubmissionDto>(), 0);
        }

        var now = DateTimeOffset.UtcNow;
        var isAnnounced = platformEvent.Status == Domain.Enums.EventStatus.Ended || 
                          (platformEvent.ResultAnnouncementAt != default && now >= platformEvent.ResultAnnouncementAt);

        Guid? currentJuryId = null;
        if (request.CurrentUserId.HasValue && request.CurrentUserId.Value != Guid.Empty)
        {
            currentJuryId = await _db.Juries
                .AsNoTracking()
                .Include(j => j.Creator)
                .Where(j =>
                    j.EventId == request.EventId &&
                    !j.IsDeleted &&
                    (j.CreatorId == request.CurrentUserId.Value || (j.Creator != null && j.Creator.UserId == request.CurrentUserId.Value)))
                .Select(j => (Guid?)j.Id)
                .FirstOrDefaultAsync(cancellationToken);
        }

        var canViewSecretScores = request.IsAdmin || currentJuryId.HasValue;

        var canViewScores = isAnnounced || canViewSecretScores;

        var page = request.Page <= 0 ? 1 : request.Page;
        var pageSize = request.PageSize <= 0 ? 10 : Math.Min(request.PageSize, MaxPageSize);

        var query = _db.EventSubmissions
            .AsNoTracking()
            .Where(s => s.EventId == request.EventId && (s.Event == null || !s.Event.IsDeleted) && !s.IsDisqualified);

        if (request.AiScanPassed.HasValue)
        {
            query = query.Where(s => s.AiScanPassed == request.AiScanPassed.Value);
        }

        if (!string.IsNullOrWhiteSpace(request.Title))
        {
            var title = request.Title.Trim();
            query = query.Where(s => s.Title.Contains(title));
        }

        if (!string.IsNullOrWhiteSpace(request.SubmitterName))
        {
            var submitter = request.SubmitterName.Trim();
            query = query.Where(s => s.Submitter != null && (
                (s.Submitter.FullName != null && s.Submitter.FullName.Contains(submitter)) ||
                (s.Submitter.UserName != null && s.Submitter.UserName.Contains(submitter))
            ));
        }

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var keyword = request.Search.Trim();
            query = query.Where(s =>
                s.Title.Contains(keyword) ||
                (s.Description != null && s.Description.Contains(keyword)) ||
                (s.Submitter != null && (
                    (s.Submitter.FullName != null && s.Submitter.FullName.Contains(keyword)) ||
                    (s.Submitter.UserName != null && s.Submitter.UserName.Contains(keyword))
                )) ||
                (s.Artwork != null && s.Artwork.Title != null && s.Artwork.Title.Contains(keyword))
            );
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var sortField = request.SortBy?.Trim().ToLowerInvariant() ?? "date";
        if (sortField.EndsWith("_desc"))
        {
            sortField = sortField[..^5];
        }
        else if (sortField.EndsWith("_asc"))
        {
            sortField = sortField[..^4];
        }

        // If user is not authorized to view scores, do not leak ranking by sorting by secret score
        if (!canViewScores && sortField == "score")
        {
            sortField = "votes";
        }

        // Quy tắc: thứ tự sort luôn là descending
        query = sortField switch
        {
            "title" => query.OrderByDescending(s => s.Title).ThenByDescending(s => s.SubmittedAt),
            "vote" or "votes" or "votecount" or "popularity" => query.OrderByDescending(s => s.VoteCount).ThenByDescending(s => s.SubmittedAt),
            "score" => query.OrderByDescending(s => s.Score).ThenByDescending(s => s.VoteCount).ThenByDescending(s => s.SubmittedAt),
            _ => query.OrderByDescending(s => s.SubmittedAt)
        };

        var items = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new EventSubmissionDto
            {
                Id = s.Id,
                EventId = s.EventId,
                EventTitle = s.Event != null ? s.Event.Title : null,
                SubmitterId = s.SubmitterId,
                SubmitterName = s.Submitter != null ? s.Submitter.FullName : null,
                SubmitterUsername = s.Submitter != null ? s.Submitter.UserName : null,
                SubmitterAvatarUrl = null,
                ArtworkId = s.ArtworkId,
                Title = s.Title,
                Description = s.Description,
                ArtworkTitle = s.Artwork != null ? s.Artwork.Title : null,
                ArtworkImageUrl = s.Artwork != null ? s.Artwork.ImageUrl : null,
                ArtworkThumbnailUrl = s.Artwork != null ? s.Artwork.ThumbnailUrl : null,
                AiScanPassed = s.AiScanPassed,
                VoteCount = s.VoteCount,
                Score = canViewScores ? s.Score : null,
                AdminNote = canViewScores ? s.AdminNote : null,
                IsDisqualified = s.IsDisqualified,
                SubmittedAt = s.SubmittedAt
            })
            .ToListAsync(cancellationToken);

        if (currentJuryId.HasValue && items.Count > 0)
        {
            var returnedSubmissionIds = items.Select(i => i.Id).ToList();
            var myCriteriaScores = await _db.CriteriaScores
                .AsNoTracking()
                .Where(cs => cs.GradedByJuryId == currentJuryId.Value && returnedSubmissionIds.Contains(cs.SubmissionId))
                .ToListAsync(cancellationToken);

            var myScoresBySubmission = myCriteriaScores
                .GroupBy(cs => cs.SubmissionId)
                .ToDictionary(
                    g => g.Key,
                    g => g.ToDictionary(x => x.EventCriteriaId, x => x.Score));

            var myLastGradedAtBySubmission = myCriteriaScores
                .GroupBy(cs => cs.SubmissionId)
                .ToDictionary(
                    g => g.Key,
                    g => g.Max(x => x.UpdatedAt));

            var reEvalRequestedAtBySubmission = await _db.SubmissionDisputes
                .AsNoTracking()
                .Where(d =>
                    d.SubmissionId.HasValue &&
                    returnedSubmissionIds.Contains(d.SubmissionId.Value) &&
                    d.Status == "Resolved" &&
                    d.Resolution == "RequestReEvaluation" &&
                    d.ResolvedAt.HasValue)
                .GroupBy(d => d.SubmissionId!.Value)
                .Select(g => new { SubmissionId = g.Key, LatestResolvedAt = g.Max(d => d.ResolvedAt!.Value) })
                .ToDictionaryAsync(x => x.SubmissionId, x => x.LatestResolvedAt, cancellationToken);

            for (int i = 0; i < items.Count; i++)
            {
                if (myScoresBySubmission.TryGetValue(items[i].Id, out var critMap) && critMap.Count > 0)
                {
                    bool isReEvaluationOpen =
                        reEvalRequestedAtBySubmission.TryGetValue(items[i].Id, out var reEvalAt) &&
                        myLastGradedAtBySubmission.TryGetValue(items[i].Id, out var lastGradedAt) &&
                        reEvalAt > lastGradedAt;

                    items[i] = items[i] with
                    {
                        CurrentJuryHasGraded = !isReEvaluationOpen,
                        CurrentJuryScore = critMap.Values.Sum(),
                        CurrentJuryCriteriaScores = critMap
                    };
                }
                else
                {
                    items[i] = items[i] with
                    {
                        CurrentJuryHasGraded = false,
                        CurrentJuryScore = null,
                        CurrentJuryCriteriaScores = null
                    };
                }
            }
        }

        return (items, totalCount);
    }
}

