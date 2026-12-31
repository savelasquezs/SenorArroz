using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Interfaces;
using SenorArroz.Domain.Enums;

namespace SenorArroz.Application.Features.CashRegister.Helpers;

public static class CashClosureAuditRecipients
{
    public static async Task<List<string>> LoadAsync(
        IApplicationDbContext context, int branchId, CancellationToken cancellationToken)
    {
        // The old UserRepository.GetAllAsync included the required Branch navigation.
        // Keep that visibility constraint and both tenant filters in the projected query.
        var eligible = from user in context.Users.AsNoTracking()
                       join branch in context.Branches.AsNoTracking()
                           on new { user.TenantId, user.BranchId }
                           equals new { branch.TenantId, BranchId = branch.Id }
                       where user.Active && (user.Role == UserRole.Superadmin
                           || (user.Role == UserRole.Admin && user.BranchId == branchId))
                       select user;

        var emails = await eligible
            .OrderBy(user => user.Role == UserRole.Admin ? 0 : 1)
            .ThenBy(user => user.Name)
            .Select(user => user.Email)
            .ToListAsync(cancellationToken);

        return emails
            .Select(email => email?.Trim())
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToList();
    }
}
