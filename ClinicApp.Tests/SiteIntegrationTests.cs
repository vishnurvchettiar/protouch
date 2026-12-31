using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>Runs the whole app on a throwaway SQLite database with the development demo accounts.</summary>
public sealed class SiteFactory : WebApplicationFactory<Program>
{
    private readonly string _folder = Directory.CreateTempSubdirectory("protouch-tests").FullName;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:DefaultConnection", $"Data Source={Path.Combine(_folder, "app.db")};Pooling=False");
    }

    public HttpClient NewVisitor(string address)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Add("CF-Connecting-IP", address);
        return client;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }
}

public class SiteIntegrationTests(SiteFactory site) : IClassFixture<SiteFactory>
{
    private static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string email, string password)
    {
        var page = await client.GetStringAsync("/Account/Login");
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        return await client.PostAsync("/Account/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = token,
            ["Input.Email"] = email,
            ["Input.Password"] = password
        }));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/services")]
    [InlineData("/services/weight-loss")]
    [InlineData("/book")]
    [InlineData("/Account/Login")]
    [InlineData("/health")]
    [InlineData("/health/ready")]
    [InlineData("/_framework/blazor.web.js")]
    public async Task PublicAddress_Works(string address)
    {
        var response = await site.NewVisitor("10.0.0.1").GetAsync(address);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
    }

    [Theory]
    [InlineData("/admin-dashboard")]
    [InlineData("/client-dashboard")]
    [InlineData("/uploads/meals/someone_photo.jpg")]
    [InlineData("/admin-notifications")]
    public async Task PrivateAddress_SendsStrangersToSignIn(string address)
    {
        var response = await site.NewVisitor("10.0.0.2").GetAsync(address);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Account/Login", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Client_CanSignInButNotOpenTheAdminPanel()
    {
        var client = site.NewVisitor("10.0.0.3");
        var signIn = await SignInAsync(client, "sarah@gmail.com", "ClientPass123!");
        Assert.Contains("client-dashboard", signIn.Headers.Location!.ToString());
        var cookie = signIn.Headers.GetValues("Set-Cookie").First(value => value.Contains("Identity.Application"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/client-dashboard")).StatusCode);
        var admin = await client.GetAsync("/admin-dashboard");
        Assert.Contains("AccessDenied", admin.Headers.Location!.ToString());
    }

    [Fact]
    public async Task WrongPassword_IsRefused()
    {
        var response = await SignInAsync(site.NewVisitor("10.0.0.4"), "david@gmail.com", "not-the-password");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Invalid email or password", await response.Content.ReadAsStringAsync());
    }

    private static string TokenIn(string page) =>
        Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;

    private static Task<HttpResponseMessage> LogoutAsync(HttpClient client, string token) =>
        client.PostAsync("/Account/Logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token,
            ["ReturnUrl"] = "client-dashboard"
        }));

    [Fact]
    public async Task Logout_SignsOut_AndPressingItAgainOnTheOldPageIsNotAnError()
    {
        var client = site.NewVisitor("10.0.0.8");
        await SignInAsync(client, "emma@gmail.com", "ClientPass123!");
        var token = TokenIn(await client.GetStringAsync("/client-dashboard"));

        var first = await LogoutAsync(client, token);
        Assert.Equal("/client-dashboard", first.Headers.Location!.ToString());
        var afterwards = await client.GetAsync("/client-dashboard");
        Assert.Contains("/Account/Login", afterwards.Headers.Location!.ToString());

        var again = await LogoutAsync(client, token);
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal("/Account/Login", again.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Logout_FromAPageOfAnotherAccount_KeepsTheCurrentOneSignedIn()
    {
        var client = site.NewVisitor("10.0.0.9");
        await SignInAsync(client, "david@gmail.com", "ClientPass123!");
        var oldToken = TokenIn(await client.GetStringAsync("/client-dashboard"));
        await SignInAsync(client, "admin@clinic.com", "AdminPass123!");

        var response = await LogoutAsync(client, oldToken);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/admin-dashboard", response.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/admin-dashboard")).StatusCode);
    }

    [Fact]
    public async Task Webhook_NeedsTheSecret()
    {
        var response = await site.NewVisitor("10.0.0.5").PostAsync("/webhooks/msg91/guess", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task RepeatedSignInAttempts_AreLimitedPerVisitor()
    {
        var attacker = site.NewVisitor("10.0.0.6");
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 25; i++)
            statuses.Add((await attacker.PostAsync("/Account/Login", new FormUrlEncodedContent([]))).StatusCode);

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, statuses[0]);
        Assert.Equal(HttpStatusCode.OK, (await site.NewVisitor("10.0.0.7").GetAsync("/Account/Login")).StatusCode);
    }
}
