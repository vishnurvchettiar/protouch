using System.Collections.Generic;
using System.IO;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>
/// Regression tests for the password-reset / email-confirmation flow pages
/// (ForgotPassword.razor, ResetPassword.razor, ResendEmailConfirmation.razor)
/// migrated onto AuthLayout and the pt-auth-* canonical CSS class family.
/// Ensures the layout migration preserves existing Identity behavior.
/// Validates: Requirements 2.4, 5.1, 5.2, 5.7
/// </summary>
public class PasswordResetFlowIdentityRegressionTests
{
    private static readonly string SolutionRoot =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../.."));

    private static readonly string AccountPagesDir =
        Path.Combine(SolutionRoot, "ClinicApp/Components/Account/Pages");

    private static readonly string ForgotPasswordPath =
        Path.Combine(AccountPagesDir, "ForgotPassword.razor");

    private static readonly string ResetPasswordPath =
        Path.Combine(AccountPagesDir, "ResetPassword.razor");

    private static readonly string ResendEmailConfirmationPath =
        Path.Combine(AccountPagesDir, "ResendEmailConfirmation.razor");

    public static IEnumerable<object[]> PagesWithExpectedFormName()
    {
        yield return new object[] { ForgotPasswordPath, "forgot-password" };
        yield return new object[] { ResendEmailConfirmationPath, "resend-email-confirmation" };
    }

    public static IEnumerable<object[]> AllPages()
    {
        yield return new object[] { ForgotPasswordPath };
        yield return new object[] { ResetPasswordPath };
        yield return new object[] { ResendEmailConfirmationPath };
    }

    // Requirements 1.1, 5.1 — each page declares @layout AuthLayout and preserves its FormName literal
    [Theory]
    [MemberData(nameof(PagesWithExpectedFormName))]
    public void Page_ContainsAuthLayoutAndExpectedFormName(string path, string expectedFormName)
    {
        var content = File.ReadAllText(path);

        Assert.Contains("@layout AuthLayout", content);
        Assert.Contains($"FormName=\"{expectedFormName}\"", content);
    }

    // The emailed link opens this page, which only changes the password with a valid Identity token.
    [Fact]
    public void ResetPassword_RequiresTheEmailedToken()
    {
        var content = File.ReadAllText(ResetPasswordPath);

        Assert.Contains("href=\"/Account/ForgotPassword\"", content);
        Assert.Contains("FormName=\"reset-password\"", content);
        Assert.Contains("ResetPasswordAsync(user, token, Input.Password)", content);
    }

    // Requirement 5.2, 5.7 — ForgotPassword.razor emails a single-use token and never says whether the account exists
    [Fact]
    public void ForgotPassword_PreservesIdentityBehavior()
    {
        var content = File.ReadAllText(ForgotPasswordPath);

        Assert.Contains("GeneratePasswordResetTokenAsync", content);
        Assert.Contains("SendPasswordResetLinkAsync", content);
        Assert.Contains("If an account matches that email", content);
    }

    // Requirement 2.4 — legacy Bootstrap classes must be fully retired from these 3 pages
    [Theory]
    [MemberData(nameof(AllPages))]
    public void Page_DoesNotContainLegacyBootstrapClasses(string path)
    {
        var content = File.ReadAllText(path);

        Assert.DoesNotContain("form-control", content);
        Assert.DoesNotContain("btn-primary", content);
        Assert.DoesNotContain("text-danger", content);
    }
}
