// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Reflection;

namespace SamplesIntegrationTests;

/// <summary>
/// CI runs each sample's tests in its own job, filtered to that sample (see build/ci-plan.ps1). A test
/// that no filter matches would never run anywhere, so every test must be mapped to a sample or marked
/// as a unit test, which every job runs.
/// </summary>
public class TestCoverageTests
{
    // Theories whose rows are AppHosts; each row carries the AppHost trait that the per-sample filter matches.
    private static readonly HashSet<string> s_appHostMemberData = new(StringComparer.Ordinal)
    {
        nameof(AppHostTests.AppHostAssemblies),
        nameof(AppHostTests.TestEndpoints),
    };

    [Fact]
    [Trait("Category", "Unit")]
    public void EveryTestIsMappedToASampleOrMarkedAsUnit()
    {
        var unmapped = typeof(TestCoverageTests).Assembly.GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => method.GetCustomAttributes<FactAttribute>().Any())
            .Where(method => !IsMapped(method))
            .Select(method => $"{method.DeclaringType!.Name}.{method.Name}")
            .ToList();

        Assert.True(unmapped.Count == 0,
            $"These tests wouldn't run in any per-sample CI job. Add [Trait(\"AppHost\", \"<AssemblyName>\")] " +
            $"or [Trait(\"Category\", \"Unit\")] (no other Category value is run), or feed the theory from an AppHost member data source: {string.Join(", ", unmapped)}");
    }

    private static bool IsMapped(MethodInfo method) =>
        method.GetCustomAttributesData().Any(data =>
            data.AttributeType == typeof(TraitAttribute) &&
            (data.ConstructorArguments[0].Value, data.ConstructorArguments[1].Value) is ("AppHost", string { Length: > 0 }) or ("Category", "Unit")) ||
        method.GetCustomAttributes<MemberDataAttribute>().Any(data => s_appHostMemberData.Contains(data.MemberName));
}
