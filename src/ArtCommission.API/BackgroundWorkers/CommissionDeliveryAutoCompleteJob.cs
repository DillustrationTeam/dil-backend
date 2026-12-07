using ArtCommission.Application.Commission.Interfaces;

namespace ArtCommission.API.BackgroundWorkers;

/// <summary>Auto-completes delivered commissions that have waited past the 72-hour client acceptance window.</summary>
public sealed class CommissionDeliveryAutoCompleteJob
{
    private readonly ICommissionService _commissionService;

    public CommissionDeliveryAutoCompleteJob(ICommissionService commissionService)
    {
        _commissionService = commissionService;
    }

    public Task RunAsync(CancellationToken cancellationToken) =>
        _commissionService.ProcessDeliveredAutoCompleteDeadlinesAsync(cancellationToken);
}
