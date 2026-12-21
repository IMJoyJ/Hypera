using System.Security.Claims;
using Hypera.Platform.Domain;
using Hypera.Platform.Services;
using Microsoft.AspNetCore.Components.Authorization;

namespace Hypera.Web.Wasm.Services;

public sealed class BrowserLocalAuthStateProvider(IAuthService authService) : AuthenticationStateProvider
{
    public override async Task<AuthenticationState> GetAuthenticationStateAsync()
    {
        AppUser localAdmin = await authService.GetOrEnsureLocalAdminAsync();
        Claim[] claims =
        [
            new(ClaimTypes.NameIdentifier, localAdmin.Id.ToString("D")),
            new(ClaimTypes.Name, localAdmin.Username),
            new(ClaimTypes.Role, UserRole.Admin.ToString()),
        ];

        var identity = new ClaimsIdentity(claims, authenticationType: "BrowserLocalAdmin");
        return new AuthenticationState(new ClaimsPrincipal(identity));
    }
}
