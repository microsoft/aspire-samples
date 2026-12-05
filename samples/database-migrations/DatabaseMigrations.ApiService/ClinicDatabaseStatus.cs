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
    private int _resets;

    /// <summary>Called before the database is dropped, so clinic requests get 503 until it has been rebuilt.</summary>
    public void MarkRebuilding()
    {
        lock (_lock)
        {
            _ready = false;
            _resets++;
        }
    }

    public async Task<bool> IsReadyAsync(ClinicDbContext db, CancellationToken cancellationToken)
    {
        int resets;
        lock (_lock)
        {
            if (_ready)
            {
                return true;
            }

            resets = _resets;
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
            // A reset that started while this check ran wins
            if (ready && resets == _resets)
            {
                _ready = true;
            }

            return _ready;
        }
    }
}
