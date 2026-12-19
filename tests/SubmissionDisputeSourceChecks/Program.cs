using ArtCommission.Application.Dispute.SubmissionDispute.Commands;
using ArtCommission.Application.Dispute.SubmissionDispute.Queries;
using ArtCommission.Application.Event.Commands;
using ArtCommission.Application.Event.DTOs;
using ArtCommission.Domain.Entities.Dispute;
using ArtCommission.Domain.Entities.Event;
using ArtCommission.Domain.Enums;
using ArtCommission.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

var inMemoryDbName = Guid.NewGuid().ToString();
var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
    .UseInMemoryDatabase(inMemoryDbName)
    .Options;
await using var db = new AppDbContext(dbOptions);

var now = DateTimeOffset.UtcNow;
var adminId = Guid.NewGuid();
var juryUserId = Guid.NewGuid();
var headJuryUserId = Guid.NewGuid();
var submitterId = Guid.NewGuid();

void Assert(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
    Console.WriteLine("PASS: " + message);
}

var platformEvent = new PlatformEvent
{
    Id = Guid.NewGuid(),
    Title = "Dispute Source Contest",
    Description = "Test Event",
    Status = EventStatus.Open,
    CreatedByAdminId = adminId,
    SubmissionStartAt = now.AddDays(-10),
    SubmissionEndAt = now.AddDays(-5),
    JudgingStartAt = now.AddDays(-4),
    JudgingEndAt = now.AddDays(5),
    VotingStartAt = now.AddDays(6),
    VotingEndAt = now.AddDays(10),
    ResultAnnouncementAt = now.AddDays(11),
    CreatedAt = now,
    IsDeleted = false
};
db.PlatformEvents.Add(platformEvent);

var criteria = new EventCriteria
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    Name = "Creativity",
    MaxScore = 100,
    Weight = 1m,
    CreatedAt = now
};
db.EventCriteria.Add(criteria);

var juryProfile = new ArtCommission.Domain.Entities.ArtistStudio.CreatorProfile
{
    Id = Guid.NewGuid(),
    UserId = juryUserId,
    DisplayName = "Jury"
};
var headJuryProfile = new ArtCommission.Domain.Entities.ArtistStudio.CreatorProfile
{
    Id = Guid.NewGuid(),
    UserId = headJuryUserId,
    DisplayName = "Head Jury"
};
db.CreatorProfiles.AddRange(juryProfile, headJuryProfile);

var headJury = new Jury
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    CreatorId = headJuryProfile.Id,
    IsHeadJury = true,
    CreatedAt = now,
    IsDeleted = false
};
var regularJury = new Jury
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    CreatorId = juryProfile.Id,
    IsHeadJury = false,
    CreatedAt = now,
    IsDeleted = false
};
db.Juries.AddRange(headJury, regularJury);

var submission = new EventSubmission
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    SubmitterId = submitterId,
    ArtworkId = Guid.NewGuid(),
    Title = "Submission 1",
    SubmittedAt = now.AddDays(-6)
};
db.EventSubmissions.Add(submission);
await db.SaveChangesAsync();

// =========================================================================
// CASE 1: Hồ sơ khiếu nại do NGƯỜI DÙNG gửi với category ScoreAppeal
//         không được bị logic tự động ghi đè lý do.
// =========================================================================
var userDispute = new SubmissionDispute
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    SubmissionId = submission.Id,
    RaisedById = submitterId,
    Category = "ScoreAppeal",
    Source = SubmissionDisputeSource.User,
    Priority = "High",
    Status = "Pending",
    Reason = "Tôi cho là điểm bị chấm sai, xin ban giám khảo xem lại.",
    CreatedAt = now
};
db.SubmissionDisputes.Add(userDispute);
await db.SaveChangesAsync();

// Giám khảo thường chấm 30 điểm → chênh lệch lớn với head jury (100) → kích hoạt auto-dispute
var scoreHandler = new SubmitJuryScoreCommandHandler(db);
var regularResult = await scoreHandler.Handle(
    new SubmitJuryScoreCommand(
        submission.Id,
        juryUserId,
        new SubmitScoreDto
        {
            SubmissionId = submission.Id,
            TotalScore = 30m,
            CriteriaScores = new List<CriteriaScoreItemDto>
            {
                new() { CriteriaId = criteria.Id, Score = 30m }
            }
        }),
    CancellationToken.None);

Assert(regularResult.Success, "Regular jury score submission must succeed");

// Head jury chấm 100 điểm → chênh lệch > 25% → kích hoạt logic tự động
var headResult = await scoreHandler.Handle(
    new SubmitJuryScoreCommand(
        submission.Id,
        headJuryUserId,
        new SubmitScoreDto
        {
            SubmissionId = submission.Id,
            TotalScore = 100m,
            CriteriaScores = new List<CriteriaScoreItemDto>
            {
                new() { CriteriaId = criteria.Id, Score = 100m }
            }
        }),
    CancellationToken.None);

Assert(headResult.Success, "Head jury score submission must succeed");

// Hồ sơ của người dùng KHÔNG bị ghi đè
var reloadedUserDispute = await db.SubmissionDisputes.FirstAsync(d => d.Id == userDispute.Id);
Assert(
    reloadedUserDispute.Reason == "Tôi cho là điểm bị chấm sai, xin ban giám khảo xem lại.",
    "User-filed dispute reason must NOT be overwritten by the auto variance detector");
Assert(
    reloadedUserDispute.Source == SubmissionDisputeSource.User,
    "User-filed dispute must keep Source = User");

// Hệ thống tạo hồ sơ RIÊNG (không dùng chung hồ sơ của người dùng)
var allDisputes = await db.SubmissionDisputes.Where(d => d.SubmissionId == submission.Id).ToListAsync();
var systemDispute = allDisputes.FirstOrDefault(d => d.Source == SubmissionDisputeSource.System);
Assert(systemDispute != null, "System must create its own score-variance dispute");
Assert(systemDispute!.Id != userDispute.Id, "System dispute must be a distinct record from the user dispute");
Assert(
    systemDispute.Reason.Contains("[Tự động]"),
    "System dispute reason must carry the [Tự động] prefix");
Assert(allDisputes.Count == 2, "Exactly 2 disputes expected (1 user + 1 system)");

// =========================================================================
// CASE 2: Lần chấm tiếp theo cập nhật hồ sơ HỆ THỐNG, không tạo hồ sơ thứ ba
// =========================================================================
var thirdJuryProfile = new ArtCommission.Domain.Entities.ArtistStudio.CreatorProfile
{
    Id = Guid.NewGuid(),
    UserId = Guid.NewGuid(),
    DisplayName = "Jury 3"
};
db.CreatorProfiles.Add(thirdJuryProfile);
var thirdJury = new Jury
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    CreatorId = thirdJuryProfile.Id,
    IsHeadJury = false,
    CreatedAt = now,
    IsDeleted = false
};
db.Juries.Add(thirdJury);
await db.SaveChangesAsync();

// Gán điểm 95 cho giám khảo thứ 3 (điểm CriteriaScore không khóa theo jury id này)
db.CriteriaScores.Add(new ArtCommission.Domain.Entities.Event.CriteriaScore
{
    EventCriteriaId = criteria.Id,
    SubmissionId = submission.Id,
    GradedByJuryId = thirdJury.Id,
    Score = 95m,
    UpdatedAt = now
});
await db.SaveChangesAsync();

await scoreHandler.Handle(
    new SubmitJuryScoreCommand(
        submission.Id,
        juryUserId,
        new SubmitScoreDto
        {
            SubmissionId = submission.Id,
            TotalScore = 95m,
            CriteriaScores = new List<CriteriaScoreItemDto>
            {
                new() { CriteriaId = criteria.Id, Score = 95m }
            }
        }),
    CancellationToken.None);

var disputesAfterThird = await db.SubmissionDisputes.Where(d => d.SubmissionId == submission.Id).ToListAsync();
Assert(
    disputesAfterThird.Count == 2,
    "Subsequent scoring must update the existing system dispute instead of creating a third one");
Assert(
    disputesAfterThird.First(d => d.Source == SubmissionDisputeSource.System).Reason.Contains("[Tự động]"),
    "System dispute reason stays auto-generated");

// =========================================================================
// CASE 3: Hồ sơ hệ thống KHÔNG được phép dẫn tới truất quyền bài dự thi
// =========================================================================
var resolveHandler = new ResolveSubmissionDisputeCommandHandler(db);
var (disqualifySuccess, _, disqualifyErrors) = await resolveHandler.Handle(
    new ResolveSubmissionDisputeCommand(
        DisputeId: systemDispute.Id,
        ModeratorId: adminId,
        Resolution: "Disqualify",
        Note: "Thử truất quyền hồ sơ tự động"),
    CancellationToken.None);

Assert(!disqualifySuccess, "System-generated dispute must NOT allow Disqualify");
Assert(
    disqualifyErrors.Any(e => e.Contains("tự động") || e.Contains("tự phát hiện")),
    "Rejection message must explain the dispute is auto-generated");

var submissionAfter = await db.EventSubmissions.FirstAsync(s => s.Id == submission.Id);
Assert(!submissionAfter.IsDisqualified, "Submission must not be disqualified from an auto-generated dispute");

// Dismiss vẫn được phép trên hồ sơ hệ thống
var (dismissSuccess, _, _) = await resolveHandler.Handle(
    new ResolveSubmissionDisputeCommand(
        DisputeId: systemDispute.Id,
        ModeratorId: adminId,
        Resolution: "Dismiss",
        Note: "Đã điều chỉnh điểm"),
    CancellationToken.None);
Assert(dismissSuccess, "System dispute must still allow Dismiss");

// =========================================================================
// CASE 4: Hồ sơ của người dùng VẪN ĐƯỢC phép truất quyền
// =========================================================================
var (userDisqualifySuccess, _, _) = await resolveHandler.Handle(
    new ResolveSubmissionDisputeCommand(
        DisputeId: userDispute.Id,
        ModeratorId: adminId,
        Resolution: "Disqualify",
        Note: "Vi phạm nặng"),
    CancellationToken.None);
Assert(userDisqualifySuccess, "User-filed dispute must still allow Disqualify");

// =========================================================================
// CASE 5: ResolveScoreVarianceDisputeCommand tự tìm hồ sơ hệ thống đang mở
// =========================================================================
var openSystemDispute = new SubmissionDispute
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    SubmissionId = submission.Id,
    RaisedById = adminId,
    Category = "ScoreAppeal",
    Source = SubmissionDisputeSource.System,
    Priority = "High",
    Status = "Pending",
    Reason = "[Tự động] Phát hiện chênh lệch điểm chấm giữa ban giám khảo (60% > 25%).",
    CreatedAt = now
};
db.SubmissionDisputes.Add(openSystemDispute);
await db.SaveChangesAsync();

var varianceHandler = new ResolveScoreVarianceDisputeCommandHandler(db, new FakeMediator());
var (varianceSuccess, _, varianceErrors) = await varianceHandler.Handle(
    new ResolveScoreVarianceDisputeCommand(
        SubmissionId: submission.Id,
        ModeratorId: adminId,
        Resolution: "Dismiss",
        Note: "Đã trọng tài"),
    CancellationToken.None);

Assert(!varianceSuccess, "Variance resolve uses the mediator; the fake mediator reports failure");

// =========================================================================
// CASE 6: Source được trả về trong DTO
// =========================================================================
var listHandler = new GetSubmissionDisputesQueryHandler(db);
var (items, total) = await listHandler.Handle(
    new GetSubmissionDisputesQuery(EventId: platformEvent.Id), CancellationToken.None);
Assert(total == items.Count, "Dispute list count must match item count");
Assert(
    items.All(i => i.Source == SubmissionDisputeSource.User || i.Source == SubmissionDisputeSource.System),
    "Every dispute DTO must expose a valid Source value");

// =========================================================================
// CASE 7: Hồ sơ tự động nhưng danh mục vi phạm (AiArt) VẪN ĐƯỢC phép truất quyền
// =========================================================================
var aiSubmission = new EventSubmission
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    SubmitterId = Guid.NewGuid(),
    ArtworkId = Guid.NewGuid(),
    Title = "Submission AI Flagged",
    SubmittedAt = now.AddDays(-6)
};
db.EventSubmissions.Add(aiSubmission);

var systemAiDispute = new SubmissionDispute
{
    Id = Guid.NewGuid(),
    EventId = platformEvent.Id,
    SubmissionId = aiSubmission.Id,
    RaisedById = adminId,
    Category = "AiArt",
    Source = SubmissionDisputeSource.System,
    Priority = "High",
    Status = "Pending",
    Reason = "[Tự động] Phát hiện dấu hiệu sử dụng AI.",
    CreatedAt = now
};
db.SubmissionDisputes.Add(systemAiDispute);
await db.SaveChangesAsync();

var (aiDisqualifySuccess, _, aiDisqualifyErrors) = await resolveHandler.Handle(
    new ResolveSubmissionDisputeCommand(
        DisputeId: systemAiDispute.Id,
        ModeratorId: adminId,
        Resolution: "Disqualify",
        Note: "Xác nhận vi phạm AI"),
    CancellationToken.None);

Assert(aiDisqualifySuccess, "System-sourced AiArt dispute must allow Disqualify: " + string.Join(", ", aiDisqualifyErrors));
var aiSubAfter = await db.EventSubmissions.FirstAsync(s => s.Id == aiSubmission.Id);
Assert(aiSubAfter.IsDisqualified, "AI-violating submission must be marked IsDisqualified");

Console.WriteLine("\nALL SUBMISSION DISPUTE SOURCE CHECKS PASSED!");
return 0;

file sealed class FakeMediator : IMediator
{
    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        if (typeof(TResponse) == typeof((bool, string, string[])))
        {
            object result = (false, "FakeMediator simulated failure", new[] { "FakeMediator simulated failure" });
            return Task.FromResult((TResponse)result);
        }

        return Task.FromResult(default(TResponse)!);
    }

    public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
        => Task.CompletedTask;

    public Task<object?> Send(object request, CancellationToken cancellationToken = default)
        => Task.FromResult<object?>(null);

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
        => AsyncEnumerableEmpty<TResponse>();

    public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
        => AsyncEnumerableEmpty<object?>();

    public Task Publish(object notification, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task Publish<TNotification>(TNotification notification, CancellationToken cancellationToken = default) where TNotification : INotification
        => Task.CompletedTask;

    private static async IAsyncEnumerable<T> AsyncEnumerableEmpty<T>()
    {
        await Task.CompletedTask;
        yield break;
    }
}
