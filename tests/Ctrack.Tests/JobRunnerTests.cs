using Ctrack.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

public sealed class JobRunnerTests
{
    private static JobRunner Runner(NpgsqlDataSource data) => new(data, Array.Empty<IJobHandler>(), NullLogger<JobRunner>.Instance);

    [Fact]
    public async Task A_worker_that_comes_back_late_cannot_touch_a_job_another_one_has_taken_over()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var db = await TestDatabase.CreateAsync();
        var super = db.ConnectionString("super");
        await using var data = NpgsqlDataSource.Create(db.ConnectionString("worker"));
        var (slow, other) = (Runner(data), Runner(data));
        await Q.Exec(super, null, "delete from app.jobs");
        await Q.Exec(super, null, "insert into app.jobs (kind) values ('ping')");
        Task<string> StateAsync() => Q.Scalar<string>(super, null, "select status || ' ' || attempts || ' ' || coalesce(last_error, '-') from app.jobs");

        var first = (await slow.ClaimAsync(default))!;
        Assert.Null(await other.ClaimAsync(default)); // it is being worked on
        await Q.Exec(super, null, "update app.jobs set locked_at = now() - interval '14 minutes'");
        Assert.True(await slow.RenewLeaseAsync(first, default));
        Assert.Null(await other.ClaimAsync(default));

        await Q.Exec(super, null, "update app.jobs set locked_at = now() - interval '16 minutes'");
        var second = (await other.ClaimAsync(default))!;
        Assert.Equal((first.Id, 2), (second.Id, second.Attempt));
        Assert.False(await slow.RenewLeaseAsync(first, default));
        Assert.False(await slow.FinishAsync(first, null, default));
        Assert.False(await slow.FinishAsync(first, "too late", default));
        Assert.Equal("running 2 -", await StateAsync());
        Assert.True(await other.FinishAsync(second, null, default));
        Assert.False(await slow.FinishAsync(first, "too late", default));
        Assert.Equal("done 2 -", await StateAsync());
    }

    [Fact]
    public async Task A_job_that_takes_the_worker_down_every_time_is_given_up()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var db = await TestDatabase.CreateAsync();
        var super = db.ConnectionString("super");
        await using var data = NpgsqlDataSource.Create(db.ConnectionString("worker"));
        await Q.Exec(super, null, "delete from app.jobs");
        await Q.Exec(super, null, "insert into app.jobs (kind, status, attempts, locked_at) values ('ping', 'running', 5, now() - interval '16 minutes')");
        Assert.Null(await Runner(data).ClaimAsync(default));
        Assert.Equal("failed", await Q.Scalar<string>(super, null, "select status from app.jobs"));
    }
}
