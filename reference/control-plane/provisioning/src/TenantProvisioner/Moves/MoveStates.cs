namespace TenantProvisioner.Moves;

/// <summary>What the provisioning Job does for a move, before and after its ordinary work.</summary>
public static class MoveStates
{
    /// <param name="accept">Closes the load of an accepted arrival (<see cref="Acceptance"/>).</param>
    /// <returns>False if the ordinary work has to be left out: the login is closed by a stop that is under way.</returns>
    public static async Task<bool> BeforeAsync(JobOptions options, IMoveEntryStore entries, StopPassword password, Func<Task> accept, Report report, CancellationToken ct)
    {
        if (options is { MoveState: MoveState.Departing, Stop: { } stop })
        {
            var entry = await entries.ReadAsync(ct);
            if (entry is { Password: not null } && entry.Stop == stop)
            {
                report.Verified.Add($"stop {stop} is under way: its entry is there, and the login is closed or about to be");
                return false;
            }
            if (entry is not null && entry.Stop < stop)
            {
                await password.ReopenAsync(entry.Stop, ct); // called off, and no Job came in between
                report.Changes.Add($"the password of stop {entry.Stop} taken back");
            }
        }
        else if (options is { Mode: JobMode.Provision, Stop: { } last })
        {
            await password.ReopenAsync(last, ct);
            report.Verified.Add($"the tenant's own password opens the database; no entry of stop {last}");
        }
        if (options.MoveState == MoveState.Accepted)
        {
            await accept();
        }
        return true;
    }

    public static async Task AfterAsync(JobOptions options, IMoveEntryStore entries, StopPassword password, Report report, CancellationToken ct)
    {
        if (options is { MoveState: MoveState.Departing, Stop: { } stop })
        {
            await password.BeginAsync(stop, ct);
            report.Verified.Add($"the entry of stop {stop} is there, without a password");
        }
        // The database is gone, which was seen with the tenant's own password: the one of the stop opens nothing any more.
        else if (options is { Mode: JobMode.Deprovision, Stop: not null })
        {
            await entries.DeleteAsync(ct);
            report.Verified.Add(await entries.ReadAsync(ct) is null ? "no entry of a stop" : throw new PostconditionException("the entry of the stop is still there"));
        }
    }
}
