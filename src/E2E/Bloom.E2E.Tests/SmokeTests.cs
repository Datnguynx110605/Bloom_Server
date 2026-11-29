using System.Net;

namespace Bloom.E2E.Tests;

/// <summary>The stack and the user helpers work end to end. Skipped without BLOOM_E2E_URL.</summary>
public sealed class SmokeTests
{
    [Fact]
    public async Task GatewayIsReady()
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(HttpMethod.Get, "/readyz"); // LLD 07 §6.1: JWKS loaded and routes configured
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task UnknownRouteIs404()
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(HttpMethod.Get, "/api/no-such-route"); // LLD 07 §5.1 "anything else"
        await response.ExpectGatewayErrorAsync(404, "ROUTE_NOT_FOUND");
    }

    // Review Focus 3: two staff sign-ins inside one 30 s step
    [Fact]
    public async Task AdminSignsInTwiceInARow()
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        await admin.SignInAsync();
        await admin.SignInAsync();
        var profile = await admin.Http.GetJsonAsync("/api/me/profile");
        Assert.Equal("admin", profile.GetProperty("role").GetString());
    }

    [Fact]
    public async Task GoogleCustomerSeesProfile()
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync(); // ACC-R02
        var profile = await customer.Http.GetJsonAsync("/api/me/profile");
        Assert.Equal(customer.Email, profile.GetProperty("email").GetString());
        Assert.Equal(customer.Id.ToString(), profile.GetProperty("accountId").GetString());
    }

    [Fact]
    public async Task PasswordCustomerSignsUpViaMailpitCode()
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync(); // ID-08
        var profile = await customer.Http.GetJsonAsync("/api/me/profile");
        Assert.Equal(customer.Email, profile.GetProperty("email").GetString());
    }

    [Fact]
    public async Task StaffInvitationGivesWorkingStaffOfRole()
    {
        Stack.Require();
        var staff = await Users.StaffAsync("warehouse"); // LLD 06 §6.9
        var profile = await staff.Http.GetJsonAsync("/api/me/profile");
        Assert.Equal("warehouse", profile.GetProperty("role").GetString());
        Assert.Equal(staff.Email, profile.GetProperty("email").GetString());
        await staff.SignInAsync(); // the enrolled TOTP secret works for a later sign-in
    }
}
