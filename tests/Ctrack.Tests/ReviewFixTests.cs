using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ctrack.Api;
using Ctrack.Worker;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Regression tests for the findings in CODE_REVIEW.md (F-01 to F-04).</summary>
public class ReviewFixTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private const string TrustedTenant = "11111111-1111-1111-1111-111111111111";
    private const string OtherTenant = "22222222-2222-2222-2222-222222222222";

    // ---------- F-01: sign-up and verified emails ----------

    [Fact]
    public void Entra_email_counts_as_verified_only_for_trusted_tenants()
    {
        var common = Config(("Auth:Entra:TenantId", "common"));
        Assert.False(SignInPolicy.EmailVerified("entra", null, OtherTenant, common));

        var listed = Config(("Auth:Entra:TenantId", "common"), ("Auth:Entra:AllowedTenantIds", TrustedTenant));
        Assert.True(SignInPolicy.EmailVerified("entra", null, TrustedTenant, listed));
        Assert.False(SignInPolicy.EmailVerified("entra", null, OtherTenant, listed));

        var single = Config(("Auth:Entra:TenantId", TrustedTenant));
        Assert.True(SignInPolicy.EmailVerified("entra", null, TrustedTenant, single));

        Assert.True(SignInPolicy.EmailVerified("google", "true", null, common));
        Assert.False(SignInPolicy.EmailVerified("google", "false", null, common));
        Assert.False(SignInPolicy.EmailVerified("google", null, null, common));
    }

    [Fact]
    public void Closed_registration_needs_a_verified_allowlisted_email()
    {
        var closed = Config(("Auth:AllowedEmails", "ana@example.com"));
        // An Entra token from an untrusted tenant claiming an allowlisted email cannot register.
        Assert.NotNull(SignInPolicy.RegistrationRefusal("entra", false, "ana@example.com", closed));
        Assert.NotNull(SignInPolicy.RegistrationRefusal("google", false, "ana@example.com", closed));
        Assert.NotNull(SignInPolicy.RegistrationRefusal("google", true, "eve@example.com", closed));
        Assert.Null(SignInPolicy.RegistrationRefusal("google", true, "ANA@example.com", closed));
        Assert.Null(SignInPolicy.RegistrationRefusal("entra", true, "ana@example.com", closed));

        var open = Config(("Auth:OpenRegistration", "true"));
        Assert.Null(SignInPolicy.RegistrationRefusal("entra", false, "anyone@example.com", open));
    }

    [Fact]
    public void Refused_sign_in_gives_a_short_reason_not_a_server_error()
    {
        Assert.Equal("Registration is closed", SignInPolicy.FailureReason(new Exception("Registration is closed")));
        Assert.Equal("Account disabled", SignInPolicy.FailureReason(new Exception("Account disabled")));
        Assert.Contains("try again", SignInPolicy.FailureReason(new Exception("Correlation failed.")));
        var generic = SignInPolicy.FailureReason(new Exception("IDX10214: Audience validation failed. Audiences: 'x'..."));
        Assert.DoesNotContain("IDX", generic);
        Assert.Contains("try again", SignInPolicy.FailureReason(null));
    }

    [Fact]
    public void Entra_issuer_must_match_an_allowed_tenant_exactly()
    {
        string[] allowed = [TrustedTenant];
        Assert.True(SignInPolicy.EntraIssuerAllowed($"https://login.microsoftonline.com/{TrustedTenant}/v2.0", allowed));
        Assert.False(SignInPolicy.EntraIssuerAllowed($"https://login.microsoftonline.com/{OtherTenant}/v2.0", allowed));
        Assert.False(SignInPolicy.EntraIssuerAllowed($"https://login.microsoftonline.com/x{TrustedTenant}/v2.0", allowed));
        Assert.False(SignInPolicy.EntraIssuerAllowed($"https://evil.example/{TrustedTenant}/v2.0", allowed));
        Assert.False(SignInPolicy.EntraIssuerAllowed($"https://login.microsoftonline.com/{OtherTenant}/{TrustedTenant}/v2.0", allowed));
        Assert.True(SignInPolicy.EntraIssuerAllowed($"https://login.microsoftonline.com/{OtherTenant}/v2.0", []));
    }

    [Fact]
    public async Task Unverified_email_cannot_take_over_an_account_or_its_invitations()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        var app = db.ConnectionString("ctrack_app");

        // Mallory's Entra tenant claims Ana's address first; then the real Ana signs in with Google.
        var mallory = await Q.Scalar<Guid>(app, null, "select app.resolve_user('entra', 'evil:mallory', 'ana@example.com', 'Mallory', false)");
        var ana = await Q.Scalar<Guid>(app, null, "select app.resolve_user('google', 'g-ana', 'ana@example.com', 'Ana', true)");
        Assert.NotEqual(mallory, ana);

        // Adding "ana@example.com" to an account finds the verified Ana, never Mallory.
        Assert.Equal(ana, await Q.Scalar<Guid>(app, ana, "select app.find_user_by_email('ana@example.com')"));
        // Mallory has no trusted email, so she sees and accepts no email invitations.
        Assert.Null(await Q.Scalar<string?>(app, mallory, "select app.my_email()"));
        var community = await Q.Scalar<Guid>(app, ana, "insert into app.communities (name) values ('Home') returning id");
        await Q.Exec(app, ana, $"insert into app.community_invites (community_id, email, role) values ('{community}', 'ana@example.com', 'member')");
        Assert.Equal(0L, await Q.Scalar<long>(app, mallory, "select count(*) from app.my_invitations()"));
        Assert.Equal(1L, await Q.Scalar<long>(app, ana, "select count(*) from app.my_invitations()"));

        // Two verified accounts with one email: no guessing.
        await Q.Scalar<Guid>(app, null, "select app.resolve_user('entra', 'trusted:ana', 'ana@example.com', 'Ana (work)', true)");
        var ex = await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<Guid>(app, ana, "select app.find_user_by_email('ana@example.com')"));
        Assert.Equal("22023", ex.SqlState);
    }

    // ---------- F-02: community viewers ----------

    [Fact]
    public async Task Community_viewer_cannot_share_an_account_with_the_community()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var home = (await api.As(ana).PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await api.As(ana).PostJsonAsync($"/api/communities/{home}/invites", new { email = "luka@example.com", role = "viewer" });
        var invite = (await api.As(luka).GetJsonAsync("/api/invitations")).EnumerateArray().Single();
        await api.As(luka).PostJsonAsync($"/api/invitations/{invite.Id()}/accept", new { });

        var lukas = (await api.As(luka).PostJsonAsync("/api/accounts", new { name = "Luka's" })).Id();
        var r = await api.As(luka).PutAsJsonAsync($"/api/accounts/{lukas}/community", new { communityId = home, role = "manager" });
        Assert.False(r.IsSuccessStatusCode, $"viewer shared an account: {(int)r.StatusCode}");
        Assert.DoesNotContain((await api.As(ana).GetJsonAsync("/api/accounts")).EnumerateArray(), a => a.Id() == lukas);

        // As a member, the same is allowed.
        await api.As(ana).PutAsJsonAsync($"/api/communities/{home}/members/{luka}", new { role = "member" });
        Assert.True((await api.As(luka).PutAsJsonAsync($"/api/accounts/{lukas}/community", new { communityId = home, role = "viewer" })).IsSuccessStatusCode);
    }

    // ---------- F-03: disabled users ----------

    [Fact]
    public async Task Disabled_user_is_refused_on_the_next_request_and_their_agent_stops()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var ana = await api.UserAsync("ana");
        Assert.Equal(HttpStatusCode.OK, (await api.As(ana).GetAsync("/api/accounts")).StatusCode);

        var code = (await api.As(ana).PostJsonAsync("/api/agents/pairing", new { name = "PC" })).GetProperty("code").GetString();
        var token = (await api.As(null).PostJsonAsync("/agent/pair", new { code })).GetProperty("token").GetString();
        var agent = api.CreateClient();
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.NoContent, (await agent.GetAsync("/agent/jobs/next")).StatusCode);

        await Q.Exec(api.Db.ConnectionString("super"), null, $"update app.users set status = 'disabled' where id = '{ana}'");
        ActiveUserMiddleware.Forget(api.Services.GetRequiredService<IMemoryCache>(), ana);

        Assert.Equal(HttpStatusCode.Unauthorized, (await api.As(ana).GetAsync("/api/accounts")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await api.As(ana).PostAsJsonAsync("/api/accounts", new { name = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/agent/jobs/next")).StatusCode);
    }

    // ---------- F-04: receipt photos ----------

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "receipt.png");
        return await client.PostAsync("/api/receipts/scans", form);
    }

    [Fact]
    public async Task Uploader_can_delete_a_scan_and_nobody_else_can()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var (ana, eve) = (await api.UserAsync("ana"), await api.UserAsync("eve"));
        var scan = (await (await UploadAsync(api.As(ana))).JsonAsync()).Id();

        Assert.Equal(HttpStatusCode.NotFound, (await api.As(eve).DeleteAsync($"/api/receipts/scans/{scan}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await api.As(ana).GetAsync($"/api/receipts/scans/{scan}/image")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await api.As(ana).DeleteAsync($"/api/receipts/scans/{scan}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(ana).GetAsync($"/api/receipts/scans/{scan}")).StatusCode);
    }

    [Fact]
    public async Task Retention_removes_applied_photos_and_old_unapplied_scans()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var ana = await api.UserAsync("ana");
        var applied = (await (await UploadAsync(api.As(ana))).JsonAsync()).Id();
        var recent = (await (await UploadAsync(api.As(ana))).JsonAsync()).Id();
        var old = (await (await UploadAsync(api.As(ana))).JsonAsync()).Id();
        var super = api.Db.ConnectionString("super");
        await Q.Exec(super, null, $"update app.receipt_scans set status = 'applied', applied_at = now() - interval '31 days' where id = '{applied}'");
        await Q.Exec(super, null, $"update app.receipt_scans set status = 'read', created_at = now() - interval '91 days' where id = '{old}'");

        var settings = new ConfigurationBuilder().Build(); // defaults: 30 and 90 days
        await using var worker = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        var (purged, deleted) = await new ReceiptRetention(worker, settings, NullLogger<ReceiptRetention>.Instance).RunOnceAsync(CancellationToken.None);
        Assert.Equal((1, 1), (purged, deleted));

        Assert.Equal(HttpStatusCode.Gone, (await api.As(ana).GetAsync($"/api/receipts/scans/{applied}/image")).StatusCode);
        var kept = await api.As(ana).GetJsonAsync($"/api/receipts/scans/{applied}");
        Assert.Equal("applied", kept.GetProperty("status").GetString());
        Assert.NotEqual(System.Text.Json.JsonValueKind.Null, kept.GetProperty("imagePurgedAt").ValueKind);
        Assert.Equal(HttpStatusCode.OK, (await api.As(ana).GetAsync($"/api/receipts/scans/{recent}/image")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await api.As(ana).GetAsync($"/api/receipts/scans/{old}")).StatusCode);
    }

    [Fact]
    public async Task Concurrent_uploads_cannot_exceed_the_storage_quota()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        // Room for exactly 4 photos; 20 uploads at once must still store at most 4 (F-05).
        var quotaMb = (Png.Length * 4.5 / 1024 / 1024).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?>
        {
            ["Receipts:MaxStoredMegabytes"] = quotaMb,
            ["Receipts:UploadsPerHour"] = "1000",
        });
        var ana = await api.UserAsync("ana");
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => UploadAsync(api.As(ana))));

        Assert.Equal(4, results.Count(r => r.IsSuccessStatusCode));
        Assert.All(results.Where(r => !r.IsSuccessStatusCode), r => Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode));
        var stored = await Q.Scalar<long>(api.Db.ConnectionString("super"), null,
            $"select coalesce(sum(octet_length(image)), 0)::bigint from app.receipt_scans where created_by = '{ana}'");
        Assert.True(stored <= Png.Length * 4.5, $"stored {stored} bytes, quota {Png.Length * 4.5}");
    }

    [Fact]
    public async Task Uploads_have_a_storage_quota_and_a_rate_limit()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using (var full = new ApiFactory(db, new Dictionary<string, string?> { ["Receipts:MaxStoredMegabytes"] = "0" }))
        {
            var ana = await full.UserAsync("ana");
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await UploadAsync(full.As(ana))).StatusCode);
        }
        await using var limited = new ApiFactory(db, new Dictionary<string, string?> { ["Receipts:UploadsPerHour"] = "2" });
        var luka = await limited.UserAsync("luka");
        Assert.True((await UploadAsync(limited.As(luka))).IsSuccessStatusCode);
        Assert.True((await UploadAsync(limited.As(luka))).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await UploadAsync(limited.As(luka))).StatusCode);
    }
}
