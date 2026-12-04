namespace ClinicApp.Components.Account;

internal interface IClientInvitationEmailSender
{
    Task SendActivationLinkAsync(string email, string activationLink);
}
