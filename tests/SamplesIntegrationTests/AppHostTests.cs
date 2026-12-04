// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SamplesIntegrationTests.Infrastructure;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace SamplesIntegrationTests;

public class AppHostTests(ITestOutputHelper testOutput)
{
    private static readonly TimeSpan BuildStopTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StartStopTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    public async Task FileBasedOrleansAppHostResolvesServiceProject()
    {
        var appHost = await DistributedApplicationTestFactory.CreateAsync("OrleansVoting.AppHost.dll", testOutput);
        await using var app = await appHost.BuildAsync().WaitAsync(BuildStopTimeout);

        var boxOffice = Assert.Single(appHost.Resources.OfType<DotnetProjectResource>());
        var projectPath = boxOffice.GetProjectMetadata().ProjectPath;
        Assert.True(File.Exists(projectPath), $"Box office project was not found at {projectPath}.");
    }

    [Theory]
    [MemberData(nameof(AppHostAssemblies))]
    public async Task AppHostRunsCleanly(string appHostPath)
    {
        var appHost = await DistributedApplicationTestFactory.CreateAsync(appHostPath, testOutput);
        await using var app = await appHost.BuildAsync().WaitAsync(BuildStopTimeout);
        Exception? testException = null;

        try
        {
            await app.StartAsync().WaitAsync(StartStopTimeout);
            await app.WaitForResourcesAsync().WaitAsync(StartStopTimeout);

            //app.EnsureNoErrorsLogged();
        }
        catch (Exception ex)
        {
            testException = ex;
            throw;
        }
        finally
        {
            var stopException = await StopAndCleanupAsync(app);
            if (testException is null && stopException is not null)
            {
                ExceptionDispatchInfo.Capture(stopException).Throw();
            }
        }
    }

    [Theory]
    [MemberData(nameof(TestEndpoints))]
    public async Task TestEndpointsReturnOk(TestEndpoints testEndpoints)
    {
        var appHostName = testEndpoints.AppHost!;
        var resourceEndpoints = testEndpoints.ResourceEndpoints!;

        var appHostPath = $"{appHostName}.dll";
        var appHost = await DistributedApplicationTestFactory.CreateAsync(appHostPath, testOutput);
        var projects = appHost.Resources.OfType<DotnetProjectResource>();
        await using var app = await appHost.BuildAsync().WaitAsync(BuildStopTimeout);
        Exception? testException = null;

        try
        {
            await app.StartAsync().WaitAsync(StartStopTimeout);
            await app.WaitForResourcesAsync().WaitAsync(StartStopTimeout);

            if (testEndpoints.WaitForResources?.Count > 0)
            {
                // Wait until each resource transitions to the required state
                var timeout = TimeSpan.FromMinutes(5);
                foreach (var (ResourceName, TargetState) in testEndpoints.WaitForResources)
                {
                    await app.WaitForResource(ResourceName, TargetState).WaitAsync(timeout);
                }
            }

            foreach (var resource in resourceEndpoints.Keys)
            {
                var endpoints = resourceEndpoints[resource];

                if (endpoints.Count == 0)
                {
                    // No test endpoints so ignore this resource
                    continue;
                }

                HttpResponseMessage? response = null;

                using var client = app.CreateHttpClient(resource, null, clientBuilder =>
                {
                    clientBuilder
                        .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
                        .AddStandardResilienceHandler(resilience =>
                        {
                            resilience.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(120);
                            resilience.AttemptTimeout.Timeout = TimeSpan.FromSeconds(60);
                            resilience.Retry.MaxRetryAttempts = 30;
                            resilience.CircuitBreaker.SamplingDuration = resilience.AttemptTimeout.Timeout * 2;
                        });
                });

                foreach (var path in endpoints)
                {
                    if (string.Equals("/ApplyDatabaseMigrations", path, StringComparison.OrdinalIgnoreCase)
                        && projects.FirstOrDefault(p => string.Equals(p.Name, resource, StringComparison.OrdinalIgnoreCase)) is { } project)
                    {
                        await app.TryApplyEfMigrationsAsync(project);
                        continue;
                    }

                    testOutput.WriteLine($"Calling endpoint '{client.BaseAddress}{path.TrimStart('/')} for resource '{resource}' in app '{Path.GetFileNameWithoutExtension(appHostPath)}'");
                    try
                    {
                        response = await client.GetAsync(path);
                    }
                    catch (Exception e)
                    {
                        throw new XunitException($"Failed calling endpoint '{client.BaseAddress}{path.TrimStart('/')} for resource '{resource}' in app '{Path.GetFileNameWithoutExtension(appHostPath)}'", e);
                    }

                    Assert.True(HttpStatusCode.OK == response.StatusCode, $"Endpoint '{client.BaseAddress}{path.TrimStart('/')}' for resource '{resource}' in app '{Path.GetFileNameWithoutExtension(appHostPath)}' returned status code {response.StatusCode}");
                }
            }

            //app.EnsureNoErrorsLogged();
        }
        catch (Exception ex)
        {
            testException = ex;
            throw;
        }
        finally
        {
            var stopException = await StopAndCleanupAsync(app);
            if (testException is null && stopException is not null)
            {
                ExceptionDispatchInfo.Capture(stopException).Throw();
            }
        }
    }

    private async Task<Exception?> StopAndCleanupAsync(DistributedApplication app)
    {
        Exception? stopException = null;
        try
        {
            await app.StopAsync().WaitAsync(BuildStopTimeout);
        }
        catch (Exception ex)
        {
            stopException = ex;
            testOutput.WriteLine($"Failed stopping app '{app.Services.GetRequiredService<IHostEnvironment>().ApplicationName}': {ex.Message}");
        }

        try
        {
            await app.CleanupRandomizedVolumesAsync(message => testOutput.WriteLine(message));
        }
        catch (Exception ex)
        {
            testOutput.WriteLine($"Failed cleaning randomized docker volumes: {ex.Message}");
        }

        return stopException;
    }

    public static TheoryData<string> AppHostAssemblies()
    {
        var appHostAssemblies = GetSamplesAppHostAssemblyPaths();
        var theoryData = new TheoryData<string, bool>();
        return [.. appHostAssemblies.Select(p => Path.GetRelativePath(AppContext.BaseDirectory, p))];
    }

    public static TheoryData<TestEndpoints> TestEndpoints() =>
        new([
            new TestEndpoints("AspireShop.AppHost", new() {
                { "catalogdbmanager", ["/alive", "/health"] },
                { "catalogservice", ["/alive", "/health"] },
                // Can't send non-gRPC requests over non-TLS connection to the BasketService unless client is manually configured to use HTTP/2
                //{ "basketservice", ["/alive", "/health"] },
                { "frontend", ["/alive", "/health", "/"] }
            }),
            new TestEndpoints("AspireJavaScript.AppHost", new() {
                { "weatherapi", ["/alive", "/health", "/api/weatherforecast", "/scalar"] },
                { "angular", ["/"] },
                { "react", ["/"] },
                { "vue", ["/"] }
            }),
            // Can't reference this AppHost directly as it's a file-based app now
            //new TestEndpoints("AspireWithPython.AppHost", new() {
            //    { "instrumented-python-app", ["/"] }
            //}),
            new TestEndpoints("ClientAppsIntegration.AppHost", new() {
                { "apiservice", ["/alive", "/health", "/weatherforecast"] }
            }),
            // Can't reference this AppHost directly as it's a file-based app now
            //new TestEndpoints("ContainerBuild.AppHost", new() {
            //    { "ginapp", ["/"] }
            //}),
            new TestEndpoints("DatabaseContainers.AppHost", new() {
                { "apiservice", ["/alive", "/health", "/todos", "/todos/1", "/catalog", "/catalog/1", "/addressbook", "/addressbook/1", "/scalar"] }
            }),
            new TestEndpoints("DatabaseMigrations.AppHost", new() {
                { "api", ["/alive", "/health", "/"] }
            })
            {
                WaitForResources = [new("migration", KnownResourceStates.Finished)]
            },
            new TestEndpoints("HealthChecksUI.AppHost", new() {
                { "apiservice", ["/alive", "/health", "/weatherforecast"] },
                { "webfrontend", ["/alive", "/health", "/", "/weather"] },
                { "healthchecksui", ["/"] }
            }),
            new TestEndpoints("MetricsApp.AppHost", new() {
                { "app", ["/alive", "/health", "/swagger"] },
                { "grafana", ["/"] }
            }),
            new TestEndpoints("OrleansVoting.AppHost", new() {
                { "boxoffice", ["/alive", "/health", "/", "/events/midnight-arcade-seattle", "/api/events", "/api/events/midnight-arcade-seattle", "/scalar", "/openapi/v1.json"] }
            }),
            new TestEndpoints("VolumeMount.AppHost", new() {
                { "blazorweb", ["/alive", "/health", "/"] }
            })
            {
                WaitForResources = [new("migration", KnownResourceStates.Finished)]
            },
            new TestEndpoints("ImageGallery.AppHost", new() {
                { "frontend", ["/alive", "/health", "/"] }
            }),
        ]);

    private static IEnumerable<string> GetSamplesAppHostAssemblyPaths()
    {
        // Project references and BuildFileBasedAppHosts place the sample AppHost assemblies in the base directory.
        return Directory.GetFiles(AppContext.BaseDirectory, "*.AppHost.dll")
            .Where(fileName => !fileName.EndsWith("Aspire.Hosting.AppHost.dll", StringComparison.OrdinalIgnoreCase));
    }
}

public class TestEndpoints : IXunitSerializable
{
    // Required for deserialization
    public TestEndpoints() { }

    public TestEndpoints(string appHost, Dictionary<string, List<string>> resourceEndpoints)
    {
        AppHost = appHost;
        ResourceEndpoints = resourceEndpoints;
    }

    public string? AppHost { get; set; }

    public List<ResourceWait>? WaitForResources { get; set; }

    public Dictionary<string, List<string>>? ResourceEndpoints { get; set; }

    public void Deserialize(IXunitSerializationInfo info)
    {
        AppHost = info.GetValue<string>(nameof(AppHost));
        WaitForResources = JsonSerializer.Deserialize<List<ResourceWait>>(info.GetValue<string>(nameof(WaitForResources)));
        ResourceEndpoints = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(info.GetValue<string>(nameof(ResourceEndpoints)));
    }

    public void Serialize(IXunitSerializationInfo info)
    {
        info.AddValue(nameof(AppHost), AppHost);
        info.AddValue(nameof(WaitForResources), JsonSerializer.Serialize(WaitForResources));
        info.AddValue(nameof(ResourceEndpoints), JsonSerializer.Serialize(ResourceEndpoints));
    }

    public override string? ToString() => $"{AppHost} ({ResourceEndpoints?.Count ?? 0} resources)";

    public class ResourceWait(string resourceName, string targetState)
    {
        public string ResourceName { get; } = resourceName;

        public string TargetState { get; } = targetState;

        public void Deconstruct(out string resourceName, out string targetState)
        {
            resourceName = ResourceName;
            targetState = TargetState;
        }
    }
}
