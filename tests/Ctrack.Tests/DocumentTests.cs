using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.Api;
using Ctrack.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Files: how they are encrypted, what counts as one, and who may see, change and delete a document.</summary>
public sealed class DocumentTests : IDisposable
{
    private static readonly string Key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\nMARKED-CONTENT of the lease\n%%EOF");
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-files-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string[] Stored() => Directory.GetFiles(_dir, "*", SearchOption.AllDirectories);

    // ---------- the vault ----------
    [Theory]
    [InlineData(1)]
    [InlineData(65_535)]
    [InlineData(65_536)] // exactly one chunk: it must be marked as the last
    [InlineData(65_537)]
    [InlineData(131_072)]
    [InlineData(300_001)]
    public async Task A_file_comes_back_as_it_was_and_is_unreadable_on_the_disk(int length)
    {
        var vault = new FileVault(new DiskFileStore(_dir), Key);
        var content = RandomNumberGenerator.GetBytes(length);
        var stored = await vault.SaveAsync(new MemoryStream(content), 1_000_000, default);
        Assert.Equal((length, Convert.ToHexStringLower(SHA256.HashData(content))), ((int)stored.Bytes, stored.Sha256));
        using var back = new MemoryStream();
        await vault.ReadAsync(stored.Key, stored.WrappedKey, back, default);
        Assert.Equal(content, back.ToArray());
        var raw = await File.ReadAllBytesAsync(Assert.Single(Stored()));
        if (length > 100) Assert.True(raw.AsSpan().IndexOf(content.AsSpan(0, 32)) < 0);
    }

    [Fact]
    public async Task A_changed_shortened_or_exchanged_file_is_refused()
    {
        var vault = new FileVault(new DiskFileStore(_dir), Key);
        var a = await vault.SaveAsync(new MemoryStream(RandomNumberGenerator.GetBytes(200_000)), 1_000_000, default);
        var path = Assert.Single(Stored());
        var good = await File.ReadAllBytesAsync(path);
        async Task RefusedAsync(byte[] bytes)
        {
            await File.WriteAllBytesAsync(path, bytes);
            await Assert.ThrowsAsync<FileUnreadableException>(() => vault.ReadAsync(a.Key, a.WrappedKey, Stream.Null, default));
        }
        const int chunk = 65_536 + 16;
        await RefusedAsync([.. good[..150_000], (byte)(good[150_000] ^ 1), .. good[150_001..]]);
        await RefusedAsync(good[..(4 + chunk)]);                                              // cut off exactly between two chunks
        await RefusedAsync([.. good[..4], .. good[(4 + chunk)..(4 + 2 * chunk)], .. good[4..(4 + chunk)], .. good[(4 + 2 * chunk)..]]); // two chunks exchanged
        await RefusedAsync(good[..4]);
        await RefusedAsync([]);

        // Another file under this one's name, with its own correct key.
        var b = await vault.SaveAsync(new MemoryStream([1, 2, 3]), 10, default);
        await RefusedAsync(await File.ReadAllBytesAsync(Stored().Single(f => f != path)));
        await Assert.ThrowsAsync<FileUnreadableException>(() => vault.ReadAsync(a.Key, b.WrappedKey, Stream.Null, default));
        // Another server key says so.
        var other = new FileVault(new DiskFileStore(_dir), Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Assert.Contains("another server key", (await Assert.ThrowsAsync<FileUnreadableException>(() => other.ReadAsync(b.Key, b.WrappedKey, Stream.Null, default))).Message);
        File.Delete(path);
        await Assert.ThrowsAsync<FileUnreadableException>(() => vault.ReadAsync(a.Key, a.WrappedKey, Stream.Null, default));
    }

    [Fact]
    public async Task Too_much_leaves_nothing_behind_and_a_wrong_key_switches_files_off()
    {
        var vault = new FileVault(new DiskFileStore(_dir), Key);
        await Assert.ThrowsAsync<FileTooLargeException>(() => vault.SaveAsync(new MemoryStream(new byte[100_001]), 100_000, default));
        Assert.Empty(Stored());
        foreach (var wrong in new[] { "", null, "abc", "not base64!", Convert.ToBase64String(new byte[16]) })
            Assert.False(new FileVault(new DiskFileStore(_dir), wrong).Ready);
    }

    [Theory]
    [InlineData("%PDF-1.4", "x.exe", "application/pdf")]
    [InlineData("<html><script>alert(1)</script>", "page.html", "text/plain")] // never as a page
    [InlineData("<svg xmlns='http://www.w3.org/2000/svg'/>", "a.svg", "text/plain")]
    [InlineData("a;b\n1;2", "a.csv", "text/csv")]
    [InlineData("PK\u0003\u0004rest", "a.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("PK\u0003\u0004rest", "a.pdf", "application/zip")]
    [InlineData("MZ\0\0", "a.pdf", null)]
    public void The_first_bytes_say_what_a_file_is(string start, string name, string? type) =>
        Assert.Equal(type, FileKind.Of(Encoding.UTF8.GetBytes(start), name));

    [Fact]
    public void A_text_cut_in_the_middle_of_a_character_is_still_text()
    {
        var text = Encoding.UTF8.GetBytes("Najemna pogodba č");
        Assert.Equal("text/plain", FileKind.Of(text.AsSpan(0, text.Length - 1), "a.txt"));
        Assert.Null(FileKind.Of([0xFF, 0xFE, 0x41], "a.txt"));
    }

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\x\\lease.pdf", "lease.pdf")]
    [InlineData("a\r\nb\"<>.pdf", "ab.pdf")]
    [InlineData(" .. ", "")]
    public void Names_are_only_names(string sent, string kept) => Assert.Equal(kept, DocumentEndpoints.CleanName(sent));

    // ---------- the API ----------
    private async Task<ApiFactory> StartAsync(bool open = true, bool key = true)
    {
        var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Files:Path"] = _dir, ["Files:Key"] = key ? Key : null });
        if (open) await Q.Exec(api.Db.ConnectionString("super"), null, "update app.file_settings set accepted_without_backup = true");
        return api;
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient c, string url, byte[] content, string name = "lease č.pdf")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(content) };
        request.Headers.Add(DocumentEndpoints.NameHeader, Uri.EscapeDataString(name));
        return c.SendAsync(request);
    }

    private static async Task<JsonElement> StoreAsync(HttpClient c, string url = "/api/documents", byte[]? content = null, string name = "lease č.pdf") =>
        await (await SendAsync(c, url, content ?? Pdf, name)).JsonAsync();

    [Fact]
    public async Task Nothing_is_stored_without_a_key_or_a_backup_that_holds_the_files()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using (var api = await StartAsync(key: false))
        {
            var c = api.As(await api.UserAsync("ana"));
            Assert.Equal("key", (await c.GetJsonAsync("/api/documents/status")).GetProperty("closed").GetString());
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(c, "/api/documents", Pdf)).StatusCode);
        }
        await using (var api = await StartAsync(open: false))
        {
            var c = api.As(await api.UserAsync("ana"));
            var super = api.Db.ConnectionString("super");
            Assert.Equal("backup", (await c.GetJsonAsync("/api/documents/status")).GetProperty("closed").GetString());
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(c, "/api/documents", Pdf)).StatusCode);
            // A backup from before there were files doesn't count.
            await Q.Exec(super, null, "insert into app.system_backups (created_at, finished_at, bytes, sha256) values (now(), now(), 1, 'a')");
            Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(c, "/api/documents", Pdf)).StatusCode);
            await Q.Exec(super, null, "update app.system_backups set with_files = true");
            await StoreAsync(c);
        }
    }

    [Fact]
    public async Task A_document_is_stored_encrypted_described_replaced_and_binned()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var id = (await StoreAsync(c)).Id();
        Assert.DoesNotContain("MARKED-CONTENT", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(Assert.Single(Stored()))));

        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync($"/api/documents/{id}", new
        {
            title = "Lease", type = "Contract", party = "Landlord", tags = new[] { "home", " Home ", "" }, validFrom = "2026-01-01", validUntil = "2027-06-30", noticeDays = 60,
        })).StatusCode);
        var d = Assert.Single((await c.GetJsonAsync("/api/documents")).EnumerateArray());
        Assert.Equal(("Lease", "2027-05-01", "application/pdf"), (d.GetProperty("title").GetString(), d.GetProperty("actBy").GetString(), d.GetProperty("contentType").GetString()));
        Assert.Equal("home", Assert.Single(d.GetProperty("tags").EnumerateArray()).GetString());

        var first = d.GetProperty("versionId").GetGuid();
        var shown = await c.GetAsync($"/api/document-versions/{first}/file?show=true");
        Assert.Equal(Pdf, await shown.Content.ReadAsByteArrayAsync());
        Assert.Equal("inline", shown.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("lease č.pdf", shown.Content.Headers.ContentDisposition.FileNameStar);
        Assert.Equal("nosniff", shown.Headers.GetValues("X-Content-Type-Options").Single());

        // A new version; the old one stays readable. A web page is only ever a download.
        await StoreAsync(c, $"/api/documents/{id}/versions", Encoding.UTF8.GetBytes("<html><script>x</script></html>"), "new.html");
        var detail = await c.GetJsonAsync($"/api/documents/{id}");
        Assert.Equal([2, 1], detail.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("no").GetInt32()));
        var page = await c.GetAsync($"/api/document-versions/{detail.GetProperty("versions")[0].Id()}/file?show=true");
        Assert.Equal(("attachment", "text/plain"), (page.Content.Headers.ContentDisposition!.DispositionType, page.Content.Headers.ContentType!.MediaType));
        Assert.Equal(Pdf, await c.GetByteArrayAsync($"/api/document-versions/{first}/file"));

        // Bad input.
        foreach (var bad in new object[] { new { title = " " }, new { title = "x", validFrom = "2027-01-02", validUntil = "2027-01-01" }, new { title = "x", validUntil = "2027-01-01", noticeDays = -1 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PutAsJsonAsync($"/api/documents/{id}", bad)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(c, "/api/documents", [])).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(c, "/api/documents", "MZ\0\0"u8.ToArray(), "a.pdf")).StatusCode);

        // The bin: not in the list, can't be changed, can be put back; for good only from there.
        Assert.Equal(HttpStatusCode.NotFound, (await c.DeleteAsync($"/api/documents/{id}?forGood=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/documents/{id}")).StatusCode);
        Assert.Empty((await c.GetJsonAsync("/api/documents")).EnumerateArray());
        Assert.Single((await c.GetJsonAsync("/api/documents?bin=true")).EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await c.PutAsJsonAsync($"/api/documents/{id}", new { title = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(c, $"/api/documents/{id}/versions", Pdf)).StatusCode);
        Assert.Equal(2, Stored().Length); // the refused files are not kept
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsync($"/api/documents/{id}/restore", null)).StatusCode);
        Assert.Single((await c.GetJsonAsync("/api/documents")).EnumerateArray());
    }

    [Fact]
    public async Task Tidying_empties_the_bin_after_30_days_and_deletes_only_files_nobody_needs()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var super = api.Db.ConnectionString("super");
        var (old, recent) = ((await StoreAsync(c)).Id(), (await StoreAsync(c)).Id());
        await StoreAsync(c);
        foreach (var id in new[] { old, recent }) await c.DeleteAsync($"/api/documents/{id}");
        await Q.Exec(super, null, $"update app.documents set deleted_at = now() - interval '31 days' where id = '{old}'");

        await using var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_app"));
        var tidying = new FileTidying(data, new FileVault(new DiskFileStore(_dir), Key), NullLogger<FileTidying>.Instance);
        Assert.Equal((1, 0, 0), await tidying.RunOnceAsync(DateTime.UtcNow, default)); // too new to be deleted: it could be an upload under way
        Assert.Equal(3, Stored().Length);
        // While a backup is being made its files stay, because its database may still know them.
        await Q.Exec(super, null, "insert into app.system_backups default values");
        Assert.Equal((0, 0, 0), await tidying.RunOnceAsync(DateTime.UtcNow.AddDays(2), default));
        await Q.Exec(super, null, "delete from app.system_backups");
        // The nightly one says so itself (deploy/backup.sh).
        await Q.Exec(super, null, "update app.file_settings set kept_until = now() + interval '1 hour'");
        Assert.Equal((0, 0, 0), await tidying.RunOnceAsync(DateTime.UtcNow.AddDays(2), default));
        await Q.Exec(super, null, "update app.file_settings set kept_until = now() - interval '1 second'");
        Assert.Equal((0, 1, 0), await tidying.RunOnceAsync(DateTime.UtcNow.AddDays(2), default));
        // Stored with another key than the server has now: they can't be opened, so they count as missing.
        var other = new FileTidying(data, new FileVault(new DiskFileStore(_dir), Convert.ToBase64String(new byte[32])), NullLogger<FileTidying>.Instance);
        Assert.Equal((0, 0, 2), await other.RunOnceAsync(DateTime.UtcNow, default));
        File.Delete(Stored()[0]);
        Assert.Equal((0, 0, 1), await tidying.RunOnceAsync(DateTime.UtcNow, default));
    }

    [Fact]
    public async Task The_space_of_a_person_and_the_size_of_a_file_are_limited()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        await Q.Exec(api.Db.ConnectionString("super"), null, "update app.file_settings set max_file_mb = 4, max_person_mb = 10");
        byte[] Big(int mb) { var b = new byte[mb << 20]; Pdf.CopyTo(b, 0); return b; }
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(c, "/api/documents", Big(5))).StatusCode);
        // Four at the same moment, room for three of 3 MB.
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SendAsync(c, "/api/documents", Big(3))));
        Assert.Equal(3, answers.Count(a => a.StatusCode == HttpStatusCode.Created));
        Assert.Equal(3, Stored().Length);
        Assert.Equal(9L << 20, (await c.GetJsonAsync("/api/documents/status")).GetProperty("usedBytes").GetInt64());
        // Another person has their own space, and so has a community: what is handed over to it frees one's own.
        await StoreAsync(api.As(await api.UserAsync("luka")), content: Big(3));
        var home = (await c.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        var given = (await c.GetJsonAsync("/api/documents"))[0].Id();
        await c.PostAsJsonAsync($"/api/communities/{home}/hand-over", new { kind = "document", recordId = given });
        Assert.Equal(6L << 20, (await c.GetJsonAsync("/api/documents/status")).GetProperty("usedBytes").GetInt64());
        for (var i = 0; i < 2; i++) await StoreAsync(c, $"/api/documents/{given}/versions", Big(3));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await SendAsync(c, $"/api/documents/{given}/versions", Big(3))).StatusCode);
        // Never so much that the database's disk is full.
        Assert.False(new DiskFileStore(_dir, long.MaxValue / 2).HasRoom(1));
    }

    [Fact]
    public async Task Only_the_owner_and_the_community_see_a_document_and_only_as_their_role_allows()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var super = api.Db.ConnectionString("super");
        var (ana, luka, eva) = (await api.UserAsync("ana"), await api.UserAsync("luka"), await api.UserAsync("eva"));
        var (a, l, e) = (api.As(ana), api.As(luka), api.As(eva));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'viewer')");

        var secret = (await StoreAsync(a)).Id();
        var shared = (await StoreAsync(a, $"/api/documents?community={home}")).Id();
        var version = (await a.GetJsonAsync($"/api/documents/{shared}")).GetProperty("document").GetProperty("versionId").GetGuid();
        var hidden = (await a.GetJsonAsync($"/api/documents/{secret}")).GetProperty("document").GetProperty("versionId").GetGuid();

        // A stranger: nothing, by any way in.
        foreach (var id in new[] { secret, shared })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await e.GetAsync($"/api/documents/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await e.PutAsJsonAsync($"/api/documents/{id}", new { title = "x" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await e.DeleteAsync($"/api/documents/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(e, $"/api/documents/{id}/versions", Pdf)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await e.GetAsync($"/api/document-versions/{version}/file")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(e, $"/api/documents?community={home}", Pdf)).StatusCode);
        Assert.Empty((await e.GetJsonAsync("/api/documents")).EnumerateArray());

        // A viewer reads what is shared and changes nothing.
        Assert.Equal(shared, Assert.Single((await l.GetJsonAsync("/api/documents")).EnumerateArray()).Id());
        Assert.Equal(HttpStatusCode.OK, (await l.GetAsync($"/api/document-versions/{version}/file")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.GetAsync($"/api/document-versions/{hidden}/file")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.PutAsJsonAsync($"/api/documents/{shared}", new { title = "x", communityId = (Guid?)null })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(l, $"/api/documents/{shared}/versions", Pdf)).StatusCode);

        // A member changes it, but can't take it away or delete it.
        await Q.Exec(super, null, $"update app.community_members set role = 'member' where user_id = '{luka}'");
        Assert.Equal(HttpStatusCode.NoContent, (await l.PutAsJsonAsync($"/api/documents/{shared}", new { title = "By Luka", communityId = home })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PutAsJsonAsync($"/api/documents/{shared}", new { title = "x", communityId = (Guid?)null })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await l.DeleteAsync($"/api/documents/{shared}")).StatusCode);
        // In the owner's bin nobody else sees it.
        await a.DeleteAsync($"/api/documents/{shared}");
        Assert.Equal(HttpStatusCode.NotFound, (await l.GetAsync($"/api/document-versions/{version}/file")).StatusCode);
        Assert.Empty((await l.GetJsonAsync("/api/documents?bin=true")).EnumerateArray());
        await a.PostAsync($"/api/documents/{shared}/restore", null);

        // Given to the community, it stays when Ana leaves; what she only shared goes with her.
        var lent = (await StoreAsync(a, $"/api/documents?community={home}")).Id();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/communities/{home}/hand-over", new { kind = "document", recordId = shared })).StatusCode);
        Assert.Equal(1, (await a.GetJsonAsync($"/api/communities/{home}/owned")).GetProperty("documents").GetInt64());
        await a.PutAsJsonAsync($"/api/communities/{home}/owner", new { userId = luka });
        await a.DeleteAsync($"/api/communities/{home}/members/{ana}");
        Assert.Equal(shared, Assert.Single((await l.GetJsonAsync("/api/documents")).EnumerateArray()).Id());
        Assert.Equal([lent, secret], (await a.GetJsonAsync("/api/documents")).EnumerateArray().Select(d => d.Id()));

        // The admin console: how much, not whose or what.
        var admin = api.Db.ConnectionString("ctrack_admin");
        Assert.Equal(3, await Q.Scalar<long>(admin, null, "select r_files from app.document_usage()"));
        foreach (var table in new[] { "documents", "document_versions", "document_links" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(admin, null, $"select * from app.{table}"))).SqlState);
        // The app's own role can't change what was stored, or read a key for someone else.
        var app = api.Db.ConnectionString("ctrack_app");
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(app, ana, "update app.document_versions set bytes = 1"))).SqlState);
        Assert.Equal(0, await Q.Scalar<long>(app, eva, "select count(*) from app.document_versions"));
    }

    [Fact]
    public async Task A_link_tells_nobody_of_a_record_they_may_not_see()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(api.Db.ConnectionString("super"), null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Secret account", currency = "EUR" })).Id();
        var entry = (await a.PostJsonAsync("/api/entries", new { accountId = account, kind = "expense", occurredOn = "2026-12-01", amountMinor = 100, payee = "Clinic" })).Id();
        var id = (await StoreAsync(a, $"/api/documents?community={home}&kind=entry&record={entry}")).Id();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/documents/{id}/links", new { kind = "account", recordId = account })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync($"/api/documents/{id}/links", new { kind = "account", recordId = account })).StatusCode); // twice is once

        var links = (await a.GetJsonAsync($"/api/documents/{id}")).GetProperty("document").GetProperty("links");
        Assert.Equal(["Clinic", "Secret account"], links.EnumerateArray().Select(x => x.GetProperty("name").GetString()));
        var his = (await l.GetJsonAsync($"/api/documents/{id}")).GetProperty("document").GetProperty("links");
        Assert.Empty(his.EnumerateArray());
        // Luka may edit the document, but can't attach it to what he can't see.
        Assert.Equal(HttpStatusCode.Forbidden, (await l.PostAsJsonAsync($"/api/documents/{id}/links", new { kind = "account", recordId = account })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await l.PostAsJsonAsync($"/api/documents/{id}/links", new { kind = "user", recordId = ana })).StatusCode);
        // Deleting the entry leaves the document.
        await a.DeleteAsync($"/api/entries/{entry}");
        Assert.Single((await a.GetJsonAsync("/api/documents")).EnumerateArray());
    }

    [Fact]
    public async Task The_copy_of_a_users_data_holds_their_files_readable_and_no_keys()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var id = (await StoreAsync(a)).Id();
        await a.PutAsJsonAsync($"/api/documents/{id}", new { title = "Lease: 1/2" });
        var lost = (await StoreAsync(a, name: "lost.pdf")).Id();
        var key = await Q.Scalar<Guid>(api.Db.ConnectionString("super"), null, $"select storage_key from app.document_versions where document_id = '{lost}'");
        File.Delete(Stored().Single(f => f.EndsWith(key.ToString("N"))));

        using var zip = new ZipArchive(new MemoryStream(await a.GetByteArrayAsync("/api/export")));
        using var file = zip.GetEntry($"documents/Lease 1-2 ({id.ToString()[..8]})/1 lease č.pdf")!.Open();
        using var back = new MemoryStream();
        await file.CopyToAsync(back);
        Assert.Equal(Pdf, back.ToArray());
        using var missing = new StreamReader(zip.GetEntry("documents/MISSING.txt")!.Open());
        Assert.Contains("lost.pdf", await missing.ReadToEndAsync());
        Assert.NotNull(zip.GetEntry("documents.csv"));

        var code = (await a.PostJsonAsync("/api/backups/pairing", new { name = "PC" })).GetProperty("code").GetString();
        var token = (await api.As(null).PostJsonAsync("/agent/backup/pair", new { code, name = "PC" })).GetProperty("token").GetString();
        var program = api.As(null);
        program.DefaultRequestHeaders.Authorization = new("Bearer", token);
        var binned = (await StoreAsync(a, name: "binned.pdf")).Id();
        await a.DeleteAsync($"/api/documents/{binned}");
        var copied = await program.GetAsync("/agent/backup/download");
        using var copy = new ZipArchive(new MemoryStream(await copied.Content.ReadAsByteArrayAsync()));
        Assert.NotNull(copy.GetEntry($"documents/in the bin/binned ({binned.ToString()[..8]})/1 binned.pdf"));
        // One of them is lost, and the page and the program are told.
        Assert.Equal("1", copied.Headers.GetValues("X-Missing-Files").Single());
        Assert.Equal(1, (await a.GetJsonAsync("/api/backups"))[0].GetProperty("missingFiles").GetInt32());
        using var raw = new StreamReader(copy.GetEntry("restore/document_versions.jsonl")!.Open());
        var text = await raw.ReadToEndAsync();
        Assert.Contains("lease č.pdf", text);
        Assert.DoesNotContain("wrapped_key", text);
        Assert.DoesNotContain("storage_key", text);
    }

    // ---------- text inside files, pages, receipts ----------
    [Fact]
    public async Task Text_of_a_file_is_sealed_with_the_files_own_key()
    {
        var vault = new FileVault(new DiskFileStore(_dir), Key);
        var (one, two) = (await vault.SaveAsync(new MemoryStream(Pdf), 1000, default), await vault.SaveAsync(new MemoryStream(Pdf), 1000, default));
        var text = string.Concat(Enumerable.Repeat("Odpovedni rok je 60 dni, šteje od čiste vloge. ", 500));
        var hidden = vault.SealText(one.Key, one.WrappedKey, text);
        Assert.True(hidden.Length < text.Length / 10);
        Assert.Equal(text, vault.OpenText(one.Key, one.WrappedKey, hidden));
        Assert.Throws<FileUnreadableException>(() => vault.OpenText(two.Key, two.WrappedKey, hidden));
        hidden[^1] ^= 1;
        Assert.Throws<FileUnreadableException>(() => vault.OpenText(one.Key, one.WrappedKey, hidden));
        Assert.Throws<FileUnreadableException>(() => vault.OpenText(one.Key, one.WrappedKey, [1, 2, 3]));
    }

    [Theory]
    [InlineData("Čiščenje ŽLEBOV", "ciscenje zlebov")]
    [InlineData("Đorđe\nMüller\u00A0é", "dorde muller e")]
    [InlineData("😀 Ž", "😀 z")]
    public void Searching_ignores_case_and_marks_and_keeps_places(string text, string folded)
    {
        Assert.Equal(folded, DocumentEndpoints.Fold(text));
        Assert.Equal(text.Length, DocumentEndpoints.Fold(text).Length);
    }

    private static async Task<(Guid Id, string Around)[]> SearchAsync(HttpClient c, string text) =>
        [.. (await c.PostJsonAsync("/api/documents/search", new { text })).EnumerateArray().Select(x => (x.Id(), x.GetProperty("around").GetString()!))];

    [Fact]
    public async Task Words_inside_files_are_found_by_those_who_may_read_them_only()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (a, b) = (api.As(await api.UserAsync("ana")), api.As(await api.UserAsync("bor")));
        var made = await StoreAsync(a);
        var (id, version) = (made.Id(), made.GetProperty("versionId").GetGuid());
        Assert.True((await a.GetJsonAsync("/api/documents"))[0].GetProperty("textMissing").GetBoolean());

        // Only who may change the document adds its text, and only once.
        Assert.Equal(HttpStatusCode.NotFound, (await b.PutAsJsonAsync($"/api/document-versions/{version}/text", new { text = "false" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/document-versions/{version}/text", new { text = "Najemna pogodba.\nOdpovedni rok za čiščenje je SECRETWORD 60 dni." })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PutAsJsonAsync($"/api/document-versions/{version}/text", new { text = "other" })).StatusCode);
        Assert.False((await a.GetJsonAsync("/api/documents"))[0].GetProperty("textMissing").GetBoolean());

        var hit = Assert.Single(await SearchAsync(a, "ciscenje ODPOVEDNI"));
        Assert.Equal(id, hit.Id);
        Assert.Contains("čiščenje", hit.Around);
        Assert.Empty(await SearchAsync(a, "ciscenje garage"));
        Assert.Empty(await SearchAsync(a, "  "));
        Assert.Empty(await SearchAsync(a, new string('x', 201)));
        Assert.Empty(await SearchAsync(b, "ciscenje"));

        // Unreadable in the database, and not in the copies: the file itself is there.
        Assert.False(await Q.Scalar<bool>(api.Db.ConnectionString("super"), null, "select position('SECRETWORD'::bytea in text_sealed) > 0 from app.document_versions where text_sealed is not null"));
        using var zip = new ZipArchive(new MemoryStream(await a.GetByteArrayAsync("/api/export")));
        foreach (var entry in zip.Entries.Where(e => e.Name.StartsWith("document_versions")))
        {
            using var read = new StreamReader(entry.Open());
            Assert.DoesNotContain("text_sealed", await read.ReadToEndAsync());
        }

        // The newest version counts, and what is in the bin doesn't.
        await StoreAsync(a, $"/api/documents/{id}/versions", "Nova pogodba"u8.ToArray(), "new.txt");
        Assert.Empty(await SearchAsync(a, "ciscenje"));
        Assert.Single(await SearchAsync(a, "nova"));
        await a.DeleteAsync($"/api/documents/{id}");
        Assert.Empty(await SearchAsync(a, "nova"));
    }

    [Fact]
    public async Task A_page_is_a_document_and_nobody_overwrites_a_newer_one_unknowingly()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var c = api.As(await api.UserAsync("ana"));
        var made = await StoreAsync(c, content: Encoding.UTF8.GetBytes("# Hiša\n\nServis peči"), name: "Hiša.md");
        var d = Assert.Single((await c.GetJsonAsync("/api/documents")).EnumerateArray());
        Assert.Equal(("Hiša", "text/markdown", "user"), (d.GetProperty("title").GetString(), d.GetProperty("contentType").GetString(), d.GetProperty("source").GetString()));
        Assert.Single(await SearchAsync(c, "peci"));

        async Task<HttpResponseMessage> SaveAsync(string text, string? onTopOf)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/documents/{made.Id()}/versions") { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(text)) };
            request.Headers.Add(DocumentEndpoints.NameHeader, "a.md");
            if (onTopOf is not null) request.Headers.Add("X-Base-Version", onTopOf);
            return await c.SendAsync(request);
        }
        var first = made.GetProperty("versionId").GetString();
        Assert.Equal(HttpStatusCode.Created, (await SaveAsync("two", first)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await SaveAsync("three", first)).StatusCode);
        Assert.Equal(2, Stored().Length);
        Assert.Equal(HttpStatusCode.Created, (await SaveAsync("three, on purpose", null)).StatusCode);
    }

    [Fact]
    public async Task A_receipts_photo_is_kept_as_a_document_of_its_entry_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync(open: false);
        var ana = await api.UserAsync("ana");
        var (a, b) = (api.As(ana), api.As(await api.UserAsync("bor")));
        var super = api.Db.ConnectionString("super");
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR", type = "checking" })).Id();
        async Task<Guid> ScanAsync() => await Q.Scalar<Guid>(super, null, $$"""
            insert into app.receipt_scans (created_by, content_type, image, status, result) values ('{{ana}}', 'image/jpeg', '\xffd8ffe000104a464946', 'read',
              '{"store":"Corner / shop","purchasedOn":"2026-03-04","totalMinor":800,"currency":"EUR","lines":[]}') returning id
            """);
        var scan = await ScanAsync();
        Task<HttpResponseMessage> KeepAsync(HttpClient c, Guid id) => c.PostAsync($"/api/receipts/scans/{id}/keep", null);

        Assert.Equal(HttpStatusCode.NotFound, (await KeepAsync(a, scan)).StatusCode); // not in the ledger yet
        var entry = (await a.PostJsonAsync($"/api/receipts/scans/{scan}/apply", new { accountId = account })).GetProperty("entryId").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await KeepAsync(a, scan)).StatusCode); // documents are not switched on
        await Q.Exec(super, null, "update app.file_settings set accepted_without_backup = true");
        Assert.Equal(HttpStatusCode.NotFound, (await KeepAsync(b, scan)).StatusCode);

        Assert.True((await KeepAsync(a, scan)).IsSuccessStatusCode);
        var d = Assert.Single((await a.GetJsonAsync("/api/documents")).EnumerateArray());
        Assert.Equal(("receipt", "Receipt", "image/jpeg", true), (d.GetProperty("source").GetString(), d.GetProperty("type").GetString(), d.GetProperty("contentType").GetString(), d.GetProperty("mine").GetBoolean()));
        Assert.Equal(entry, Assert.Single(d.GetProperty("links").EnumerateArray()).GetProperty("recordId").GetGuid());
        Assert.Empty((await b.GetJsonAsync("/api/documents")).EnumerateArray());

        // Again: the same document, no second file. It outlives the scan's own photo.
        Assert.Equal(d.Id(), (await (await KeepAsync(a, scan)).JsonAsync()).Id());
        Assert.Single(Stored());
        Assert.Equal(d.Id(), (await a.GetJsonAsync($"/api/receipts/scans/{scan}")).GetProperty("documentId").GetGuid());
        await Q.Exec(super, null, "update app.receipt_scans set image = null, image_purged_at = now()");
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync($"/api/document-versions/{d.GetProperty("versionId").GetGuid()}/file")).StatusCode);

        var gone = await ScanAsync();
        await a.PostJsonAsync($"/api/receipts/scans/{gone}/apply", new { accountId = account });
        await Q.Exec(super, null, "update app.receipt_scans set image = null, image_purged_at = now()");
        Assert.Equal(HttpStatusCode.Conflict, (await KeepAsync(a, gone)).StatusCode);

        // The choice for the next ones.
        Assert.False((await a.GetJsonAsync("/api/preferences")).GetProperty("keepReceipts").GetBoolean());
        await Q.Exec(super, null, $"insert into app.user_preferences (user_id, keep_receipts) values ('{ana}', true) on conflict (user_id) do update set keep_receipts = true");
        Assert.True((await a.GetJsonAsync("/api/preferences")).GetProperty("keepReceipts").GetBoolean());
    }
}
