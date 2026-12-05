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

    // The dashboard disables the button only while its own call runs; another browser tab, the CLI, or an MCP client can send
    // the command at the same time. A second reset would drop the database under the first one's rebuild, so the AppHost
    // runs one reset at a time and any other call fails straight away.
    var resetLock = new SemaphoreSlim(1, 1);

    api.WithCommand("reset-database", "Reset database",
        async context =>
        {
            if (!resetLock.Wait(0))
            {
                return CommandResults.Failure("A reset is already running. Wait for it to finish, then try again.");
            }

            try
            {
                return await ResetDatabaseAsync(context);
            }
            finally
            {
                resetLock.Release();
            }
        },
        new()
        {
            Description = "Drops the clinic database and re-runs the migration worker, which re-applies every migration and re-seeds the sample data.",
            ConfirmationMessage = "Drop the clinic database and rebuild it from migrations? Appointments booked since the last seed will be lost.",
            IconName = "DatabaseLightning",
            IsHighlighted = true,
            UpdateState = context => context.ResourceSnapshot.State?.Text == KnownResourceStates.Running
                ? ResourceCommandState.Enabled
                : ResourceCommandState.Disabled
        });

    // The API drops the database (dev-only endpoint) and answers 503 on its clinic routes until the database is back. The
    // migration worker is then started again to rebuild it, and the command succeeds only if that run exits with code 0.
    async Task<ExecuteCommandResult> ResetDatabaseAsync(ExecuteCommandContext context)
    {
        using var http = context.Services.GetRequiredService<IHttpClientFactory>().CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{api.GetEndpoint("http").Url}/dev/reset-database");
        request.Headers.Add("X-Reset-Key", resetKey);
        using var response = await http.SendAsync(request, context.CancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return CommandResults.Failure($"The API couldn't drop the database ({(int)response.StatusCode} {response.ReasonPhrase}).");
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
}

builder.Build().Run();
