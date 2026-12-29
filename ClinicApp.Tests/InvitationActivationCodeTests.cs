using ClinicApp.Services;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>The code an admin passes to a new client to activate their account.</summary>
public class InvitationActivationCodeTests
{
    private static ClinicService NewService() => TestDbFactory.CreateClinicService(TestDbFactory.CreateInMemoryDb());

    private static Task<ClinicApp.Data.ClientInvitation> InviteAsync(ClinicService service) =>
        service.CreateClientInvitationAsync("Test Client", "client@example.test", "9876501234", 70, 65, 170, null);

    private static string WrongCode(string right) => right == "000000" ? "000001" : "000000";

    [Fact]
    public async Task Invitation_HasASixDigitCodeTheAdminListShows()
    {
        var service = NewService();
        var invitation = await InviteAsync(service);

        Assert.Matches(@"^\d{6}$", invitation.ActivationCode!);
        Assert.Equal(invitation.ActivationCode, Assert.Single(await service.GetPendingClientInvitationsAsync()).ActivationCode);
    }

    [Fact]
    public async Task OnlyTheRightCodeIsAccepted()
    {
        var service = NewService();
        var invitation = await InviteAsync(service);

        Assert.NotNull(service.CheckActivationCode(invitation, WrongCode(invitation.ActivationCode!)));
        Assert.NotNull(service.CheckActivationCode(invitation, null));
        Assert.Null(service.CheckActivationCode(invitation, $" {invitation.ActivationCode} "));
    }

    [Fact]
    public async Task FiveWrongCodesLockTheInvitation_AndAFreshOneWorks()
    {
        var service = NewService();
        var invitation = await InviteAsync(service);
        for (var i = 0; i < 5; i++) service.CheckActivationCode(invitation, WrongCode(invitation.ActivationCode!));

        Assert.Contains("Too many", service.CheckActivationCode(invitation, invitation.ActivationCode));

        var fresh = await InviteAsync(service);
        Assert.Null(service.CheckActivationCode(fresh, fresh.ActivationCode));
    }

    [Fact]
    public async Task InvitationWithoutACode_CannotBeActivated()
    {
        var service = NewService();
        var invitation = await InviteAsync(service);
        invitation.ActivationCode = null;

        Assert.NotNull(service.CheckActivationCode(invitation, ""));
    }
}
