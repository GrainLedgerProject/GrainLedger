namespace GrainLedger.Api.Features.Identity;

public sealed record ActiveActor(Guid Id, string? Role, Guid? OrganizationId, OrganizationKind? OrganizationKind);

public interface ICurrentAccess
{
    Task<ActiveActor?> GetActiveActorAsync(CancellationToken cancellationToken = default);
    Task<bool> HasPermissionAsync(string permission, CancellationToken cancellationToken = default);
    Task<bool> CanAccessOrganizationAsync(Guid organizationId, CancellationToken cancellationToken = default);
}
