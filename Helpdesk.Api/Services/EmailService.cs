
using System.Net;
using Resend;

namespace Helpdesk.Services;

public interface IEmailService
{
    Task SendTestEmailAsync(string to);

    Task SendTicketCreatedEmailAsync(
        string to,
        string ticketNumber,
        string title,
        string description);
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
        var fromAddress = GetFromAddress();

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

    public async Task SendTicketCreatedEmailAsync(
        string to,
        string ticketNumber,
        string title,
        string description)
    {
        var fromAddress = GetFromAddress();

        // Escape user input sebelum dimasukkan ke HTML.
        var safeTicketNumber = WebUtility.HtmlEncode(ticketNumber);
        var safeTitle = WebUtility.HtmlEncode(title);
        var safeDescription = WebUtility.HtmlEncode(description);

        var message = new EmailMessage
        {
            From = fromAddress,
            Subject = $"New Helpdesk Ticket: {ticketNumber}",

            TextBody = $"""
                A new ticket has been created.

                Ticket Number: {ticketNumber}
                Title: {title}

                Description:
                {description}
                """,

            HtmlBody = $"""
                <h2>New Helpdesk Ticket</h2>
                <p>A new ticket has been created.</p>

                <p><strong>Ticket Number:</strong> {safeTicketNumber}</p>
                <p><strong>Title:</strong> {safeTitle}</p>

                <p><strong>Description:</strong></p>
                <p>{safeDescription.Replace("\n", "<br>")}</p>
                """
        };

        message.To.Add(to);

        await _resend.EmailSendAsync(message);
    }

    private string GetFromAddress()
    {
        return _configuration["Email:FromAddress"]
            ?? throw new InvalidOperationException(
                "Email sender is not configured.");
    }
}
