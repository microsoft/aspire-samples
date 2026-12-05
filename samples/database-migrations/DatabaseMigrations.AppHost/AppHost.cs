using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;

var builder = DistributedApplication.CreateBuilder(args);

var sqlserver = builder.AddSqlServer("sqlserver")
    .WithDataVolume()
    .WithLifetime(ContainerLifetime.Persistent);

var clinicDb = sqlserver.AddDatabase("clinicdb");

// Creates the database if needed, applies EF Core migrations, seeds data, then exits ("Finished" in the dashboard).
// It waits for the server rather than the database so it can recreate a dropped database (see "Reset database").
var migrationService = builder.AddDotnetProject("migration", "../DatabaseMigrations.MigrationService/DatabaseMigrations.MigrationService.csproj")
    .WithReference(clinicDb)
    .WaitFor(sqlserver);

// The API only starts once the migration worker has completed successfully
var api = builder.AddDotnetProject("api", "../DatabaseMigrations.ApiService/DatabaseMigrations.ApiService.csproj")
    .WithReference(clinicDb)
    .WaitForCompletion(migrationService)
    .WithHttpHealthCheck("/health")
    .WithUrls(context =>
    {
        // Surface the API reference (mapped in Development only) and keep the raw endpoint URLs on the details page
        foreach (var url in context.Urls)
        {
            url.DisplayLocation = UrlDisplayLocation.DetailsOnly;
        }

        var endpoint = context.GetEndpoint("https") is { Exists: true } https ? https : context.GetEndpoint("http");
        context.Urls.Add(new() { Url = "/scalar", DisplayText = "API reference (Scalar)", Endpoint = endpoint });
        context.Urls.Add(new() { Url = "/openapi/v1.json", DisplayText = "OpenAPI JSON", Endpoint = endpoint });
    });

if (builder.ExecutionContext.IsRunMode)
{
    // A key generated for each run: the API maps the reset endpoint only when it has a key, and only this command sends it
    var resetKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    api.WithEnvironment("RESET_DATABASE_KEY", resetKey);

    // The API drops the database (dev-only endpoint), then the command restarts the migration worker to rebuild it and
    // waits for that run to finish
    api.WithHttpCommand("/dev/reset-database", "Reset database", commandName: "reset-database", commandOptions: new()
    {
        Description = "Drops the clinic database and re-runs the migration worker, which re-applies every migration and re-seeds the sample data.",
        ConfirmationMessage = "Drop the clinic database and rebuild it from migrations? Appointments booked since the last seed will be lost.",
        IconName = "DatabaseLightning",
        IsHighlighted = true,
        PrepareRequest = context =>
        {
            context.Request.Headers.Add("X-Reset-Key", resetKey);
            return Task.CompletedTask;
        },
        GetCommandResult = async context =>
        {
            if (!context.Response.IsSuccessStatusCode)
            {
                return CommandResults.Failure($"The API couldn't drop the database ({(int)context.Response.StatusCode} {context.Response.ReasonPhrase}).");
            }

            var commands = context.Services.GetRequiredService<ResourceCommandService>();
            var started = await commands.ExecuteCommandAsync(migrationService.Resource, KnownResourceCommands.StartCommand, context.CancellationToken);
            if (!started.Success)
            {
                return CommandResults.Failure($"The database was dropped, but the migration worker didn't start ({started.Message}). Run Reset database again to retry.");
            }

            // Starting the worker only launches it; wait for this run to stop and check its exit code
            var notifications = context.Services.GetRequiredService<ResourceNotificationService>();
            var stopped = await notifications.WaitForResourceAsync(
                migrationService.Resource.Name,
                e => KnownResourceStates.TerminalStates.Contains(e.Snapshot.State?.Text),
                context.CancellationToken);

            return stopped.Snapshot.ExitCode == 0
                ? CommandResults.Success()
                : CommandResults.Failure($"The migration worker stopped with exit code {stopped.Snapshot.ExitCode?.ToString() ?? "unknown"} before the database was rebuilt. Check its logs, then run Reset database again.");
        }
    });
}

builder.Build().Run();
