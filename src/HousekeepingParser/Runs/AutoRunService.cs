using Dapper;
using HousekeepingParser.Accounts;
using HousekeepingParser.Core;
using HousekeepingParser.Data;
using HousekeepingParser.Operations;
using HousekeepingParser.Storage;
using Microsoft.Extensions.Logging;

namespace HousekeepingParser.Runs;

/// <summary>"started", "disabled", "empty", "already_ran" or "rejected".</summary>
public sealed record AutoRunOutcome(string Status, Guid? RunId, int Files);

public interface IAutoRunService
{
    /// <summary>Creates today's run from the inbox PDFs; the caller starts the orchestration.</summary>
    Task<AutoRunOutcome> CreateRunAsync(CancellationToken ct);
}

/// <summary>Q8: the 06:55 run reads the Opera PDFs from the inbox container, off unless the Director enables it.</summary>
public sealed class AutoRunService(IDbConnectionFactory db, IBlobStore blobs, IRunService runs, ISettingsService settings, IClock clock, ILogger<AutoRunService> log)
    : IAutoRunService
{
    public async Task<AutoRunOutcome> CreateRunAsync(CancellationToken ct)
    {
        if (!(await settings.GetAsync(ct)).AutoRun) return new("disabled", null, 0);
        var names = (await blobs.ListAsync(Containers.OperaInbox, ct))
            .Where(n => n.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)).Take(10).ToList();
        if (names.Count == 0)
        {
            log.LogWarning("Auto-run: no PDFs in the Opera inbox");
            return new("empty", null, 0);
        }

        var today = clock.Today();
        Guid systemId;
        await using (var c = await db.OpenAsync(ct))
        {
            // A manual run already covers today; leave the inbox for the next check.
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.phase1_run WHERE report_date = @today", new { today }) > 0)
            {
                log.LogInformation("Auto-run: today already has a run");
                return new("already_ran", null, names.Count);
            }
            systemId = await c.ExecuteScalarAsync<Guid>("SELECT user_id FROM dbo.app_user WHERE username = @name", new { name = UserAdminService.SystemUsername });
        }

        var files = new List<UploadedFile>();
        foreach (var n in names)
        {
            var bytes = await blobs.DownloadAsync(Containers.OperaInbox, n, ct);
            if (bytes.Length <= RunService.MaxPdfBytes) files.Add(new UploadedFile(Path.GetFileName(n), bytes));
        }

        var user = new CurrentUser(new AppUser(systemId, UserAdminService.SystemUsername, "Automatic morning run", Role.Operations), Guid.Empty);
        try
        {
            var runId = await runs.CreateAsync(user, files, [], ct);
            foreach (var n in names) await blobs.MoveAsync(Containers.OperaInbox, Containers.Archive, n, ct);
            log.LogInformation("Auto-run: run {RunId} created from {Files} PDFs", runId, files.Count);
            return new("started", runId, files.Count);
        }
        catch (BusinessRuleException ex)
        {
            // Wrong or incomplete files: park them so staff can upload by hand.
            foreach (var n in names) await blobs.MoveAsync(Containers.OperaInbox, Containers.Failed, n, ct);
            log.LogWarning("Auto-run: rejected ({Status})", ex.Status);
            return new("rejected", null, files.Count);
        }
    }
}
