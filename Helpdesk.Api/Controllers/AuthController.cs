using Helpdesk.Services;
using Helpdesk.Dtos.Auth;
using Microsoft.AspNetCore.Mvc;

namespace Helpdesk.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly AuthService _authService;
    private readonly FrontendOriginPolicy _frontendOriginPolicy;

    public AuthController(
        AuthService authService,
        FrontendOriginPolicy frontendOriginPolicy)
    {
        _authService = authService;
        _frontendOriginPolicy = frontendOriginPolicy;
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login(
        LoginRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _authService.Login(
            request,
            cancellationToken);

        Response.Cookies.Append(
            "refreshToken",
            result.RefreshToken,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.None,
                Expires = result.RefreshTokenExpiresAt,
                Path = "/api/Auth"
            });

        return Ok(result.Response);
    }

    [HttpPost("refresh")]
    public async Task<IActionResult> Refresh(
        CancellationToken cancellationToken)
    {
        if (!_frontendOriginPolicy.IsAllowed(Request))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = "Forbidden."
            });
        }

        if (!Request.Cookies.TryGetValue(
            "refreshToken",
            out var refreshToken))
        {
            return Unauthorized(new
            {
                message = "Refresh token is missing."
            });
        }

        var result = await _authService.Refresh(
            refreshToken,
            cancellationToken);

        Response.Cookies.Append(
            "refreshToken",
            result.RefreshToken,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.None,
                Expires = result.RefreshTokenExpiresAt,
                Path = "/api/Auth"
            });

        return Ok(result.Response);
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(
        CancellationToken cancellationToken)
    {
        if (!_frontendOriginPolicy.IsAllowed(Request))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                message = "Forbidden."
            });
        }

        Request.Cookies.TryGetValue(
            "refreshToken",
            out var refreshToken);

        await _authService.Logout(
            refreshToken,
            cancellationToken);

        Response.Cookies.Delete(
            "refreshToken",
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.None,
                Path = "/api/Auth"
            });

        return Ok(new
        {
            message = "Logout successful."
        });
    }
}
