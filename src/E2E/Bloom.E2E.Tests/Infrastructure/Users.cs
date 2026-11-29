using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Web;

namespace Bloom.E2E.Tests;

public sealed record Customer(Client Http, Guid Id, string Email);

public sealed record Staff(Client Http, Guid Id, string Email, string Role, string TotpBase32)
{
    /// <summary>
    /// Signs in again with password and TOTP code and puts the new access token in <see cref="Http"/>. Two staff sign-ins inside one 30 s step
    /// can be refused as a TOTP replay: then it waits for the next step and retries once (as <c>adminToken()</c> in deploy/loadtest/k6/lib/auth.js).
    /// Staff clients made by <see cref="Users"/> wait out 429 (<see cref="Client.WaitOutRateLimit"/>), so does this sign-in.
    /// </summary>
    public async Task SignInAsync()
    {
        var admin = Email == Stack.Env("LT_ADMIN_EMAIL");
        Http.Token = await Users.SignInStaffAsync(Http, Email, admin ? Stack.Env("LT_ADMIN_PASSWORD") : Users.Password, TotpBase32);
    }
}

/// <summary>Creates users through the real sign-in flows (never by inserting rows), each with its own IP in the ranges of deploy/loadtest/k6/lib/ip.js.</summary>
public static class Users
{
    /// <summary>The password of every customer and invited staff member created here (12 to 128 characters, not on the common list: LLD 06 PASSWORD_WEAK).</summary>
    public const string Password = "E2e-Passw0rd-Strong!42";

    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const string AdminIp = "100.127.255.1";

    private static readonly SemaphoreSlim AdminGate = new(1, 1);
    private static Staff? _admin;
    private static DateTimeOffset _adminSignedInAt;
    private static int _customerIp = Random.Shared.Next(1, 30000);
    private static int _anonymousIp = Random.Shared.Next(1, 30000);
    private static int _staffIp = Random.Shared.Next(0, 253);

    public static string CustomerIp() => Dotted("100.64", Interlocked.Increment(ref _customerIp));

    public static string AnonymousIp() => Dotted("100.96", Interlocked.Increment(ref _anonymousIp));

    /// <summary>Staff addresses are 100.127.255.2 to .254; .1 is the shared admin.</summary>
    public static string StaffIp() => $"100.127.255.{2 + Math.Abs(Interlocked.Increment(ref _staffIp) % 253)}";

    /// <summary>A client with no token, for public routes and 401 checks.</summary>
    public static Client Anonymous() => new(AnonymousIp());

    public static string UniqueSuffix() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>A customer signed in with a fake Google ID token (ACC-R02): the first sign-in creates the account.</summary>
    public static async Task<Customer> GoogleCustomerAsync(string? email = null)
    {
        email ??= $"google-{UniqueSuffix()}@e2e.bloom.test";
        var idToken = await Fakes.GoogleIdTokenAsync(email, "E2E Google " + email[..email.IndexOf('@')]);
        var http = new Client(CustomerIp());
        var signedIn = await http.PostJsonAsync("/api/auth/google", new { idToken });
        http.Token = signedIn.GetProperty("accessToken").GetString();
        return new Customer(http, AccountId(http.Token!), email);
    }

    /// <summary>A customer who signed up with email and password: sign-up start, the code from Mailpit, verify, complete (ID-08).</summary>
    public static async Task<Customer> PasswordCustomerAsync()
    {
        var email = $"password-{UniqueSuffix()}@e2e.bloom.test";
        var http = new Client(CustomerIp());
        await http.PostJsonAsync("/api/auth/sign-up/start", new { email });
        var code = (await Mailpit.WaitForAsync(email, "Bloom code")).ExtractCode();
        var verified = await http.PostJsonAsync("/api/auth/sign-up/verify", new { email, code });
        var completed = await http.PostJsonAsync(
            "/api/auth/sign-up/complete",
            new { registrationToken = verified.GetProperty("registrationToken").GetString(), password = Password, name = "E2E Password Customer" });
        http.Token = completed.GetProperty("accessToken").GetString();
        return new Customer(http, AccountId(http.Token!), email);
    }

    /// <summary>
    /// The seeded admin (deploy/loadtest/seed-staff.sql), signed in once and shared: a TOTP code is accepted once per 30 s step, so signing in per
    /// test would wait a step each time. Every call returns its own <see cref="Client"/> (own cookie, same token); the token is renewed after 10 min
    /// (it lives 15). Use <see cref="Staff.SignInAsync"/> to test sign-in itself.
    /// </summary>
    public static async Task<Staff> AdminAsync()
    {
        await AdminGate.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            if (_admin is null || DateTimeOffset.UtcNow - _adminSignedInAt > TimeSpan.FromMinutes(10))
            {
                var http = new Client(AdminIp) { WaitOutRateLimit = true };
                var email = Stack.Env("LT_ADMIN_EMAIL");
                var totp = Stack.Env("LT_ADMIN_TOTP_BASE32");
                http.Token = await SignInStaffAsync(http, email, Stack.Env("LT_ADMIN_PASSWORD"), totp);
                _admin = new Staff(http, AccountId(http.Token), email, "admin", totp);
                _adminSignedInAt = DateTimeOffset.UtcNow;
            }

            return _admin with { Http = new Client(AdminIp, _admin.Http.Token) { WaitOutRateLimit = true } };
        }
        finally
        {
            AdminGate.Release();
        }
    }

    /// <summary>
    /// A staff member of <paramref name="role"/> (<c>admin</c>, <c>catalog_manager</c>, <c>warehouse</c> or <c>support</c>, LLD 06 §6.9): the admin
    /// invites, the invitation link comes from Mailpit, the invitee accepts it and enrols the TOTP secret chosen here. Acceptance issues the tokens.
    /// </summary>
    public static async Task<Staff> StaffAsync(string role)
    {
        var email = $"staff-{UniqueSuffix()}@e2e.bloom.test";
        var admin = await AdminAsync();
        await admin.Http.PostJsonAsync("/api/admin/staff/invitations", new { email, role });
        var invitation = (await Mailpit.WaitForAsync(email, "invited")).ExtractLink("/staff/invitation");
        var secret = RandomNumberGenerator.GetString(Base32Alphabet, 32); // 160 bits, the minimum the identity service accepts
        var http = new Client(StaffIp()) { WaitOutRateLimit = true };
        var accepted = await http.PostJsonAsync(
            "/api/auth/staff/invitations/accept",
            new
            {
                inviteToken = HttpUtility.ParseQueryString(invitation.Query)["token"],
                name = "E2E Staff " + role,
                password = Password,
                totpSecret = secret,
                totpCode = TotpCode(secret, DateTimeOffset.UtcNow),
            });
        http.Token = accepted.GetProperty("accessToken").GetString();
        return new Staff(http, AccountId(http.Token!), email, role, secret);
    }

    /// <summary>Password, then TOTP; returns the access token.</summary>
    internal static async Task<string> SignInStaffAsync(Client http, string email, string password, string totpBase32)
    {
        for (var attempt = 0; ; attempt++)
        {
            var first = await http.PostJsonAsync("/api/auth/sign-in", new { email, password });
            using var response = await http.SendAsync(
                HttpMethod.Post,
                "/api/auth/staff/mfa",
                new { mfaChallengeId = first.GetProperty("mfaChallengeId").GetString(), code = TotpCode(totpBase32, DateTimeOffset.UtcNow) });
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // Replay of this step's code: wait for the next step (31 s minus the position in the current one).
                await Task.Delay(TimeSpan.FromSeconds(31 - DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 30), TestContext.Current.CancellationToken);
                continue;
            }

            var tokens = await Client.JsonAsync(response);
            return tokens.GetProperty("accessToken").GetString()!;
        }
    }

    /// <summary>RFC 6238: HMAC-SHA1, 30 s step, 6 digits.</summary>
    internal static string TotpCode(string base32Secret, DateTimeOffset now)
    {
        var key = new List<byte>();
        int bits = 0, buffer = 0;
        foreach (var c in base32Secret.TrimEnd('=').ToUpperInvariant())
        {
            buffer = (buffer << 5) | Base32Alphabet.IndexOf(c);
            bits += 5;
            if (bits < 8) continue;
            bits -= 8;
            key.Add((byte)(buffer >> bits));
            buffer &= (1 << bits) - 1;
        }

        var message = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(message, now.ToUnixTimeSeconds() / 30);
        var hash = HMACSHA1.HashData(key.ToArray(), message);
        var offset = hash[^1] & 15;
        return ((BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset)) & 0x7FFFFFFF) % 1_000_000).ToString("D6");
    }

    private static string Dotted(string prefix, int n) => $"{prefix}.{(n >> 8) & 255}.{n & 255}";

    /// <summary>The account id: the <c>sub</c> claim of an access token (LLD 06 §4.3).</summary>
    private static Guid AccountId(string accessToken)
    {
        var payload = accessToken.Split('.')[1].Replace('-', '+').Replace('_', '/');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=')));
        return Guid.Parse(claims.RootElement.GetProperty("sub").GetString()!);
    }
}
