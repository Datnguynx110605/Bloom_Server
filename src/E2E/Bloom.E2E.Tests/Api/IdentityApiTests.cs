using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;

namespace Bloom.E2E.Tests.Api;

/// <summary>
/// Identity routes through the gateway (LLD 06 §5, §6, §11; LLD 07 §5.1). Each test makes its own users and uses its own IP, because lockout
/// (signin:fail), code cooldowns and the <c>auth</c> rate limit (10 per minute per IP) are real. Nothing here fails the seeded admin's password.
///
/// Not reachable black-box, so not tested here:
/// - LAST_ADMIN (ID-T15): every test shares one seeded admin and others create admins, so a demotion of the "only" admin cannot be isolated, and
///   trying it on the seeded one could lock every other test out.
/// - UNSETTLED_ORDERS (ID-T13) and ORDER_SERVICE_UNAVAILABLE: need a paid, unsettled order (the order flow tests) or a stopped order service.
/// - REGISTRATION_TOKEN_INVALID for a 31-minute-old token (a tampered token is tested), CODE_INVALID for an expired code (wrong, reused and
///   6th-attempt codes are tested), staff family expiry after 12 h (ID-T07), ID-T03 (timing), ID-T01d and ID-T16 (outbox and inbox rows).
/// - EMAIL_TAKEN from the CompleteSignUp / ConfirmEmailChange / AcceptStaffInvitation races (the sequential EMAIL_TAKEN paths are tested).
/// - Validation of sign-in: a malformed email is just an unknown one (INVALID_CREDENTIALS, ID-05), so SignIn has no VALIDATION_FAILED case.
/// - INVALID_CREDENTIALS after five bad MFA codes (mfa:block) is not repeated: one bad code and one unknown challenge are tested.
/// </summary>
public sealed class IdentityApiTests
{
    private const string OtherPassword = "E2e-Changed-Passw0rd!77";
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    // ---- (b) no token and (c) wrong kind of caller, per route ----

    /// <summary>Every customer-only route of /api/me (LLD 06 §5.1 "Customer"); identity answers staff with ROLE_NOT_ALLOWED.</summary>
    private static readonly (string Method, string Path)[] CustomerOnlyRoutes =
    [
        ("POST", "/api/me/email"),
        ("POST", "/api/me/email/confirm"),
        ("POST", "/api/me/google"),
        ("DELETE", "/api/me/google"),
        ("GET", "/api/me/addresses"),
        ("PUT", "/api/me/addresses"),
        ("DELETE", "/api/me/addresses/{id}"),
        ("DELETE", "/api/me/account"),
    ];

    /// <summary>Every route of /api/me (LLD 07 §5.1: customer or staff).</summary>
    private static readonly (string Method, string Path)[] MeRoutes =
    [
        ("GET", "/api/me/profile"),
        ("POST", "/api/me/password"),
        ("POST", "/api/me/sign-out"),
        ("POST", "/api/me/sign-out-everywhere"),
        .. CustomerOnlyRoutes,
    ];

    /// <summary>Every route of /api/admin/staff and /api/admin/audit (LLD 07 §5.1: Admin only).</summary>
    private static readonly (string Method, string Path)[] AdminOnlyRoutes =
    [
        ("POST", "/api/admin/staff/invitations"),
        ("GET", "/api/admin/staff/members"),
        ("POST", "/api/admin/staff/members/{id}/role"),
        ("POST", "/api/admin/staff/members/{id}/deactivate"),
        ("POST", "/api/admin/staff/members/{id}/reactivate"),
        ("POST", "/api/admin/staff/members/{id}/reset-mfa"),
        ("GET", "/api/admin/audit/entries"),
    ];

    public static IEnumerable<object[]> MeRouteRows => MeRoutes.Select(r => new object[] { r.Method, r.Path });

    public static IEnumerable<object[]> AdminRouteRows => AdminOnlyRoutes.Select(r => new object[] { r.Method, r.Path });

    [Theory]
    [MemberData(nameof(MeRouteRows))]
    public async Task MeRoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Theory]
    [MemberData(nameof(AdminRouteRows))]
    public async Task AdminRoutesWithoutTokenAre401(string method, string path) // LLD 07 §5.1, §5.3
    {
        Stack.Require();
        using var response = await Users.Anonymous().SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(401, "TOKEN_MISSING");
    }

    [Fact]
    public async Task StaffCannotUseCustomerOnlyMeRoutes() // LLD 06 §5.1
    {
        Stack.Require();
        var support = await Users.StaffAsync("support"); // not the shared admin: a regression must never touch it
        foreach (var (method, path) in CustomerOnlyRoutes)
        {
            using var response = await support.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
            await response.ExpectErrorAsync(403, "ROLE_NOT_ALLOWED");
        }
    }

    [Theory]
    [MemberData(nameof(AdminRouteRows))]
    public async Task CustomerCannotUseAdminRoutes(string method, string path) // LLD 07 §5.1: staff only
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        using var response = await customer.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
        await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
    }

    [Fact]
    public async Task NonAdminStaffCannotUseAdminRoutes() // LLD 07 §5.1: /api/admin/staff and /api/admin/audit are Admin only
    {
        Stack.Require();
        var support = await Users.StaffAsync("support");
        foreach (var (method, path) in AdminOnlyRoutes)
        {
            using var response = await support.Http.SendAsync(new HttpMethod(method), Fill(path), BodyFor(method));
            await response.ExpectGatewayErrorAsync(403, "ROLE_NOT_ALLOWED");
        }
    }

    // ---- sign-up (ID-08, ID-01) ----

    [Fact]
    public async Task SignUpIssuesTokenAndRefreshCookie() // ID-08, LLD 06 §6.0
    {
        Stack.Require();
        var http = Users.Anonymous();
        var email = NewEmail("signup");
        var token = await VerifiedRegistrationTokenAsync(http, email);

        var completed = await http.PostJsonAsync("/api/auth/sign-up/complete", new { registrationToken = token, password = Users.Password, name = "E2E Signup" });
        http.Token = completed.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrEmpty(http.RefreshCookie), "the refresh cookie must be set");
        var profile = await http.GetJsonAsync("/api/me/profile");
        Assert.Equal(email, profile.GetProperty("email").GetString());
        Assert.Equal("customer", profile.GetProperty("type").GetString());
        Assert.Equal("E2E Signup", profile.GetProperty("name").GetString());
        Assert.True(profile.GetProperty("hasPassword").GetBoolean());
        Assert.False(profile.TryGetProperty("googleLinked", out var linked) && linked.GetBoolean());
    }

    [Fact]
    public async Task CompleteSignUpIgnoresAnEmailInTheRequest() // ID-T01c
    {
        Stack.Require();
        var http = Users.Anonymous();
        var email = NewEmail("signup");
        var token = await VerifiedRegistrationTokenAsync(http, email);

        var completed = await http.PostJsonAsync(
            "/api/auth/sign-up/complete",
            new { registrationToken = token, password = Users.Password, name = "E2E Signup", email = NewEmail("other") });
        http.Token = completed.GetProperty("accessToken").GetString();
        Assert.Equal(email, (await http.GetJsonAsync("/api/me/profile")).GetProperty("email").GetString());
    }

    [Fact]
    public async Task StartSignUpRefusesBadEmailAndExistingAccounts() // ID-01, ID-T01, LLD 06 §5.3
    {
        Stack.Require();
        var http = Users.Anonymous();
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/start", new { email = "not-an-email" })).ExpectValidationAsync("email");

        var customer = await Users.GoogleCustomerAsync();
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/start", new { email = customer.Email })).ExpectErrorAsync(409, "EMAIL_ALREADY_REGISTERED");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/start", new { email = Stack.Env("LT_ADMIN_EMAIL") })).ExpectErrorAsync(409, "EMAIL_ALREADY_REGISTERED");
    }

    [Fact]
    public async Task SecondCodeWithinTheCooldownIsRateLimited() // LLD 06 §6.5: resend cooldown 60 s
    {
        Stack.Require();
        var http = Users.Anonymous();
        var email = NewEmail("cooldown");
        await http.PostJsonAsync("/api/auth/sign-up/start", new { email });
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/start", new { email })).ExpectErrorAsync(429, "CODE_RATE_LIMITED");
    }

    [Fact]
    public async Task VerifyRejectsBadEmailAndMissingCode() // LLD 06 §6.0 step 2
    {
        Stack.Require();
        var http = Users.Anonymous();
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/verify", new { email = "not-an-email", code = "123456" })).ExpectValidationAsync("email");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/verify", new { email = NewEmail("nocode"), code = "123456" })).ExpectErrorAsync(400, "CODE_INVALID");
    }

    [Fact]
    public async Task SixthCodeAttemptIsRefusedEvenWhenCorrect() // ID-T10
    {
        Stack.Require();
        var http = Users.Anonymous();
        var email = NewEmail("attempts");
        await http.PostJsonAsync("/api/auth/sign-up/start", new { email });
        var code = (await Mailpit.WaitForAsync(email, "Your Bloom code")).ExtractCode();
        for (var attempt = 1; attempt <= 5; attempt++)
            await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/verify", new { email, code = Wrong(code) })).ExpectErrorAsync(400, "CODE_INVALID");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/verify", new { email, code })).ExpectErrorAsync(400, "CODE_INVALID");
    }

    [Fact]
    public async Task CompleteSignUpRefusesBadTokenWeakPasswordAndBlankName() // ID-T01b, LLD 06 §5.3, §6.0 step 3, EMAIL_TAKEN on reuse
    {
        Stack.Require();
        var http = Users.Anonymous();
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/complete", new { registrationToken = "tampered", password = Users.Password, name = "E2E" }))
            .ExpectErrorAsync(400, "REGISTRATION_TOKEN_INVALID");

        var token = await VerifiedRegistrationTokenAsync(http, NewEmail("complete"));
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/complete", new { registrationToken = token, password = "short", name = "E2E" })).ExpectErrorAsync(400, "PASSWORD_WEAK");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/complete", new { registrationToken = token, password = Users.Password, name = " " })).ExpectValidationAsync("name");
        await http.PostJsonAsync("/api/auth/sign-up/complete", new { registrationToken = token, password = Users.Password, name = "E2E" });
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-up/complete", new { registrationToken = token, password = Users.Password, name = "E2E" })).ExpectErrorAsync(409, "EMAIL_TAKEN");
    }

    // ---- sign-in (ID-05, ID-T02, ID-T04) ----

    [Fact]
    public async Task CustomerSignInReturnsTokenAndCookie() // LLD 06 §5.1 SignIn
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var http = new Client(Users.CustomerIp());
        var signedIn = await http.PostJsonAsync("/api/auth/sign-in", new { email = customer.Email, password = Users.Password });
        Assert.False(signedIn.TryGetProperty("mfaChallengeId", out _));
        http.Token = signedIn.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrEmpty(http.RefreshCookie));
        Assert.Equal(customer.Id.ToString(), (await http.GetJsonAsync("/api/me/profile")).GetProperty("accountId").GetString());
    }

    [Fact]
    public async Task WrongPasswordAndUnknownEmailGiveTheSameError() // ID-05
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var http = new Client(Users.CustomerIp());
        var wrong = await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = customer.Email, password = "Wrong-Passw0rd-Strong!1" })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        var unknown = await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = NewEmail("unknown"), password = Users.Password })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        Assert.Equal(wrong.GetRawText(), unknown.GetRawText());
    }

    [Fact]
    public async Task FiveWrongPasswordsBlockTheAccount() // ID-T02, LLD 06 §6.1
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var http = new Client(Users.CustomerIp());
        for (var attempt = 1; attempt <= 5; attempt++)
            await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = customer.Email, password = "Wrong-Passw0rd-Strong!1" })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = customer.Email, password = Users.Password })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
    }

    // ---- staff sign-in and MFA ----

    [Fact]
    public async Task StaffSignInReturnsAChallengeThenTokensAfterMfa() // LLD 06 §5.1 SignIn / VerifyStaffMfa, §6.1 steps 5-6
    {
        Stack.Require();
        var staff = await Users.StaffAsync("support");
        var http = new Client(Users.AnonymousIp()); // own IP: the shared staff pool IPs have a shared auth limit (10/min), which pre-sign-in calls would eat
        var first = await http.PostJsonAsync("/api/auth/sign-in", new { email = staff.Email, password = Users.Password });
        Assert.False(string.IsNullOrEmpty(first.GetProperty("mfaChallengeId").GetString()));
        Assert.False(first.TryGetProperty("accessToken", out _), "no tokens before the MFA code");

        await staff.SignInAsync(); // password + TOTP, waits out a replay of the enrolment code
        var profile = await staff.Http.GetJsonAsync("/api/me/profile");
        Assert.Equal("support", profile.GetProperty("role").GetString());
        Assert.Equal("staff", profile.GetProperty("type").GetString());
    }

    [Fact]
    public async Task WrongMfaCodeAndUnknownChallengeAreMfaInvalid() // LLD 06 §5.3 MFA_INVALID
    {
        Stack.Require();
        var staff = await Users.StaffAsync("support");
        var http = new Client(Users.AnonymousIp()); // own IP: the shared staff pool IPs have a shared auth limit (10/min), which pre-sign-in calls would eat
        var first = await http.PostJsonAsync("/api/auth/sign-in", new { email = staff.Email, password = Users.Password });
        var challenge = first.GetProperty("mfaChallengeId").GetString();
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/staff/mfa", new { mfaChallengeId = challenge, code = "000000" })).ExpectErrorAsync(401, "MFA_INVALID");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/staff/mfa", new { mfaChallengeId = Guid.NewGuid().ToString("N"), code = "000000" })).ExpectErrorAsync(401, "MFA_INVALID");
    }

    // ---- staff invitations (LLD 06 §6.9) ----

    [Fact]
    public async Task InvitationAcceptRefusesBadInputAndAcceptsOnceOnly() // LLD 06 §5.3, §6.9
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var email = NewEmail("invitee");
        await admin.Http.PostJsonAsync("/api/admin/staff/invitations", new { email, role = "warehouse" });
        var token = await InvitationTokenAsync(email);
        var secret = RandomNumberGenerator.GetString(Base32Alphabet, 32);
        var http = new Client(Users.AnonymousIp());

        await (await http.SendAsync(HttpMethod.Post, "/api/auth/staff/invitations/accept", Accept(Guid.NewGuid().ToString("N"), secret))).ExpectErrorAsync(400, "INVITATION_INVALID");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/staff/invitations/accept", Accept(token, secret, password: "short"))).ExpectErrorAsync(400, "PASSWORD_WEAK");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/staff/invitations/accept", Accept(token, secret, name: " "))).ExpectValidationAsync("name");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/staff/invitations/accept", Accept(token, "NOT-BASE32", code: "123456"))).ExpectValidationAsync("totp_secret");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/staff/invitations/accept", Accept(token, secret, code: "000000"))).ExpectErrorAsync(401, "MFA_INVALID"); // the invitation stays usable

        var accepted = await http.PostJsonAsync("/api/auth/staff/invitations/accept", Accept(token, secret));
        http.Token = accepted.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrEmpty(http.RefreshCookie));
        Assert.Equal("warehouse", (await http.GetJsonAsync("/api/me/profile")).GetProperty("role").GetString());
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/staff/invitations/accept", Accept(token, secret))).ExpectErrorAsync(400, "INVITATION_INVALID");
    }

    [Fact]
    public async Task ResetMfaRevokesSessionsAndNeedsReEnrolment() // ID-T04, LLD 06 §6.9 ResetStaffMfa / AcceptStaffInvitation re-enrol, ACC-R10
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var staff = await Users.StaffAsync("support");
        var firstToken = await InvitationTokenAsync(staff.Email);

        await admin.Http.PostJsonAsync($"/api/admin/staff/members/{staff.Id}/reset-mfa");
        await (await AuthHelpers.RevokedAsync(staff.Http)).ExpectGatewayErrorAsync(401, "TOKEN_REVOKED");
        var http = new Client(Users.AnonymousIp()); // own IP: the shared staff pool IPs have a shared auth limit (10/min), which pre-sign-in calls would eat
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = staff.Email, password = Users.Password })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");

        var link = await InvitationTokenAsync(staff.Email, firstToken);
        var secret = RandomNumberGenerator.GetString(Base32Alphabet, 32);
        // A TOTP code is accepted once per account and 30 s step (LLD 06 §6.1), and the enrolment at accept used this step: wait one step and retry.
        // A refused first code leaves the invitation usable (see InvitationAcceptRefusesBadInputAndAcceptsOnceOnly).
        Task<HttpResponseMessage> Reenrol() => http.SendAsync(
            HttpMethod.Post,
            "/api/auth/staff/invitations/accept",
            new { inviteToken = link, currentPassword = Users.Password, totpSecret = secret, totpCode = Users.TotpCode(secret, DateTimeOffset.UtcNow) });
        var response = await Reenrol();
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            await Task.Delay(TimeSpan.FromSeconds(31 - DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 30), TestContext.Current.CancellationToken);
            response = await Reenrol();
        }

        var reenrolled = await Client.JsonAsync(response);
        http.Token = reenrolled.GetProperty("accessToken").GetString();
        Assert.Equal("support", (await http.GetJsonAsync("/api/me/profile")).GetProperty("role").GetString());

        var again = staff with { TotpBase32 = secret };
        await again.SignInAsync(); // the new secret works
    }

    // ---- Google (ACC-R02) ----

    [Fact]
    public async Task GoogleSignInCreatesThenReusesTheAccount() // ACC-R02, LLD 06 §6.2
    {
        Stack.Require();
        var first = await Users.GoogleCustomerAsync();
        var second = await Users.GoogleCustomerAsync(first.Email);
        Assert.Equal(first.Id, second.Id);
        var profile = await second.Http.GetJsonAsync("/api/me/profile");
        Assert.True(profile.GetProperty("googleLinked").GetBoolean());
        Assert.False(profile.TryGetProperty("hasPassword", out var has) && has.GetBoolean());
    }

    [Fact]
    public async Task GoogleSignInLinksAnExistingCustomerByEmail() // ID-T08
    {
        Stack.Require();
        var password = await Users.PasswordCustomerAsync();
        var google = await Users.GoogleCustomerAsync(password.Email);
        Assert.Equal(password.Id, google.Id);
        var profile = await google.Http.GetJsonAsync("/api/me/profile");
        Assert.True(profile.GetProperty("googleLinked").GetBoolean());
        Assert.True(profile.GetProperty("hasPassword").GetBoolean());
    }

    [Fact]
    public async Task GoogleSignInForStaffEmailIsNotAllowed() // ID-T09
    {
        Stack.Require();
        var idToken = await Fakes.GoogleIdTokenAsync(Stack.Env("LT_ADMIN_EMAIL"), "Not Staff");
        await (await Users.Anonymous().SendAsync(HttpMethod.Post, "/api/auth/google", new { idToken })).ExpectErrorAsync(400, "GOOGLE_NOT_ALLOWED");
    }

    [Fact]
    public async Task GoogleSignInRefusesAnInvalidTokenAndAnotherLinkedIdentity() // LLD 06 §5.3 INVALID_CREDENTIALS, §6.2 EMAIL_TAKEN
    {
        Stack.Require();
        var http = Users.Anonymous();
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/google", new { idToken = "not-a-google-token" })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");

        // A customer who linked a different Google identity never has it replaced by one that merely shares the email.
        var customer = await Users.PasswordCustomerAsync();
        var otherIdentity = await Fakes.GoogleIdTokenAsync(NewEmail("elsewhere"), "Elsewhere");
        await customer.Http.PostJsonAsync("/api/me/google", new { idToken = otherIdentity });
        var sameEmail = await Fakes.GoogleIdTokenAsync(customer.Email, "Same Email");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/google", new { idToken = sameEmail })).ExpectErrorAsync(409, "EMAIL_TAKEN");
    }

    // ---- password reset (ID-T11, LLD 06 §6.5) ----

    [Fact]
    public async Task PasswordResetChangesThePasswordAndEndsSessions() // LLD 06 §6.5 "Successful ResetPassword -> new hash, revoke_all"
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var http = new Client(Users.CustomerIp());
        await http.PostJsonAsync("/api/auth/password-reset/request", new { email = customer.Email });
        var code = await ResetCodeAsync(customer.Email);
        await http.PostJsonAsync("/api/auth/password-reset/confirm", new { email = customer.Email, code, newPassword = OtherPassword });

        await (await AuthHelpers.RevokedAsync(customer.Http)).ExpectGatewayErrorAsync(401, "TOKEN_REVOKED");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = customer.Email, password = Users.Password })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        await http.PostJsonAsync("/api/auth/sign-in", new { email = customer.Email, password = OtherPassword });
    }

    [Fact]
    public async Task PasswordResetForUnknownEmailLooksTheSame() // ID-T11, ID-05
    {
        Stack.Require();
        var http = Users.Anonymous();
        var answer = await http.PostJsonAsync("/api/auth/password-reset/request", new { email = NewEmail("ghost") });
        Assert.Equal(JsonValueKind.Object, answer.ValueKind);
        Assert.Empty(answer.EnumerateObject()); // the same empty success a real account gets
    }

    [Fact]
    public async Task PasswordResetRefusesBadInput() // LLD 06 §5.3
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var http = new Client(Users.CustomerIp());
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/password-reset/request", new { email = "not-an-email" })).ExpectValidationAsync("email");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/password-reset/confirm", new { email = "not-an-email", code = "123456", newPassword = OtherPassword })).ExpectValidationAsync("email");

        await http.PostJsonAsync("/api/auth/password-reset/request", new { email = customer.Email });
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/password-reset/request", new { email = customer.Email })).ExpectErrorAsync(429, "CODE_RATE_LIMITED");
        var code = await ResetCodeAsync(customer.Email);
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/password-reset/confirm", new { email = customer.Email, code, newPassword = "short" })).ExpectErrorAsync(400, "PASSWORD_WEAK");
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/password-reset/confirm", new { email = customer.Email, code = Wrong(code), newPassword = OtherPassword })).ExpectErrorAsync(400, "CODE_INVALID");
    }

    // ---- refresh (ID-T05, ID-T06, G-09) ----

    [Fact]
    public async Task RefreshRotatesTheCookieAndIssuesAToken() // ID-T05, LLD 06 §6.3
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var old = customer.Http.RefreshCookie;
        using var response = await customer.Http.SendAsync(HttpMethod.Post, "/auth/refresh");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore ?? false, "the refresh answer must not be cached");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.False(string.IsNullOrEmpty(body.GetProperty("accessToken").GetString()));
        Assert.False(string.IsNullOrEmpty(customer.Http.RefreshCookie));
        Assert.NotEqual(old, customer.Http.RefreshCookie);
    }

    [Fact]
    public async Task ReusingARotatedRefreshTokenRevokesEverything() // ID-T06, ID-03
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var first = customer.Http.RefreshCookie;
        await customer.Http.PostJsonAsync("/auth/refresh");
        var second = customer.Http.RefreshCookie;

        customer.Http.RefreshCookie = first; // the stolen, already rotated token
        await (await customer.Http.SendAsync(HttpMethod.Post, "/auth/refresh")).ExpectErrorAsync(401, "REFRESH_INVALID");
        customer.Http.RefreshCookie = second; // the family is dead now
        await (await customer.Http.SendAsync(HttpMethod.Post, "/auth/refresh")).ExpectErrorAsync(401, "REFRESH_INVALID");
        await (await AuthHelpers.RevokedAsync(customer.Http)).ExpectGatewayErrorAsync(401, "TOKEN_REVOKED");
    }

    [Fact]
    public async Task RefreshNeedsTheCookieAndAnAllowedOrigin() // LLD 07 §5.1, §6.4, G-09
    {
        Stack.Require();
        await (await Users.Anonymous().SendAsync(HttpMethod.Post, "/auth/refresh")).ExpectErrorAsync(401, "REFRESH_INVALID");
        await (await new Client(Users.CustomerIp()) { RefreshCookie = "made-up" }.SendAsync(HttpMethod.Post, "/auth/refresh")).ExpectErrorAsync(401, "REFRESH_INVALID");

        var customer = await Users.PasswordCustomerAsync();
        await (await customer.Http.SendAsync(HttpMethod.Post, "/auth/refresh", headers: new Dictionary<string, string> { ["Origin"] = "http://evil.example" }))
            .ExpectGatewayErrorAsync(403, "ORIGIN_NOT_ALLOWED");
        await customer.Http.PostJsonAsync("/auth/refresh"); // the refused request did not spend the cookie
    }

    // ---- /api/me: profile, sign-out ----

    [Fact]
    public async Task ProfileHasTheDocumentedShape() // LLD 06 §5.1 GetMe
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var profile = await customer.Http.GetJsonAsync("/api/me/profile");
        Assert.Equal(customer.Id.ToString(), profile.GetProperty("accountId").GetString());
        Assert.Equal("customer", profile.GetProperty("type").GetString());
        Assert.Equal(customer.Email, profile.GetProperty("email").GetString());
        Assert.Equal("E2E Password Customer", profile.GetProperty("name").GetString());
        Assert.True(profile.GetProperty("hasPassword").GetBoolean());
        Assert.False(profile.TryGetProperty("role", out _)); // staff only
    }

    [Fact]
    public async Task SignOutRevokesTheFamilyAndNeedsAValidSession() // LLD 06 §6.4 SignOut
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var cookie = customer.Http.RefreshCookie;
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/sign-out", new { sid = "not-a-guid" })).ExpectErrorAsync(404, "NOT_FOUND");

        await customer.Http.PostJsonAsync("/api/me/sign-out", new { sid = AuthHelpers.Claim(customer.Http.Token!, "sid") });
        Assert.Null(customer.Http.RefreshCookie); // the cookie is cleared
        customer.Http.RefreshCookie = cookie;
        await (await customer.Http.SendAsync(HttpMethod.Post, "/auth/refresh")).ExpectErrorAsync(401, "REFRESH_INVALID");
    }

    [Fact]
    public async Task SignOutEverywhereRevokesEveryRefreshToken() // LLD 06 §6.4
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var other = new Client(Users.CustomerIp());
        await other.PostJsonAsync("/api/auth/sign-in", new { email = customer.Email, password = Users.Password }); // a second session
        await customer.Http.PostJsonAsync("/api/me/sign-out-everywhere");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/auth/refresh")).ExpectErrorAsync(401, "REFRESH_INVALID");
        await (await other.SendAsync(HttpMethod.Post, "/auth/refresh")).ExpectErrorAsync(401, "REFRESH_INVALID");
    }

    // ---- /api/me: email, password, re-authentication (ID-06, ID-T12) ----

    [Fact]
    public async Task ChangeEmailSwitchesTheAddressAfterTheCode() // LLD 06 §5.1 ChangeEmail / ConfirmEmailChange, §6.5
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var newEmail = NewEmail("moved");
        await customer.Http.PostJsonAsync("/api/me/email", new { newEmail });
        var code = (await Mailpit.WaitForAsync(newEmail, "Your Bloom code")).ExtractCode();
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/email/confirm", new { code = Wrong(code) })).ExpectErrorAsync(400, "CODE_INVALID");
        await customer.Http.PostJsonAsync("/api/me/email/confirm", new { code });

        Assert.Equal(newEmail, (await customer.Http.GetJsonAsync("/api/me/profile")).GetProperty("email").GetString());
        await new Client(Users.CustomerIp()).PostJsonAsync("/api/auth/sign-in", new { email = newEmail, password = Users.Password });
    }

    [Fact]
    public async Task ChangeEmailRefusesBadAndTakenAddresses() // LLD 06 §5.3 VALIDATION_FAILED, EMAIL_TAKEN (ID-01)
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var taken = await Users.GoogleCustomerAsync();
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/email", new { newEmail = "not-an-email" })).ExpectValidationAsync("new_email");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/email", new { newEmail = taken.Email })).ExpectErrorAsync(409, "EMAIL_TAKEN");
    }

    [Fact]
    public async Task ChangePasswordNeedsTheCurrentPasswordAndEndsSessions() // LLD 06 §5.3 INVALID_CREDENTIALS, PASSWORD_WEAK; §6.4
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/password", new { currentPassword = "Wrong-Passw0rd-Strong!1", newPassword = OtherPassword })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/password", new { currentPassword = Users.Password, newPassword = "short" })).ExpectErrorAsync(400, "PASSWORD_WEAK");

        await customer.Http.PostJsonAsync("/api/me/password", new { currentPassword = Users.Password, newPassword = OtherPassword });
        await (await AuthHelpers.RevokedAsync(customer.Http)).ExpectGatewayErrorAsync(401, "TOKEN_REVOKED");
        var http = new Client(Users.CustomerIp());
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = customer.Email, password = Users.Password })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        await http.PostJsonAsync("/api/auth/sign-in", new { email = customer.Email, password = OtherPassword });
    }

    // ID-06, ID-T12: auth_time older than 5 minutes. The family's auth_time is moved back in identity's database, then a refresh
    // gives an access token that carries it (LLD 06 §6.3: "issue access token with the family's auth_time").
    [Fact]
    public async Task ProtectedActionsNeedAFreshSignIn()
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        await Db.BackdateAsync(
            "bloom_identity", "UPDATE refresh_tokens SET auth_time = now() - interval '10 minutes' WHERE family_id = $1", Guid.Parse(AuthHelpers.Claim(customer.Http.Token!, "sid")));
        var refreshed = await customer.Http.PostJsonAsync("/auth/refresh");
        customer.Http.Token = refreshed.GetProperty("accessToken").GetString();

        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/email", new { newEmail = NewEmail("stale") })).ExpectErrorAsync(400, "REAUTH_REQUIRED");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/email/confirm", new { code = "123456" })).ExpectErrorAsync(400, "REAUTH_REQUIRED");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/password", new { currentPassword = Users.Password, newPassword = OtherPassword })).ExpectErrorAsync(400, "REAUTH_REQUIRED");
        await (await customer.Http.SendAsync(HttpMethod.Delete, "/api/me/google")).ExpectErrorAsync(400, "REAUTH_REQUIRED");
        await (await customer.Http.SendAsync(HttpMethod.Delete, "/api/me/account")).ExpectErrorAsync(400, "REAUTH_REQUIRED");
    }

    // ---- /api/me: Google link and unlink ----

    [Fact]
    public async Task LinkAndUnlinkGoogle() // LLD 06 §5.1 LinkGoogle / UnlinkGoogle
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        var idToken = await Fakes.GoogleIdTokenAsync(NewEmail("linked"), "Linked");
        await customer.Http.PostJsonAsync("/api/me/google", new { idToken });
        Assert.True((await customer.Http.GetJsonAsync("/api/me/profile")).GetProperty("googleLinked").GetBoolean());

        await customer.Http.DeleteAsync("/api/me/google");
        var profile = await customer.Http.GetJsonAsync("/api/me/profile");
        Assert.False(profile.TryGetProperty("googleLinked", out var linked) && linked.GetBoolean());
    }

    [Fact]
    public async Task UnlinkWithoutAPasswordIsRefused() // LLD 06 §5.3 PASSWORD_REQUIRED
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        await (await customer.Http.SendAsync(HttpMethod.Delete, "/api/me/google")).ExpectErrorAsync(400, "PASSWORD_REQUIRED");
    }

    [Fact]
    public async Task LinkRefusesAnInvalidTokenAndAnIdentityOfAnotherAccount() // LLD 06 §5.3 INVALID_CREDENTIALS, GOOGLE_ALREADY_LINKED
    {
        Stack.Require();
        var owner = await Users.GoogleCustomerAsync();
        var customer = await Users.PasswordCustomerAsync();
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/google", new { idToken = "not-a-google-token" })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        var idToken = await Fakes.GoogleIdTokenAsync(owner.Email, "Owner");
        await (await customer.Http.SendAsync(HttpMethod.Post, "/api/me/google", new { idToken })).ExpectErrorAsync(409, "GOOGLE_ALREADY_LINKED");
    }

    // ---- /api/me: addresses ----

    [Fact]
    public async Task AddressLifecycle() // LLD 06 §5.1 ListAddresses / UpsertAddress / DeleteAddress, 00-reliability §9 (versions)
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        Assert.Equal(0, (await customer.Http.GetJsonAsync("/api/me/addresses")).TryGetProperty("addresses", out var none) ? none.GetArrayLength() : 0);

        var created = await customer.Http.PutJsonAsync("/api/me/addresses", Address());
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("San Francisco", created.GetProperty("city").GetString());
        var listed = (await customer.Http.GetJsonAsync("/api/me/addresses")).GetProperty("addresses");
        Assert.Equal(id, Assert.Single(listed.EnumerateArray()).GetProperty("id").GetString());

        var version = long.Parse(created.GetProperty("version").ToString());
        var updated = await customer.Http.PutJsonAsync("/api/me/addresses", Address(new() { ["id"] = id, ["version"] = version, ["city"] = "Oakland" }));
        Assert.Equal("Oakland", updated.GetProperty("city").GetString());
        Assert.True(long.Parse(updated.GetProperty("version").ToString()) > version);

        await (await customer.Http.SendAsync(HttpMethod.Put, "/api/me/addresses", Address(new() { ["id"] = id, ["version"] = version }))).ExpectErrorAsync(409, "CONCURRENCY_CONFLICT");
        await (await customer.Http.SendAsync(HttpMethod.Put, "/api/me/addresses", Address(new() { ["id"] = Guid.NewGuid().ToString(), ["version"] = 1 }))).ExpectErrorAsync(404, "NOT_FOUND");

        await customer.Http.DeleteAsync($"/api/me/addresses/{id}");
        await (await customer.Http.SendAsync(HttpMethod.Delete, $"/api/me/addresses/{id}")).ExpectErrorAsync(404, "NOT_FOUND");
        var after = await customer.Http.GetJsonAsync("/api/me/addresses");
        Assert.Equal(0, after.TryGetProperty("addresses", out var rest) ? rest.GetArrayLength() : 0);
    }

    [Theory] // LLD 06 §5.3 VALIDATION_FAILED: "address field"
    [InlineData("recipient", "")]
    [InlineData("line1", "")]
    [InlineData("city", "")]
    [InlineData("state", "XX")]
    [InlineData("zip", "1234")]
    [InlineData("phone", "555-0100")]
    public async Task AddressRefusesABadField(string field, string value)
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        await (await customer.Http.SendAsync(HttpMethod.Put, "/api/me/addresses", Address(new() { [field] = value }))).ExpectValidationAsync(field);
    }

    [Fact]
    public async Task EleventhAddressIsRefused() // LLD 06 §5.3 ADDRESS_LIMIT_REACHED
    {
        Stack.Require();
        var customer = await Users.GoogleCustomerAsync();
        for (var n = 1; n <= 10; n++) await customer.Http.PutJsonAsync("/api/me/addresses", Address());
        await (await customer.Http.SendAsync(HttpMethod.Put, "/api/me/addresses", Address())).ExpectErrorAsync(400, "ADDRESS_LIMIT_REACHED");
    }

    // ---- /api/me/account (ID-T14) ----

    [Fact]
    public async Task DeleteAccountFreesTheEmailAndEndsTheSession() // ID-T14, ACC-R06, LLD 06 §6.8
    {
        Stack.Require();
        var customer = await Users.PasswordCustomerAsync();
        await customer.Http.DeleteAsync("/api/me/account");

        await (await AuthHelpers.RevokedAsync(customer.Http)).ExpectGatewayErrorAsync(401, "TOKEN_REVOKED");
        var http = new Client(Users.CustomerIp());
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = customer.Email, password = Users.Password })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        var again = await Users.GoogleCustomerAsync(customer.Email); // the email is free: a new account, not the deleted one
        Assert.NotEqual(customer.Id, again.Id);
    }

    // ---- /api/admin/staff ----

    [Fact]
    public async Task InviteStaffSendsAnInvitationAndListsTheMember() // LLD 06 §5.1 InviteStaff / ListStaff
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var staff = await Users.StaffAsync("catalog_manager");
        var members = (await admin.Http.GetJsonAsync("/api/admin/staff/members")).GetProperty("staff").EnumerateArray().ToList();
        var member = Assert.Single(members, m => m.GetProperty("email").GetString() == staff.Email);
        Assert.Equal(staff.Id.ToString(), member.GetProperty("accountId").GetString());
        Assert.Equal("catalog_manager", member.GetProperty("role").GetString());
        Assert.Equal("active", member.GetProperty("status").GetString());
        Assert.True(member.GetProperty("mfaEnrolled").GetBoolean());
        Assert.Contains(members, m => m.GetProperty("email").GetString() == Stack.Env("LT_ADMIN_EMAIL").ToLowerInvariant());
    }

    [Fact]
    public async Task InviteStaffRefusesBadInputAndExistingAccounts() // LLD 06 §5.3 VALIDATION_FAILED, EMAIL_TAKEN (ID-01)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        await (await admin.Http.SendAsync(HttpMethod.Post, "/api/admin/staff/invitations", new { email = "not-an-email", role = "support" })).ExpectValidationAsync("email");
        await (await admin.Http.SendAsync(HttpMethod.Post, "/api/admin/staff/invitations", new { email = NewEmail("boss"), role = "boss" })).ExpectValidationAsync("role");
        var customer = await Users.GoogleCustomerAsync();
        await (await admin.Http.SendAsync(HttpMethod.Post, "/api/admin/staff/invitations", new { email = customer.Email, role = "support" })).ExpectErrorAsync(409, "EMAIL_TAKEN");
        await (await admin.Http.SendAsync(HttpMethod.Post, "/api/admin/staff/invitations", new { email = Stack.Env("LT_ADMIN_EMAIL"), role = "support" })).ExpectErrorAsync(409, "EMAIL_TAKEN");
    }

    [Fact]
    public async Task ChangeRoleRevokesTheOldTokenAndGivesTheNewRole() // ACC-R08, LLD 06 §6.9 ChangeStaffRole
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var staff = await Users.StaffAsync("support");
        await admin.Http.PostJsonAsync($"/api/admin/staff/members/{staff.Id}/role", new { role = "warehouse" });

        await (await AuthHelpers.RevokedAsync(staff.Http)).ExpectGatewayErrorAsync(401, "TOKEN_REVOKED");
        await staff.SignInAsync();
        Assert.Equal("warehouse", (await staff.Http.GetJsonAsync("/api/me/profile")).GetProperty("role").GetString());
    }

    [Fact]
    public async Task ChangeRoleRefusesBadRoleAndUnknownIds() // LLD 06 §5.3 VALIDATION_FAILED, NOT_FOUND ("a customer id given to a staff action")
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var staff = await Users.StaffAsync("support");
        var customer = await Users.GoogleCustomerAsync();
        await (await admin.Http.SendAsync(HttpMethod.Post, $"/api/admin/staff/members/{staff.Id}/role", new { role = "boss" })).ExpectValidationAsync("role");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"/api/admin/staff/members/{Guid.NewGuid()}/role", new { role = "support" })).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"/api/admin/staff/members/{customer.Id}/role", new { role = "support" })).ExpectErrorAsync(404, "NOT_FOUND");
    }

    [Fact]
    public async Task DeactivateBlocksSignInAndReactivateRestoresIt() // ACC-R10, LLD 06 §5.1 ("no-op" on repeat), §6.1 step 4, §6.9
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var staff = await Users.StaffAsync("support");
        await admin.Http.PostJsonAsync($"/api/admin/staff/members/{staff.Id}/deactivate");
        await admin.Http.PostJsonAsync($"/api/admin/staff/members/{staff.Id}/deactivate"); // a no-op, still a success

        await (await AuthHelpers.RevokedAsync(staff.Http)).ExpectGatewayErrorAsync(401, "TOKEN_REVOKED");
        var http = new Client(Users.AnonymousIp()); // own IP: the shared staff pool IPs have a shared auth limit (10/min), which pre-sign-in calls would eat
        await (await http.SendAsync(HttpMethod.Post, "/api/auth/sign-in", new { email = staff.Email, password = Users.Password })).ExpectErrorAsync(401, "INVALID_CREDENTIALS");
        var listed = (await admin.Http.GetJsonAsync("/api/admin/staff/members")).GetProperty("staff").EnumerateArray().Single(m => m.GetProperty("email").GetString() == staff.Email);
        Assert.Equal("deactivated", listed.GetProperty("status").GetString());

        await admin.Http.PostJsonAsync($"/api/admin/staff/members/{staff.Id}/reactivate");
        await admin.Http.PostJsonAsync($"/api/admin/staff/members/{staff.Id}/reactivate"); // a no-op
        await staff.SignInAsync();
        Assert.Equal("support", (await staff.Http.GetJsonAsync("/api/me/profile")).GetProperty("role").GetString());
    }

    [Theory] // LLD 06 §5.3 NOT_FOUND: unknown staff id, or a customer id given to a staff action
    [InlineData("deactivate")]
    [InlineData("reactivate")]
    [InlineData("reset-mfa")]
    public async Task StaffActionOnUnknownIdIsNotFound(string action)
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var customer = await Users.GoogleCustomerAsync();
        await (await admin.Http.SendAsync(HttpMethod.Post, $"/api/admin/staff/members/{Guid.NewGuid()}/{action}")).ExpectErrorAsync(404, "NOT_FOUND");
        await (await admin.Http.SendAsync(HttpMethod.Post, $"/api/admin/staff/members/{customer.Id}/{action}")).ExpectErrorAsync(404, "NOT_FOUND");
    }

    // ---- /api/admin/audit/entries ----

    [Fact]
    public async Task AuditLogRecordsStaffActionsAndFiltersThem() // LLD 06 §6.9 ("written directly to audit_log"), §5.1 QueryAuditLog
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        var email = NewEmail("audited");
        await admin.Http.PostJsonAsync("/api/admin/staff/invitations", new { email, role = "support" });

        var found = await admin.Http.GetJsonAsync($"/api/admin/audit/entries?action=identity.staff-invited&targetId={Uri.EscapeDataString(email)}");
        var entry = Assert.Single(found.GetProperty("entries").EnumerateArray());
        Assert.Equal(admin.Id.ToString(), entry.GetProperty("actorId").GetString());
        Assert.Equal("admin", entry.GetProperty("actorRole").GetString());
        Assert.Equal("identity.staff-invited", entry.GetProperty("action").GetString());
        Assert.Contains("support", entry.GetProperty("detailsJson").GetString());
    }

    [Fact]
    public async Task AuditLogPagesWithAToken() // LLD 06 §6.10 keyset pagination
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        await admin.Http.PostJsonAsync("/api/admin/staff/invitations", new { email = NewEmail("paged"), role = "support" });
        await admin.Http.PostJsonAsync("/api/admin/staff/invitations", new { email = NewEmail("paged"), role = "support" });

        var first = await admin.Http.GetJsonAsync("/api/admin/audit/entries?action=identity.staff-invited&pageSize=1");
        var token = first.GetProperty("nextPageToken").GetString();
        Assert.False(string.IsNullOrEmpty(token));
        var second = await admin.Http.GetJsonAsync($"/api/admin/audit/entries?action=identity.staff-invited&pageSize=1&pageToken={Uri.EscapeDataString(token!)}");
        Assert.NotEqual(
            Assert.Single(first.GetProperty("entries").EnumerateArray()).GetProperty("id").GetString(),
            Assert.Single(second.GetProperty("entries").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task AuditLogRefusesBadPageSizeAndToken() // LLD 06 §5.3 VALIDATION_FAILED
    {
        Stack.Require();
        var admin = await Users.AdminAsync();
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/audit/entries?pageSize=201")).ExpectValidationAsync("page_size");
        await (await admin.Http.SendAsync(HttpMethod.Get, "/api/admin/audit/entries?pageToken=garbage")).ExpectValidationAsync("page_token");
    }

    // ---- helpers ----

    private static string NewEmail(string prefix) => $"{prefix}-{Users.UniqueSuffix()}@e2e.bloom.test";

    /// <summary>A code that is not <paramref name="code"/>.</summary>
    private static string Wrong(string code) => ((int.Parse(code) + 1) % 1_000_000).ToString("D6");

    private static string Fill(string path) => path.Replace("{id}", Guid.NewGuid().ToString());

    /// <summary>POST and PUT routes with <c>body: "*"</c> get an empty object; the gateway answers before the body is read in the 401/403 tests.</summary>
    private static object? BodyFor(string method) => method is "POST" or "PUT" ? new { } : null;

    private static async Task<string> VerifiedRegistrationTokenAsync(Client http, string email)
    {
        await http.PostJsonAsync("/api/auth/sign-up/start", new { email });
        var code = (await Mailpit.WaitForAsync(email, "Your Bloom code")).ExtractCode();
        var verified = await http.PostJsonAsync("/api/auth/sign-up/verify", new { email, code });
        return verified.GetProperty("registrationToken").GetString()!;
    }

    /// <summary>The reset-password code: the signup email to the same address has the same subject, so wait for the one whose text says reset.</summary>
    private static async Task<string> ResetCodeAsync(string email) =>
        (await Poll.UntilAsync(
            () => Mailpit.WaitForAsync(email, "Your Bloom code"),
            m => m.Text.Contains("reset your Bloom password", StringComparison.Ordinal),
            "the reset-password email")).ExtractCode();

    /// <summary>The token of the newest invitation email to <paramref name="email"/>, waiting until it is not <paramref name="notThisToken"/> (a reset-MFA link follows the first invitation).</summary>
    private static async Task<string> InvitationTokenAsync(string email, string? notThisToken = null)
    {
        static string TokenOf(MailpitMessage m) => HttpUtility.ParseQueryString(m.ExtractLink("/staff/invitation").Query)["token"]!;
        var message = await Poll.UntilAsync(() => Mailpit.WaitForAsync(email, "invited"), m => TokenOf(m) != notThisToken, "a new invitation email");
        return TokenOf(message);
    }

    private static object Accept(string inviteToken, string totpSecret, string name = "E2E Invitee", string password = Users.Password, string? code = null) =>
        new { inviteToken, name, password, totpSecret, totpCode = code ?? Users.TotpCode(totpSecret, DateTimeOffset.UtcNow) };

    private static Dictionary<string, object> Address(Dictionary<string, object>? overrides = null)
    {
        var address = new Dictionary<string, object>
        {
            ["label"] = "Home",
            ["recipient"] = "E2E Person",
            ["line1"] = "1 Market St",
            ["line2"] = "",
            ["city"] = "San Francisco",
            ["state"] = "CA",
            ["zip"] = "94105",
            ["phone"] = "+14155550100",
            ["isDefault"] = false,
        };
        foreach (var (key, value) in overrides ?? []) address[key] = value;
        return address;
    }
}
