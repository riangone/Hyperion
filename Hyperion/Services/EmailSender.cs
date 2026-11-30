using System.Net;
using System.Net.Mail;
using Hyperion.Options;
using Microsoft.Extensions.Options;

namespace Hyperion.Services;

public interface IEmailSender
{
    bool IsConfigured { get; }
    Task SendAsync(string toEmail, string subject, string body, CancellationToken ct = default);
}

public class SmtpEmailSender : IEmailSender
{
    private readonly IOptionsMonitor<EmailSettings> _optionsMonitor;
    private readonly ILogger<SmtpEmailSender> _logger;

    public SmtpEmailSender(IOptionsMonitor<EmailSettings> optionsMonitor, ILogger<SmtpEmailSender> logger)
    {
        _optionsMonitor = optionsMonitor;
        _logger = logger;
    }

    public bool IsConfigured => _optionsMonitor.CurrentValue.IsConfigured;

    public async Task SendAsync(string toEmail, string subject, string body, CancellationToken ct = default)
    {
        var settings = _optionsMonitor.CurrentValue;
        if (!settings.IsConfigured)
        {
            throw new InvalidOperationException("SMTP email is not configured. Please configure the 'Email' section in appsettings.Local.json.");
        }

        using var message = new MailMessage
        {
            From = new MailAddress(settings.FromAddress, settings.FromName),
            Subject = subject,
            Body = body,
            IsBodyHtml = false
        };
        message.To.Add(new MailAddress(toEmail));

        using var client = new SmtpClient(settings.SmtpHost, settings.SmtpPort)
        {
            EnableSsl = settings.EnableSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };

        if (!string.IsNullOrWhiteSpace(settings.Username))
        {
            client.UseDefaultCredentials = false;
            client.Credentials = new NetworkCredential(settings.Username, settings.Password);
        }

        _logger.LogInformation("Sending email '{Subject}' to {Recipient}", subject, toEmail);
        await client.SendMailAsync(message, ct);
    }
}
