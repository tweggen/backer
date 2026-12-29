using Hannibal.Services.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace Hannibal.Services;

public partial class HannibalService
{
    public async Task DeleteUserAsync(string userId, CancellationToken cancellationToken)
    {
        await _obtainUser();

        if (_currentUser!.Id != userId)
        {
            throw new KeyNotFoundException($"No user found with id {userId}.");
        }

        /*
         * None of these tables has a foreign key to the user, so deleting the
         * account alone would leave the cloud credentials behind and the
         * scheduler creating jobs for the rules. The user store works on this
         * very context, hence one transaction covers both.
         */
        await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);

        var ruleIds = await _rulesOf(userId)
            .Select(r => r.Id)
            .ToListAsync(cancellationToken);

        await _ruleStatesOf(userId).ExecuteDeleteAsync(cancellationToken);
        await _jobsOf(userId).ExecuteDeleteAsync(cancellationToken);
        await _rulesOf(userId).ExecuteDeleteAsync(cancellationToken);
        await _endpointsOf(userId).ExecuteDeleteAsync(cancellationToken);
        await _storagesOf(userId).ExecuteDeleteAsync(cancellationToken);
        await _computersOf(userId).ExecuteDeleteAsync(cancellationToken);
        await _context.OAuthStates.Where(s => s.BackerUserId == userId).ExecuteDeleteAsync(cancellationToken);

        var result = await _userManager.DeleteAsync(_currentUser);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                $"Unable to delete user {userId}: {string.Join(", ", result.Errors.Select(e => e.Code))}");
        }

        await transaction.CommitAsync(cancellationToken);

        foreach (var ruleId in ruleIds)
        {
            await _schedulerEventPublisher.PublishEventAsync(new RuleChangedEvent
            {
                RuleId = ruleId,
                ChangeType = RuleChangeType.Deleted
            });
        }
    }
}
