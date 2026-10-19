using Resend;

namespace Helpdesk.Services;

public interface IEmailService
{
    Task SendTestEmailAsync(string to);
}

public class EmailService : IEmailService
{
    private readonly IResend _resend;
    private readonly IConfiguration _configuration;

    public EmailService(
        IResend resend,
        IConfiguration configuration)
    {
        _resend = resend;
        _configuration = configuration;
    }

    public async Task SendTestEmailAsync(string to)
    {
        var fromAddress =
            _configuration["Email:FromAddress"]
            ?? throw new InvalidOperationException(
                "Email sender is not configured.");

        var message = new EmailMessage
        {
            From = fromAddress,
            Subject = "Helpdesk Email Test",
            TextBody =
                "Email integration for Helpdesk API is working.",
            HtmlBody = """
                <h2>Helpdesk Email Test</h2>
                <p>Your email integration is working.</p>
                """
        };

        message.To.Add(to);

        await _resend.EmailSendAsync(message);
    }
}