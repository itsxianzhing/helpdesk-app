using Helpdesk.Services;
using Microsoft.AspNetCore.Mvc;

namespace Helpdesk.Controllers;

[ApiController]
[Route("api/dev/email-test")]
public class EmailTestController : ControllerBase
{
    private readonly IEmailService _emailService;
    private readonly IHostEnvironment _environment;

    public EmailTestController(
        IEmailService emailService,
        IHostEnvironment environment)
    {
        _emailService = emailService;
        _environment = environment;
    }

    [HttpPost]
    public async Task<IActionResult> Send(
        [FromBody] EmailTestRequest request)
    {
        if (!_environment.IsDevelopment())
            return NotFound();

        await _emailService.SendTestEmailAsync(request.To);

        return Ok(new
        {
            message = "Email sent to provider for delivery."
        });
    }
}

public sealed record EmailTestRequest(string To);
