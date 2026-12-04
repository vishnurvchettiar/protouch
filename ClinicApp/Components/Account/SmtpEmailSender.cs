using System.Net;
using System.Net.Mail;
using System.Threading.Tasks;
using System.Threading;
using ClinicApp.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Identity;

namespace ClinicApp.Components.Account;

internal sealed class SmtpEmailSender : IEmailSender<ApplicationUser>, IClientInvitationEmailSender
{
    private readonly IConfiguration _config;

    public SmtpEmailSender(IConfiguration config)
    {
        _config = config;
    }

    private SmtpClient BuildClient()
    {
        var host = _config["Smtp:Host"];
        var port = int.TryParse(_config["Smtp:Port"], out var p) ? p : 25;
        var user = _config["Smtp:Username"];
        var pass = _config["Smtp:Password"];
        var enableSsl = bool.TryParse(_config["Smtp:EnableSsl"], out var ssl) ? ssl : true;

        var client = new SmtpClient(host, port)
        {
            EnableSsl = enableSsl,
            Timeout = 15000
        };
        if (!string.IsNullOrEmpty(user)) client.Credentials = new NetworkCredential(user, pass);
        return client;
    }

    private static async Task SendMailWithTimeoutAsync(SmtpClient client, MailMessage message)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.SendMailAsync(message, timeout.Token);
    }

    private string GetFromAddress()
    {
        return _config["Smtp:From"] ?? "no-reply@protouchclinic.local";
    }

    public async Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink)
    {
        var from = GetFromAddress();
        var subject = "Confirm your ProTouch account";
        var body = $"Please confirm your account by clicking the following link: <a href=\"{WebUtility.HtmlEncode(confirmationLink)}\">Confirm email</a>";
        using var message = new MailMessage(from, email, subject, body) { IsBodyHtml = true };
        using var client = BuildClient();
        await SendMailWithTimeoutAsync(client, message);
    }

    public async Task SendActivationLinkAsync(string email, string activationLink)
    {
        var from = GetFromAddress();
        var subject = "Your ProTouch clinic invitation";
        var body = $"Create your ProTouch account password using this secure link: <a href=\"{WebUtility.HtmlEncode(activationLink)}\">Activate account</a>. The link expires with your clinic invitation.";
        using var message = new MailMessage(from, email, subject, body) { IsBodyHtml = true };
        using var client = BuildClient();
        await SendMailWithTimeoutAsync(client, message);
    }

    public async Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink)
    {
        var from = GetFromAddress();
        var subject = "Reset your ProTouch password";
        var body = $"Reset your ProTouch password using this secure link: <a href=\"{WebUtility.HtmlEncode(resetLink)}\">Reset password</a>. If you did not request this, you can ignore this email.";
        using var message = new MailMessage(from, email, subject, body) { IsBodyHtml = true };
        using var client = BuildClient();
        await SendMailWithTimeoutAsync(client, message);
    }

    public async Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode)
    {
        var from = GetFromAddress();
        var subject = "Your ProTouch password reset code";
        var body = $"Use the following code to reset your password: {resetCode}";
        using var message = new MailMessage(from, email, subject, body) { IsBodyHtml = false };
        using var client = BuildClient();
        await SendMailWithTimeoutAsync(client, message);
    }
}
