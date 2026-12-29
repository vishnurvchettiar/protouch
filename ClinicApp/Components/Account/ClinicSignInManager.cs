using ClinicApp.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ClinicApp.Components.Account;

/// <summary>Stops clients the clinic has marked inactive from signing in, whichever way they sign in. Admins are never blocked.</summary>
public class ClinicSignInManager(
    UserManager<ApplicationUser> userManager,
    IHttpContextAccessor contextAccessor,
    IUserClaimsPrincipalFactory<ApplicationUser> claimsFactory,
    IOptions<IdentityOptions> options,
    ILogger<SignInManager<ApplicationUser>> logger,
    IAuthenticationSchemeProvider schemes,
    IUserConfirmation<ApplicationUser> confirmation,
    ApplicationDbContext db)
    : SignInManager<ApplicationUser>(userManager, contextAccessor, claimsFactory, options, logger, schemes, confirmation)
{
    public override async Task<bool> CanSignInAsync(ApplicationUser user)
    {
        if (!await base.CanSignInAsync(user)) return false;
        var inactive = await db.ClientProfiles.AnyAsync(profile => profile.UserId == user.Id && !profile.IsActive);
        return !inactive || await UserManager.IsInRoleAsync(user, "Admin");
    }
}
