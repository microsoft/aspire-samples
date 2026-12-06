#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Decides which samples CI validates, and what each one needs.

.DESCRIPTION
    Samples are self-contained, so a pull request only validates the samples it touches. Changes to
    shared inputs (CI workflow, build scripts, shared props, unknown paths) validate every sample, and
    documentation-only changes validate nothing. Pushes, scheduled runs and manual runs validate every
    sample unless -Samples narrows a manual run.

    Writes "linux" and "windows" JSON matrices (and "linux_count"/"windows_count") to $GITHUB_OUTPUT
    when it is set, and always prints them.

.PARAMETER BaseRef
    Commit the pull request is compared against. Omit to validate every sample.

.PARAMETER ChangedFiles
    Repository-relative changed paths, instead of computing them from -BaseRef.

.PARAMETER Samples
    Comma- or space-separated sample directory names that override change detection.
#>
param(
    [string] $BaseRef,
    [string[]] $ChangedFiles,
    [string] $Samples
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = (git rev-parse --show-toplevel).Trim()
Set-Location $repoRoot

if ($BaseRef) {
    # Without rename detection, a file moved between samples reports both its old and new path.
    $ChangedFiles = @(git diff --name-only --no-renames $BaseRef HEAD)
    if ($LASTEXITCODE) { throw "git diff against '$BaseRef' failed." }
}
$isFullRun = -not $BaseRef -and -not $PSBoundParameters.ContainsKey('ChangedFiles')

$allSamples = @(Get-ChildItem -LiteralPath 'samples' -Directory | ForEach-Object Name | Sort-Object)

function Get-Scope {
    $linux = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    $windows = [System.Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)

    if ($Samples) {
        foreach ($requested in $Samples -split '[,\s]+' | Where-Object { $_ }) {
            # Git pathspecs are case-sensitive on Linux, so use the directory's actual name.
            $name = $allSamples | Where-Object { $_ -ieq $requested } | Select-Object -First 1
            if (-not $name) { throw "Unknown sample '$requested'." }
            [void]$linux.Add($name); [void]$windows.Add($name)
        }
        return $linux, $windows, 'requested samples'
    }

    if ($isFullRun) {
        $allSamples | ForEach-Object { [void]$linux.Add($_); [void]$windows.Add($_) }
        return $linux, $windows, 'full run'
    }

    $reasons = [System.Collections.Generic.List[string]]::new()
    foreach ($path in @($ChangedFiles) | Where-Object { $_ }) {
        switch -Regex ($path) {
            # Documentation never affects a build or test.
            '\.md$' { continue }
            # Files that public CI doesn't consume.
            '^(LICENSE|\.gitignore|es-metadata\.yml)$' { continue }
            '^(\.config|\.azuredevops|\.devcontainer|eng/internal)/' { continue }
            '^build/azure-pipelines\.yml$' { continue }
            '^\.github/(?!workflows/ci\.yml$)' { continue }

            '^samples/([^/]+)/' {
                $name = $Matches[1]
                # A deleted sample has nothing left to validate.
                if ($name -in $allSamples) { [void]$linux.Add($name); [void]$windows.Add($name) }
                continue
            }
            # Integration tests only run on Linux.
            '^tests/' {
                $allSamples | ForEach-Object { [void]$linux.Add($_) }
                $reasons.Add($path)
                continue
            }
            # Shared inputs (ci.yml, build/, samples/Directory.Build.props, nuget.config, ...) and
            # anything unrecognized validate everything.
            default {
                $allSamples | ForEach-Object { [void]$linux.Add($_); [void]$windows.Add($_) }
                $reasons.Add($path)
            }
        }
    }

    $reason = if ($reasons.Count) { "shared inputs changed: $(($reasons | Select-Object -First 5) -join ', ')" } else { 'changed samples' }
    return $linux, $windows, $reason
}

function Get-SampleInfo([string] $name) {
    $dir = "samples/$name"
    $files = @(git ls-files -- $dir)

    # Test assemblies are named after AppHost projects, or after the AssemblyName of file-based AppHosts
    # that sit in a directory without a project file.
    $appHosts = [System.Collections.Generic.List[string]]::new()
    foreach ($file in $files) {
        if ($file -match '/([^/]+\.AppHost)/\1\.csproj$') {
            $appHosts.Add($Matches[1])
        }
        elseif ($file -match '(^|/)apphost\.cs$') {
            $parent = Split-Path $file -Parent
            if (-not (Get-ChildItem -LiteralPath $parent -Filter '*.csproj' -File)) {
                $assemblyName = Select-String -LiteralPath $file -Pattern '^#:property AssemblyName=(\S+)' | Select-Object -First 1
                if ($assemblyName) {
                    $appHosts.Add($assemblyName.Matches[0].Groups[1].Value)
                }
                elseif ($BaseRef) {
                    # A pull request that drops the directive must not silently drop the AppHost's tests. Keep
                    # expecting the base name, so CI fails when that assembly isn't built.
                    $baseName = git show "${BaseRef}:$file" 2>$null | Select-String -Pattern '^#:property AssemblyName=(\S+)' | Select-Object -First 1
                    if ($baseName) { $appHosts.Add($baseName.Matches[0].Groups[1].Value) }
                }
            }
        }
    }

    $testProjects = @(Select-String -LiteralPath 'tests/SamplesTests.slnx' -Pattern 'Path="\.\./(samples/[^"]+)"' -AllMatches |
        ForEach-Object { $_.Matches } | ForEach-Object { $_.Groups[1].Value } | Where-Object { $_.StartsWith("$dir/") })

    $hasDotnet = [bool]($files -match '\.(cs|csproj|slnx)$')
    $hasJs = [bool]($files -match '(^|/)(package-lock\.json|apphost\.mts)$')
    $hasTsAppHost = [bool]($files -match '(^|/)apphost\.mts$')
    # A Go AppHost is also marked by a go.mod that requires the generated Aspire module, or by an Aspire config
    # that declares a Go AppHost. Then removing apphost.go still runs validate-go.sh, which fails when it finds
    # no AppHost.
    $hasGo = [bool]($files -match '(^|/)apphost\.go$') -or
        [bool](git grep -l -e 'apphost/modules/aspire' -- ":(glob)$dir/**/go.mod") -or
        [bool](git grep -l -E -e '"language"\s*:\s*"go"' -- ":(glob)$dir/**/aspire.config.json")
    $hasJava = [bool]($files -match '(^|/)mvnw$')
    $hasFunctions = [bool](git grep -l -e 'AddAzureFunctionsProject' -- $dir)

    # Build.proj builds .NET and TypeScript AppHost samples. Go and Java are platform-neutral, so they're only validated on Linux.
    $buildable = $hasDotnet -or $hasTsAppHost

    # DisplayName matches AppHost theory rows; the AppHost trait marks facts that load one AppHost.
    $filter = if ($appHosts.Count) {
        (@($appHosts | ForEach-Object { "DisplayName~$_|AppHost=$_" }) + 'Category=Unit') -join '|'
    } else { '' }

    [ordered]@{
        sample        = $name
        build         = $buildable
        js            = $hasJs
        ts_apphost    = $hasTsAppHost
        go            = $hasGo
        java          = $hasJava
        functions     = $hasFunctions
        integration   = $appHosts.Count -gt 0
        test_filter   = $filter
        test_projects = $testProjects -join ' '
        app_hosts     = $appHosts -join ' '
    }
}

$linuxScope, $windowsScope, $reason = Get-Scope

$infos = @{}
foreach ($name in @($linuxScope) + @($windowsScope) | Sort-Object -Unique) { $infos[$name] = Get-SampleInfo $name }

# Substring matches on DisplayName would also pick another sample's tests if one AppHost name contained another.
$names = @($infos.Values | ForEach-Object { $_.app_hosts -split ' ' } | Where-Object { $_ })
foreach ($a in $names) {
    foreach ($b in $names) {
        if ($a -ne $b -and $b.Contains($a)) { throw "AppHost name '$a' is contained in '$b'; the per-sample test filter can't tell them apart." }
    }
}

$linux = @($linuxScope | ForEach-Object { $infos[$_] })
$windows = @($windowsScope | ForEach-Object { $infos[$_] } | Where-Object { $_.build })

$linuxJson = ConvertTo-Json -InputObject $linux -Compress -Depth 3
$windowsJson = ConvertTo-Json -InputObject $windows -Compress -Depth 3

Write-Host "Scope: $reason"
Write-Host "Linux ($($linux.Count)): $(($linux | ForEach-Object sample) -join ', ')"
Write-Host "Windows ($($windows.Count)): $(($windows | ForEach-Object sample) -join ', ')"

if ($env:GITHUB_OUTPUT) {
    @(
        "linux=$linuxJson"
        "linux_count=$($linux.Count)"
        "windows=$windowsJson"
        "windows_count=$($windows.Count)"
    ) | Out-File -FilePath $env:GITHUB_OUTPUT -Encoding utf8 -Append
}

if ($env:GITHUB_STEP_SUMMARY) {
    @(
        '### CI plan'
        ''
        "Scope: $reason"
        ''
        "- Linux ($($linux.Count)): $(($linux | ForEach-Object { '`' + $_.sample + '`' }) -join ', ')"
        "- Windows ($($windows.Count)): $(($windows | ForEach-Object { '`' + $_.sample + '`' }) -join ', ')"
    ) | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Encoding utf8 -Append
}

# 'git grep' exits 1 when a sample has no match; don't let that become the script's exit code.
exit 0
