using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Identity;

public sealed class PermissionAuthorizationHandler(ICurrentAccess access, IHttpContextAccessor accessor, AppDbContext db) : AuthorizationHandler<PermissionRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return;
        ActiveActor? actor;
        if (accessor.HttpContext?.User is { } httpUser &&
            Guid.TryParse(httpUser.FindFirstValue(ClaimTypes.NameIdentifier), out var httpUserId) &&
            httpUserId == id)
        {
            actor = await access.GetActiveActorAsync(accessor.HttpContext.RequestAborted);
        }
        else
        {
            actor = await db.Users.AsNoTracking()
                .Where(x => x.Id == id && x.IsActive)
                .Select(x => new ActiveActor(x.Id, x.Role, x.OrganizationId, x.Organization != null ? x.Organization.Kind : null))
                .SingleOrDefaultAsync();
        }
        if (actor?.Role is { } role && Roles.All.TryGetValue(role, out var definition) && definition.Permissions.Contains(requirement.Permission))
            context.Succeed(requirement);
    }
}
