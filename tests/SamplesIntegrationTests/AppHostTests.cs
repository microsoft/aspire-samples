// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SamplesIntegrationTests.Infrastructure;
using Xunit.Sdk;

namespace SamplesIntegrationTests;

public class AppHostTests(ITestOutputHelper testOutput)
{
    private static readonly TimeSpan BuildStopTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StartStopTimeout = TimeSpan.FromSeconds(120);

    [Fact]
    [Trait("AppHost", "VolumeMount.AppHost")]
    public async Task VolumeMountFileBasedAppHostBuildsResourceModel()
    {
        Assert.Contains("VolumeMount.AppHost.dll",
            GetSamplesAppHostAssemblyPaths().Select(Path.GetFileName));

        var appHost = await DistributedApplicationTestFactory.CreateAsync("VolumeMount.AppHost.dll", testOutput);
        await using var app = await appHost.BuildAsync().WaitAsync(BuildStopTimeout);

        var projects = appHost.Resources.OfType<DotnetProjectResource>().ToList();
        var migration = Assert.Single(projects, resource => resource.Name == "migration");
        Assert.EndsWith(Path.Combine("VolumeMount.MigrationService", "Program.cs"),
            migration.GetProjectMetadata().ProjectPath);

        var web = Assert.Single(projects, resource => resource.Name == "blazorweb");
        Assert.EndsWith(Path.Combine("VolumeMount.BlazorWeb", "VolumeMount.BlazorWeb.csproj"),
            web.GetProjectMetadata().ProjectPath);

        var mounts = appHost.Resources.SelectMany(resource => resource.Annotations.OfType<ContainerMountAnnotation>());
        Assert.Contains(mounts, mount => mount.Type == ContainerMountType.Volume && mount.Target == "/var/opt/mssql");
        Assert.Contains(mounts, mount => mount.Type == ContainerMountType.Volume && mount.Target == "/data");
    }

    [Fact]
    [Trait("AppHost", "OrleansVoting.AppHost")]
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
            await app.WaitForResourcesAsync(StartStopTimeout);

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
            await app.WaitForResourcesAsync(StartStopTimeout);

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

    public static IEnumerable<TheoryDataRow<string>> AppHostAssemblies()
    {
        // TestEndpointsReturnOk starts, waits for and stops the AppHost the same way before calling its endpoints,
        // so only AppHosts without endpoint tests need this test.
        var appHostsWithEndpoints = TestEndpoints().Select(row => row.Data.AppHost).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return GetSamplesAppHostAssemblyPaths()
            .Where(p => !appHostsWithEndpoints.Contains(Path.GetFileNameWithoutExtension(p)))
            .Select(p => new TheoryDataRow<string>(Path.GetRelativePath(AppContext.BaseDirectory, p))
                .WithTrait("AppHost", Path.GetFileNameWithoutExtension(p)));
    }

    // Each row carries an AppHost trait so CI's per-sample filter (see build/ci-plan.ps1) selects it.
    public static IEnumerable<TheoryDataRow<TestEndpoints>> TestEndpoints() =>
        EndpointsByAppHost().Select(endpoints => new TheoryDataRow<TestEndpoints>(endpoints).WithTrait("AppHost", endpoints.AppHost!));

    private static TestEndpoints[] EndpointsByAppHost() =>
        [
            new TestEndpoints("AspireShop.AppHost", new() {
                { "catalogservice", ["/alive", "/health", "/scalar", "/openapi/v1.json", "/api/v1/catalog/items/type/all"] },
                // Can't send non-gRPC requests over non-TLS connection to the BasketService unless client is manually configured to use HTTP/2
                //{ "basketservice", ["/alive", "/health"] },
                { "frontend", ["/alive", "/health", "/"] }
            }),
            new TestEndpoints("AspireJavaScript.AppHost", new() {
                { "shipmentsapi", ["/alive", "/health", "/api/shipments", "/api/shipments/CTS-48214101", "/scalar"] },
                { "angular", ["/"] },
                { "react", ["/"] },
                { "vue", ["/"] }
            }),
            new TestEndpoints("AspireWithPython.AppHost", new() {
                { "app", ["/health", "/api/products", "/api/inventory/TNT-2P-TRL", "/scalar"] },
                { "frontend", ["/"] }
            }),
            new TestEndpoints("ClientAppsIntegration.AppHost", new() {
                { "apiservice", ["/alive", "/health", "/weatherforecast"] }
            }),
            new TestEndpoints("ContainerBuild.AppHost", new() {
                { "ginapp", ["/health", "/flags", "/scalar", "/openapi.json"] }
            }),
            new TestEndpoints("DatabaseContainers.AppHost", new() {
                { "apiservice", ["/alive", "/health", "/products", "/products/1", "/customers", "/customers/1", "/orders", "/orders/1", "/products/1/reviews", "/scalar", "/openapi/v1.json"] }
            }),
            new TestEndpoints("DatabaseMigrations.AppHost", new() {
                { "api", ["/alive", "/health", "/api/clinicians", "/api/appointments", "/openapi/v1.json"] }
            })
            {
                WaitForResources = [new("migration", KnownResourceStates.Finished)]
            },
            new TestEndpoints("HealthChecksUI.AppHost", new() {
                { "apiservice", ["/alive", "/health", "/api/status", "/api/payments", "/scalar", "/openapi/v1.json"] },
                { "webfrontend", ["/alive", "/health", "/", "/payments"] },
                { "healthchecksui", ["/"] }
            }),
            new TestEndpoints("MetricsApp.AppHost", new() {
                { "app", ["/alive", "/health", "/scalar", "/openapi/v1.json", "/api/catalog", "/api/orders/overview"] },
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
            new TestEndpoints("Lumina.AppHost", new() {
                { "api", ["/alive", "/health", "/api/images", "/openapi/v1.json", "/scalar"] },
                { "frontend", ["/"] }
            }),
        ];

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
        WaitForResources = JsonSerializer.Deserialize<List<ResourceWait>>(info.GetValue<string>(nameof(WaitForResources)) ?? "null");
        ResourceEndpoints = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(info.GetValue<string>(nameof(ResourceEndpoints)) ?? "null");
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
