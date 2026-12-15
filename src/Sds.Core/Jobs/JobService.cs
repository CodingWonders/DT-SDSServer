using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sds.Data;
using Sds.Data.Entities;

namespace Sds.Core.Jobs;

/// <summary>Handle given to a running job so it can report progress.</summary>
/// <remarks>
/// Reports only update in memory state; <see cref="JobRunner"/> saves the latest state to the
/// database about once a second, so calling <see cref="Report"/> often is cheap and the last
/// value reported is never lost.
/// </remarks>
public sealed class JobContext
{
    private readonly object _gate = new();
    private int _percent;
    private string? _stage;
    private long _version;

    internal JobContext(Guid id)
    {
        Id = id;
    }

    /// <summary>Job id.</summary>
    public Guid Id { get; }

    /// <summary>
    /// Reports progress (0 to 100). Progress never goes backwards: a lower value than one
    /// already reported is ignored, so sub operations that restart their own counter (for
    /// example the metadata pass after a resource export) do not make the bar jump back.
    /// </summary>
    public void Report(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        lock (_gate)
        {
            if (percent > _percent)
            {
                _percent = percent;
                _version++;
            }
        }
    }

    /// <summary>Sets the current stage, a short text such as "Exporting image 2 of 3".</summary>
    public void SetStage(string? stage)
    {
        if (stage is { Length: > 200 })
        {
            stage = stage[..200];
        }

        lock (_gate)
        {
            if (!string.Equals(stage, _stage, StringComparison.Ordinal))
            {
                _stage = stage;
                _version++;
            }
        }
    }

    /// <summary>Progress sink usable with wimgapi wrappers.</summary>
    public IProgress<int> Progress => new Imaging.InlineProgress<int>(Report);

    /// <summary>
    /// Progress sink that maps 0 to 100 onto the range <paramref name="from"/> to
    /// <paramref name="to"/> of the job, for jobs made of several steps.
    /// </summary>
    public IProgress<int> Range(int from, int to) =>
        new Imaging.InlineProgress<int>(p => Report(from + (Math.Clamp(p, 0, 100) * (to - from) / 100)));

    /// <summary>Returns the current state and a version that changes whenever the state changes.</summary>
    internal (int Percent, string? Stage, long Version) Snapshot()
    {
        lock (_gate)
        {
            return (_percent, _stage, _version);
        }
    }
}

/// <summary>
/// Queue of long running operations (image add, export, copy, compaction, driver import).
/// Jobs are recorded in the database so clients can poll GET /api/jobs/{id}; the work itself
/// is an in memory delegate executed by <see cref="JobRunner"/>.
/// </summary>
public sealed class JobService(IDbContextFactory<SdsDbContext> dbFactory, ILogger<JobService> logger)
{
    // Same shape as the API responses: camelCase names and enums as strings.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly Channel<(Guid Id, Func<JobContext, CancellationToken, Task<object?>> Work)> _channel =
        Channel.CreateUnbounded<(Guid, Func<JobContext, CancellationToken, Task<object?>>)>();

    /// <summary>Reader used by the runner.</summary>
    internal ChannelReader<(Guid Id, Func<JobContext, CancellationToken, Task<object?>> Work)> Reader => _channel.Reader;

    /// <summary>Records a job and queues its work.</summary>
    /// <param name="type">Job type, for example AddImage.</param>
    /// <param name="description">Human readable description.</param>
    /// <param name="requestedBy">User name.</param>
    /// <param name="work">The work; its return value is serialised as the job result.</param>
    /// <param name="ct">Cancellation of the request (not of the job).</param>
    public async Task<Job> EnqueueAsync(string type, string description, string? requestedBy, Func<JobContext, CancellationToken, Task<object?>> work, CancellationToken ct = default)
    {
        var job = new Job { Type = type, Description = description, RequestedBy = requestedBy };
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.Jobs.Add(job);
            await db.SaveChangesAsync(ct);
        }

        await _channel.Writer.WriteAsync((job.Id, work), ct);
        logger.LogInformation("Queued job {JobId} {Type}: {Description}", job.Id, type, description);
        return job;
    }

    /// <summary>Returns a job.</summary>
    public async Task<Job> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct)
            ?? throw new SdsNotFoundException($"Job {id} not found.");
    }

    /// <summary>Lists recent jobs, newest first.</summary>
    public async Task<List<Job>> ListAsync(int take, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Jobs.AsNoTracking().OrderByDescending(j => j.CreatedUtc).Take(Math.Clamp(take, 1, 1000)).ToListAsync(ct);
    }

    /// <summary>Marks jobs that were queued or running when the process stopped as failed.</summary>
    public async Task FailInterruptedJobsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Jobs.Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, JobStatus.Failed)
                .SetProperty(j => j.Error, "The server stopped before the job completed.")
                .SetProperty(j => j.CompletedUtc, DateTime.UtcNow), ct);
    }

    internal async Task UpdateAsync(Guid id, Action<Job> change)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var job = await db.Jobs.FirstAsync(j => j.Id == id);
        change(job);
        await db.SaveChangesAsync();
    }

    internal static string Serialize(object? result) => JsonSerializer.Serialize(result, Json);
}

/// <summary>Hosted service executing queued jobs with bounded parallelism.</summary>
public sealed class JobRunner(JobService jobs, IOptions<SdsOptions> options, ILogger<JobRunner> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // One reader loop per allowed concurrent job.
        var workers = Enumerable.Range(0, Math.Max(1, options.Value.MaxConcurrentJobs)).Select(_ => WorkerAsync(stoppingToken));
        await Task.WhenAll(workers);
    }

    private async Task WorkerAsync(CancellationToken stoppingToken)
    {
        await foreach (var (id, work) in jobs.Reader.ReadAllAsync(stoppingToken))
        {
            await jobs.UpdateAsync(id, j => { j.Status = JobStatus.Running; j.StartedUtc = DateTime.UtcNow; });

            // Progress is saved by a single loop, at most once a second and only when it
            // changed. Writes are therefore sequential (a stale value can never land after a
            // newer one) and the last value reported before a quiet period is still saved.
            var context = new JobContext(id);
            using var stopFlushing = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var flusher = FlushProgressAsync(id, context, stopFlushing.Token);

            object? result = null;
            Exception? failure = null;
            try
            {
                // Run on the thread pool: wimgapi calls are long and blocking.
                result = await Task.Run(() => work(context, stoppingToken), stoppingToken);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // Stop the flush loop before the final write so it cannot overwrite it.
            await stopFlushing.CancelAsync();
            await flusher;

            var stage = context.Snapshot().Stage;
            if (failure is null)
            {
                await jobs.UpdateAsync(id, j =>
                {
                    j.Status = JobStatus.Succeeded;
                    j.Progress = 100;
                    j.Stage = null;
                    j.ResultJson = JobService.Serialize(result);
                    j.CompletedUtc = DateTime.UtcNow;
                });
                logger.LogInformation("Job {JobId} succeeded", id);
            }
            else
            {
                // Keep the stage so the error says where the job stopped.
                logger.LogError(failure, "Job {JobId} failed{Stage}", id, stage is null ? "" : $" while {stage}");
                await jobs.UpdateAsync(id, j =>
                {
                    j.Status = JobStatus.Failed;
                    j.Stage = stage;
                    j.Error = failure.Message;
                    j.CompletedUtc = DateTime.UtcNow;
                });
            }
        }
    }

    private async Task FlushProgressAsync(Guid id, JobContext context, CancellationToken ct)
    {
        long saved = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var (percent, stage, version) = context.Snapshot();
                if (version == saved)
                {
                    continue;
                }

                try
                {
                    await jobs.UpdateAsync(id, j =>
                    {
                        j.Progress = percent;
                        j.Stage = stage;
                        j.ProgressUtc = DateTime.UtcNow;
                    });
                    saved = version;
                }
                catch (Exception ex)
                {
                    // A failed progress write must not fail the job; try again next tick.
                    logger.LogWarning(ex, "Could not save progress of job {JobId}", id);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
