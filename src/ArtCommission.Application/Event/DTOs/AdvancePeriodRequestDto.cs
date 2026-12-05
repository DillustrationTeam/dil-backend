namespace ArtCommission.Application.Event.DTOs;

public class AdvancePeriodRequestDto
{
    /// <summary>
    /// Optional expected next phase ("submission", "judging", "voting", "ended") for forward-only progression.
    /// </summary>
    public string? TargetPeriod { get; set; }
}
