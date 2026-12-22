using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Ctrack.BackupAgent;
using Ctrack.ReceiptAgent;

namespace Ctrack.Tests;

/// <summary>The program that saves copies on someone's computer: when, where, and what it must never delete.</summary>
public sealed class BackupAgentTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-backup-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static DateTime At(string s) => DateTime.ParseExact(s, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static BackupSettings Settings(string? folder = "/b", string every = "day", bool paused = false, DateTimeOffset? asked = null, int keep = 14, int months = 12, bool server = false) =>
        new(server, folder, every, 7, 15, "03:00", keep, months, paused, asked);

    [Theory]
    [InlineData("day", "2026-12-22 21:00", "2026-12-22 03:00")]
    [InlineData("day", "2026-12-22 02:59", "2026-12-21 03:00")]
    [InlineData("week", "2026-12-22 21:00", "2026-12-20 03:00")] // Sunday
    [InlineData("week", "2026-12-20 02:00", "2026-12-13 03:00")]
    [InlineData("month", "2026-12-22 21:00", "2026-12-15 03:00")]
    [InlineData("month", "2027-01-15 01:00", "2026-12-15 03:00")]
    public void The_latest_planned_time_is_found(string every, string now, string planned) =>
        Assert.Equal(At(planned), Schedule.LatestPlanned(Settings(every: every), At(now)));

    [Fact]
    public void A_copy_is_due_when_one_was_missed_or_asked_for()
    {
        var now = At("2026-12-22 21:00");
        Assert.True(Schedule.IsDue(Settings(), new(), now)); // none yet
        Assert.False(Schedule.IsDue(Settings(folder: null), new(), now));
        Assert.False(Schedule.IsDue(Settings(), new(At("2026-12-22 03:01")), now));
        Assert.True(Schedule.IsDue(Settings(), new(At("2026-12-19 03:01")), now)); // the computer was off
        Assert.True(Schedule.IsDue(Settings(), new(At("2031-01-01 00:00")), now)); // a clock that was wrong
        Assert.False(Schedule.IsDue(Settings(paused: true), new(), now));
        var asked = new DateTimeOffset(2026, 12, 22, 19, 0, 0, TimeSpan.Zero);
        Assert.True(Schedule.IsDue(Settings(paused: true, asked: asked), new(At("2026-12-22 20:59"), asked.AddDays(-1)), now));
        Assert.False(Schedule.IsDue(Settings(asked: asked), new(At("2026-12-22 20:59"), asked), now));
    }

    [Fact]
    public void Retention_keeps_the_newest_and_one_a_month_and_never_fewer_than_three()
    {
        var now = At("2026-12-22 21:00");
        var daily = Enumerable.Range(0, 400).Select(i => (Name: $"c{i:000}", At: now.Date.AddDays(-i).AddHours(3))).ToList();
        var left = daily.Select(c => c.Name).Except(Retention.ToDelete(daily, 14, 12, now)).ToHashSet();
        Assert.Superset(Enumerable.Range(0, 14).Select(i => $"c{i:000}").ToHashSet(), left);
        // November 2026 back to December 2025: the last day of each.
        var monthly = daily.Where(c => c.At.AddDays(1).Day == 1 && c.At >= At("2025-12-01 00:00")).Select(c => c.Name).ToList();
        Assert.Equal(12, monthly.Count);
        Assert.Equal(14 + 12, left.Count);
        Assert.Superset(monthly.ToHashSet(), left);

        // A server that was taken over can ask for anything: three stay.
        foreach (var (last, months) in new[] { (0, 0), (-5, -5), (1, 0), (int.MinValue, int.MinValue) })
            Assert.Equal(["c000", "c001", "c002"], daily.Select(c => c.Name).Except(Retention.ToDelete(daily, last, months, now)).Order());
        Assert.Empty(Retention.ToDelete(daily.Take(3), 0, 0, now));
        Assert.Empty(Retention.ToDelete(daily, int.MaxValue, int.MaxValue, now));
    }

    private static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static MemoryStream Bytes(string s) => new(Encoding.UTF8.GetBytes(s));

    [Fact]
    public async Task Only_complete_copies_get_a_name_and_only_own_ones_are_deleted()
    {
        var store = new CopyStore(_dir, "0123abcd");
        store.Open();
        // Things that must survive whatever happens: the person's files, another program's copies, and near misses.
        var others = new[] { "tax 2025.pdf", "ctrack-data-99999999-20200101-030000.zip", "ctrack-data-0123abcd-20200101-030000.zip.txt", "ctrack-data-0123abcd-2020.zip", "xctrack-data-0123abcd-20200101-030000.zip" };
        foreach (var f in others) File.WriteAllText(Path.Combine(store.Folder, f), "keep");
        File.WriteAllText(Path.Combine(_dir, "ctrack-data-0123abcd-20200101-030000.zip"), "outside");

        var start = At("2026-12-01 03:00");
        for (var i = 0; i < 6; i++) Assert.Equal(4, await store.SaveAsync(Bytes("copy"), 4, Sha("copy"), false, start.AddDays(i), default));
        Assert.Equal(3, store.Tidy(0, 0, start.AddDays(6)));
        Assert.Equal(["20261204", "20261205", "20261206"], store.Copies().Select(c => c.At.ToString("yyyyMMdd")).Order());
        Assert.All(others, f => Assert.Equal("keep", File.ReadAllText(Path.Combine(store.Folder, f))));
        Assert.True(File.Exists(Path.Combine(_dir, "ctrack-data-0123abcd-20200101-030000.zip")));

        // Damaged, cut off, empty, or no room: a reason, and nothing left behind or lost.
        var before = Directory.GetFiles(store.Folder).Order().ToList();
        async Task FailsAsync(string reason, Func<Task> work)
        {
            Assert.Equal(reason, (await Assert.ThrowsAsync<BackupFailedException>(work)).Reason);
            Assert.Equal(before, Directory.GetFiles(store.Folder).Order());
        }
        var day = start.AddDays(9);
        await FailsAsync("checksum", () => store.SaveAsync(Bytes("copy"), 4, Sha("other"), false, day, default));
        await FailsAsync("checksum", () => store.SaveAsync(Bytes("cop"), 4, Sha("cop"), false, day, default));
        await FailsAsync("checksum", () => store.SaveAsync(Bytes(""), 0, Sha(""), false, day, default));
        await FailsAsync("network", () => store.SaveAsync(new SilentStream(), null, Sha("copy"), false, day, default, TimeSpan.FromMilliseconds(100)));
        await FailsAsync("space", () => new CopyStore(_dir, "0123abcd", _ => 50_000_000).SaveAsync(Bytes("copy"), 4, Sha("copy"), false, day, default));
        await FailsAsync("folder", () => store.SaveAsync(Bytes("copy"), 4, Sha("copy"), false, start.AddDays(5), default)); // never over an existing one

        // A missing chosen folder (a drive that isn't connected) is not made.
        Assert.Equal("folder", Assert.Throws<BackupFailedException>(() => new CopyStore(Path.Combine(_dir, "usb"), "0123abcd").Open()).Reason);
        Assert.False(Directory.Exists(Path.Combine(_dir, "usb")));
        if (OperatingSystem.IsWindows()) return;
        var linked = Directory.CreateDirectory(Path.Combine(_dir, "linked")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(linked, CopyStore.FolderName), store.Folder);
        Assert.Equal("folder", Assert.Throws<BackupFailedException>(() => new CopyStore(linked, "0123abcd").Open()).Reason);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(store.Folder, store.Copies()[0].Name)));
    }

    private sealed class SilentStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
    }

    /// <summary>The program against the real API: paired, told where, copies made, kept and reported; then cut off.</summary>
    [Fact]
    public async Task Program_and_server_work_together()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var ana = await api.UserAsync("ana");
        var a = api.As(ana);
        await a.PostJsonAsync("/api/accounts", new { name = "Everyday" });
        var code = (await a.PostJsonAsync("/api/backups/pairing", new { name = "PC" })).GetProperty("code").GetString()!;
        BackupClient Client(string? token) => new(api.CreateClient(), token);
        var token = await Client(null).PairAsync(code, "PC", default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Client(null).PairAsync(code, "PC", default));
        var config = new BackupConfig { ServerUrl = "x", Token = token, Mark = "0123abcd" };
        var home = Directory.CreateDirectory(Path.Combine(_dir, "home")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_dir, "mapa č ž")).FullName;
        var now = At("2026-12-22 21:00");
        var log = new StringWriter();
        BackupRunner Runner() => new(Client(token), config, home, log, () => now);
        var id = (await a.GetJsonAsync("/api/backups")).EnumerateArray().Single().Id();
        Task SetAsync(string folder, bool paused = false) => a.PutAsJsonAsync($"/api/backups/{id}",
            new { name = "PC", folder, every = "day", weekday = 1, monthDay = 1, at = "03:00", keepLast = 3, keepMonths = 0, paused });
        async Task<System.Text.Json.JsonElement> ShownAsync() => (await a.GetJsonAsync("/api/backups")).EnumerateArray().Single();

        var runner = Runner();
        Assert.False(await runner.RoundAsync(default)); // no folder yet
        await SetAsync(target);
        Assert.True(await runner.RoundAsync(default));
        Assert.False(await runner.RoundAsync(default));
        Assert.False(await Runner().RoundAsync(default)); // remembered over a restart
        var file = Assert.Single(Directory.GetFiles(Path.Combine(target, CopyStore.FolderName)));
        using (var zip = System.IO.Compression.ZipFile.OpenRead(file)) Assert.NotNull(zip.GetEntry("restore/accounts.jsonl"));
        Assert.Equal(new FileInfo(file).Length, (await ShownAsync()).GetProperty("lastGoodBytes").GetInt64());

        // Five days later three are left.
        for (var i = 0; i < 5; i++) { now = now.AddDays(1); Assert.True(await runner.RoundAsync(default)); }
        Assert.Equal(3, Directory.GetFiles(Path.Combine(target, CopyStore.FolderName)).Length);
        Assert.Equal(3, (await ShownAsync()).GetProperty("copies").GetInt32());

        // "Back up now", also while paused, and once.
        await SetAsync(target, paused: true);
        await a.PostAsJsonAsync($"/api/backups/{id}/now", new { });
        now = now.AddMinutes(1);
        Assert.True(await runner.RoundAsync(default));
        Assert.False(await runner.RoundAsync(default));

        // The drive is gone: told once, tried again after a while, and it goes on when it is back.
        await SetAsync(Path.Combine(_dir, "usb"));
        now = now.AddDays(1);
        Assert.False(await runner.RoundAsync(default));
        Assert.False(await runner.RoundAsync(default));
        var runs = (await ShownAsync()).GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("error").GetString()).ToList();
        Assert.Equal("folder", runs[0]);
        Assert.Null(runs[1]);
        Directory.CreateDirectory(Path.Combine(_dir, "usb"));
        now = now.AddMinutes(16);
        Assert.True(await runner.RoundAsync(default));

        await a.PostAsJsonAsync($"/api/backups/{id}/revoke", new { });
        await Assert.ThrowsAsync<TokenRefusedException>(() => runner.RoundAsync(default));
        Assert.DoesNotContain("Everyday", log.ToString());
        Assert.DoesNotContain(token, log.ToString());
    }

    [Fact]
    public void Settings_file_keeps_the_mark_and_the_token_private()
    {
        var config = BackupConfig.Load(_dir);
        (config.ServerUrl, config.Token) = ("https://x", "secret");
        config.Save(_dir);
        Assert.Equal(config.Mark, BackupConfig.Load(_dir).Mark);
        Assert.Equal([BackupConfig.FileName], Directory.GetFiles(_dir).Select(Path.GetFileName));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, BackupConfig.FileName)));
        new BackupState(At("2026-12-22 21:00")).Save(_dir);
        Assert.Equal(At("2026-12-22 21:00"), BackupState.Load(_dir).LastGood);
        File.WriteAllText(Path.Combine(_dir, BackupState.FileName), "{ hal");
        Assert.Null(BackupState.Load(_dir).LastGood);
    }

    [Fact]
    public void Service_may_write_to_the_backup_folder_and_not_to_its_settings()
    {
        var windows = new WindowsServiceManager(systemDirectory: @"C:\Windows\System32", spec: ServiceSpec.Backup, alsoWritable: @"D:\Safe č\cTrack backups");
        var lines = windows.InstallCommands(@"C:\p\ctrack-backup.exe", @"C:\p").Select(c => string.Join(' ', c.Arguments)).ToList();
        Assert.Contains(@"D:\Safe č\cTrack backups /grant NT SERVICE\ctrack-backup:(OI)(CI)M", lines);
        Assert.DoesNotContain(lines, l => l.Contains("backup.json") || l.Contains("agent"));
        Assert.All(windows.AllowCommands("", ""), c => Assert.StartsWith(@"D:\Safe č\", c.Arguments[0]));

        var linux = new SystemdServiceManager("ana", spec: ServiceSpec.Backup, alsoWritable: "/mnt/usb/cTrack backups");
        var commands = linux.InstallCommands("/home/ana/b/ctrack-backup", "/home/ana/b");
        Assert.Equal(["-d", "-o", "ana", "--", "/mnt/usb/cTrack backups"], commands[0].Arguments);
        var unit = commands.Single(c => c.FileContents is not null);
        Assert.Equal("/etc/systemd/system/ctrack-backup.service", unit.WriteFile);
        Assert.Contains("ReadWritePaths=\"-/mnt/usb/cTrack backups\"\n", unit.FileContents);
        Assert.Contains("\"-/home/ana/b/backup.json\"", unit.FileContents);
        Assert.Contains("User=ana\n", unit.FileContents);
    }
}
