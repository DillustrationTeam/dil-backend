namespace ArtCommission.Application.Common.Interfaces;

public interface IEventSubmissionRealtimePublisher
{
    Task PublishSubmissionChangedAsync(
        Guid userId,
        Guid eventId,
        Guid submissionId,
        string action,
        CancellationToken cancellationToken = default);
}
