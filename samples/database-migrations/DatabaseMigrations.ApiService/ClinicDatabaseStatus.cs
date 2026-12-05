using System.Data.Common;
using DatabaseMigrations.ApiModel;
using Microsoft.EntityFrameworkCore;

namespace DatabaseMigrations.ApiService;

/// <summary>
/// Tracks whether the clinic database is ready for requests. The AppHost starts the API after the migration worker finishes,
/// but Reset database drops the database while the API keeps running, and the API can also be started on its own. The clinic
/// routes check this first and return 503 until the worker has created, migrated, and seeded the database.
/// </summary>
public sealed class ClinicDatabaseStatus
{
    private readonly Lock _lock = new();
    private bool _ready;
    private int _dropsInProgress;
    private int _generation;

    /// <summary>
    /// Called before the database is dropped. Until <see cref="EndDrop"/>, clinic requests get 503 without checking the
    /// database, because the old one still has its seed data and would look ready.
    /// </summary>
    public void BeginDrop()
    {
        lock (_lock)
        {
            _ready = false;
            _dropsInProgress++;
            _generation++;
        }
    }

    /// <summary>
    /// Called when the drop has finished, or failed. Checks resume: they report ready once the migration worker has rebuilt
    /// and seeded the database, or straight away if the drop failed and the old database is still there.
    /// </summary>
    public void EndDrop()
    {
        lock (_lock)
        {
            _dropsInProgress--;
        }
    }

    public async Task<bool> IsReadyAsync(ClinicDbContext db, CancellationToken cancellationToken)
    {
        int generation;
        lock (_lock)
        {
            if (_ready)
            {
                return true;
            }

            if (_dropsInProgress > 0)
            {
                return false;
            }

            generation = _generation;
        }

        // The worker seeds in one transaction after it has applied every migration, so seeded clinicians mean it has finished.
        // CanConnectAsync returns false for a missing database instead of retrying, as queries do.
        bool ready;
        try
        {
            ready = await db.Database.CanConnectAsync(cancellationToken) && await db.Clinicians.AnyAsync(cancellationToken);
        }
        catch (DbException)
        {
            // The database exists, but the worker hasn't created the tables yet
            ready = false;
        }

        lock (_lock)
        {
            // A drop that started while this check ran wins: the check may have seen the old database
            if (ready && generation == _generation)
            {
                _ready = true;
            }

            return _ready;
        }
    }
}
