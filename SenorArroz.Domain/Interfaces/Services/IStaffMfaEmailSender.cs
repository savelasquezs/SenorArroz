namespace SenorArroz.Domain.Interfaces.Services;

public interface IStaffMfaEmailSender
{
    Task<bool> SendCodeAsync(string recipient, string code, Guid id, CancellationToken cancellationToken);
}
