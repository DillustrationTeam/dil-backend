using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Event.Validators;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.Event.Commands;

public record UpdateJuryRoleCommand(
    Guid JuryId,
    Guid AdminId,
    bool IsHeadJury
) : IRequest<(bool Success, string[] Errors)>;

public class UpdateJuryRoleCommandHandler
    : IRequestHandler<UpdateJuryRoleCommand, (bool Success, string[] Errors)>
{
    private readonly IApplicationDbContext _db;

    public UpdateJuryRoleCommandHandler(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<(bool Success, string[] Errors)> Handle(
        UpdateJuryRoleCommand request,
        CancellationToken cancellationToken)
    {
        var jury = await _db.Juries
            .FirstOrDefaultAsync(j => j.Id == request.JuryId && !j.IsDeleted, cancellationToken);

        if (jury == null)
        {
            return (false, ["Không tìm thấy thành viên ban giám khảo."]);
        }

        var platformEvent = await _db.PlatformEvents
            .FirstOrDefaultAsync(e => e.Id == jury.EventId && !e.IsDeleted, cancellationToken);

        if (platformEvent == null)
        {
            return (false, ["Sự kiện không tồn tại hoặc đã bị xóa."]);
        }

        var now = DateTimeOffset.UtcNow;
        var timelineErrors = AddJuryCommandValidator.ValidateCanAddJury(platformEvent, now);
        if (timelineErrors.Count > 0)
        {
            return (false, timelineErrors.ToArray());
        }

        if (request.IsHeadJury)
        {
            // If promoting to Head Jury, demote existing Head Jury first in a transaction
            // so the filtered unique index (IsHeadJury = 1 AND IsDeleted = 0) is never violated
            // by EF Core UPDATE ordering during a single SaveChangesAsync.
            var isRelational = _db.Database.IsRelational();
            await using var tx = isRelational
                ? await _db.Database.BeginTransactionAsync(cancellationToken)
                : null;

            try
            {
                var existingHeadJuries = await _db.Juries
                    .Where(j => j.EventId == jury.EventId && j.Id != jury.Id && j.IsHeadJury && !j.IsDeleted)
                    .ToListAsync(cancellationToken);

                if (existingHeadJuries.Count > 0)
                {
                    foreach (var existing in existingHeadJuries)
                    {
                        existing.IsHeadJury = false;
                    }

                    await _db.SaveChangesAsync(cancellationToken);
                }

                jury.IsHeadJury = true;
                await _db.SaveChangesAsync(cancellationToken);

                if (tx != null)
                {
                    await tx.CommitAsync(cancellationToken);
                }

                return (true, Array.Empty<string>());
            }
            catch
            {
                if (tx != null)
                {
                    await tx.RollbackAsync(cancellationToken);
                }
                throw;
            }
        }
        else if (jury.IsHeadJury)
        {
            // Prevent demoting the sole Head Jury without a replacement
            var hasOtherHeadJury = await _db.Juries
                .AnyAsync(j => j.EventId == jury.EventId && j.Id != jury.Id && j.IsHeadJury && !j.IsDeleted, cancellationToken);

            if (!hasOtherHeadJury)
            {
                return (false, ["Sự kiện phải có ít nhất một Trưởng ban giám khảo. Hãy chỉ định thành viên khác làm Trưởng ban để thay thế."]);
            }
        }

        jury.IsHeadJury = request.IsHeadJury;

        await _db.SaveChangesAsync(cancellationToken);

        return (true, Array.Empty<string>());
    }
}
