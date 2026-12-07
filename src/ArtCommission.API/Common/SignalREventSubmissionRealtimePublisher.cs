using ArtCommission.API.Hubs;
using ArtCommission.Application.Common.Interfaces;
using Microsoft.AspNetCore.SignalR;

namespace ArtCommission.API.Common;

public class SignalREventSubmissionRealtimePublisher : IEventSubmissionRealtimePublisher
{
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ILogger<SignalREventSubmissionRealtimePublisher> _logger;

    public SignalREventSubmissionRealtimePublisher(
        IHubContext<NotificationHub> hubContext,
        ILogger<SignalREventSubmissionRealtimePublisher> logger)
    {
        _hubContext = hubContext;
        _logger = logger;
    }

    public async Task PublishSubmissionChangedAsync(
        Guid userId,
        Guid eventId,
        Guid submissionId,
        string action,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _hubContext.Clients
                .Group(NotificationHub.UserGroup(userId))
                .SendAsync(
                    "EventSubmissionChanged",
                    new { eventId, submissionId, action },
                    cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Không thể đẩy EventSubmissionChanged cho UserId={UserId}, EventId={EventId}.",
                userId,
                eventId);
        }
    }
}
