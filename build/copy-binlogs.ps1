#!/usr/bin/env pwsh
# Copies every .binlog under the repository into BuildLogs/, preserving relative paths, for upload by CI.

$repositoryRoot = (git rev-parse --show-toplevel).Trim()
Set-Location $repositoryRoot

$binlogFiles = @(Get-ChildItem -Path . -Filter *.binlog -Recurse)
if ($binlogFiles.Count -eq 0) {
    Write-Host "No .binlog files found"
    return
}

$buildLogs = Join-Path $repositoryRoot 'BuildLogs'
foreach ($file in $binlogFiles) {
    $relativePath = [System.IO.Path]::GetRelativePath($repositoryRoot, $file.FullName)
    $destination = Join-Path $buildLogs $relativePath
    New-Item -ItemType Directory -Force -Path (Split-Path $destination) | Out-Null
    Copy-Item -Path $file.FullName -Destination $destination
    Write-Host "Copied: $relativePath"
}
