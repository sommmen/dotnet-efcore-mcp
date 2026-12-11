#Requires -Version 7.0
<#
.SYNOPSIS
    Stamps, validates and publishes the MCP registry manifests packed inside the NuGet tool packages.

.DESCRIPTION
    Every *.nupkg under -ArtifactsPath that carries `.mcp/server.json` is read, and both `version` fields of the
    manifest (top level and each `packages[]` entry) are set to the nupkg's own version. A manifest that still holds
    the `0.0.0-placeholder` after that, or whose nuget entry does not name the package, fails the run.

    Modes:
      Stamp     offline: stamp and check, write the manifests to -OutputPath.
      Validate  Stamp, then `mcp-publisher validate` each manifest (no login, nothing published).
      Publish   Validate, then publish every stable (no `-` in the version) manifest through GitHub OIDC. A version
                the registry already holds is skipped, and a package entry whose npm package does not exist yet is
                dropped from the published manifest unless -NpmExpected says the npm publish just ran, in which
                case it is awaited like NuGet; a missing NuGet package fails the run.

    See docs/development/efcore-major-versions.md#versioning.
#>
[CmdletBinding()]
param(
    [ValidateSet('Stamp', 'Validate', 'Publish')]
    [string] $Mode = 'Validate',

    [string] $ArtifactsPath = './artifacts',

    [string] $OutputPath = (Join-Path ([IO.Path]::GetTempPath()) 'mcp-registry'),

    [string] $PublisherPath,

    [string] $RegistryUrl = 'https://registry.modelcontextprotocol.io',

    [int] $NuGetWaitSeconds = 600,

    [switch] $NpmExpected
)

$ErrorActionPreference = 'Stop'
$InformationPreference = 'Continue'

$script:Placeholder = '0.0.0-placeholder'
$script:PublisherVersion = 'v1.8.23'
$script:PublisherSha256 = @{
    'linux_amd64'   = 'd338561760933e87af6dfce4673b0b9e76d2bb7b954f8d090a9285a77a2d449c'
    'windows_amd64' = '69addf31645af2fb8f2ca488efb5176237441f4b18e36f4fd55f9520a8980bcc'
}

function Write-Note([string] $Message) {
    Write-Information $Message
}

function Test-PreviewVersion([string] $Version) {
    $Version.Contains('-')
}

function Read-PackedManifest([string] $NupkgPath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($NupkgPath)
    try {
        $readEntry = {
            param($entry)
            $reader = [IO.StreamReader]::new($entry.Open())
            try { $reader.ReadToEnd() } finally { $reader.Dispose() }
        }
        $manifestEntry = $zip.Entries | Where-Object { $_.FullName -eq '.mcp/server.json' } | Select-Object -First 1
        if (-not $manifestEntry) { return $null }
        $nuspecEntry = $zip.Entries | Where-Object { $_.FullName -like '*.nuspec' -and $_.FullName -notlike '*/*' } | Select-Object -First 1
        if (-not $nuspecEntry) { throw "$NupkgPath has no nuspec." }

        $nuspec = [xml] (& $readEntry $nuspecEntry)
        [pscustomobject]@{
            Path     = $NupkgPath
            Id       = $nuspec.package.metadata.id
            Version  = $nuspec.package.metadata.version
            Manifest = (& $readEntry $manifestEntry) | ConvertFrom-Json
        }
    }
    finally {
        $zip.Dispose()
    }
}

function Assert-StampedManifest($Packed) {
    $manifest = $Packed.Manifest
    $label = "$($Packed.Id) $($Packed.Version)"

    if (($manifest | ConvertTo-Json -Depth 20).Contains($script:Placeholder)) {
        throw "The packed MCP manifest of $label still carries '$($script:Placeholder)'."
    }
    $versions = @($manifest.version) + @($manifest.packages | ForEach-Object { $_.version })
    if (@($versions | Where-Object { $_ -ne $Packed.Version }).Count -gt 0) {
        throw "The packed MCP manifest of $label has a version that differs from the package version: $($versions -join ', ')."
    }
    $nuget = @($manifest.packages | Where-Object { $_.registryType -eq 'nuget' })
    if ($nuget.Count -ne 1 -or $nuget[0].identifier -ne $Packed.Id) {
        throw "The packed MCP manifest of $label must carry exactly one nuget package entry naming '$($Packed.Id)'."
    }
}

function Get-StampedManifest([string] $ArtifactsPath, [string] $OutputPath) {
    $nupkgs = @(Get-ChildItem $ArtifactsPath -Recurse -Filter '*.nupkg' | Where-Object { $_.Name -notlike '*.symbols.nupkg' })
    $found = @()
    New-Item -ItemType Directory -Path $OutputPath -Force | Out-Null
    foreach ($nupkg in $nupkgs) {
        $packed = Read-PackedManifest $nupkg.FullName
        if (-not $packed) { continue }

        # Nerdbank.GitVersioning only stamps source files named server.json, so the packed EF Core 11 manifest is still a placeholder.
        $packed.Manifest.version = $packed.Version
        foreach ($package in $packed.Manifest.packages) { $package.version = $packed.Version }
        Assert-StampedManifest $packed
        $file = Join-Path $OutputPath "$($packed.Id).server.json"
        $packed.Manifest | ConvertTo-Json -Depth 20 | Set-Content -Path $file -Encoding utf8
        Write-Note "Stamped $($packed.Id) $($packed.Version) -> $file"
        $found += [pscustomobject]@{ Id = $packed.Id; Version = $packed.Version; Name = $packed.Manifest.name; File = $file; Manifest = $packed.Manifest }
    }
    if ($found.Count -eq 0) {
        throw "No *.nupkg under '$ArtifactsPath' carries .mcp/server.json."
    }
    $found
}

function Get-McpPublisher([string] $PublisherPath) {
    if ($PublisherPath) { return $PublisherPath }

    $platform = if ($IsWindows) { 'windows_amd64' } elseif ($IsLinux) { 'linux_amd64' } else { $null }
    if (-not $platform -or -not $script:PublisherSha256.ContainsKey($platform)) {
        throw 'No pinned mcp-publisher download for this platform; pass -PublisherPath.'
    }
    # A fresh directory per run: a cached or half-extracted binary would otherwise be trusted with the OIDC token.
    $directory = Join-Path ([IO.Path]::GetTempPath()) "mcp-publisher-$($script:PublisherVersion)-$([guid]::NewGuid().ToString('N'))"
    $executable = Join-Path $directory $(if ($IsWindows) { 'mcp-publisher.exe' } else { 'mcp-publisher' })

    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $archive = Join-Path $directory "mcp-publisher_$platform.tar.gz"
    Invoke-WebRequest "https://github.com/modelcontextprotocol/registry/releases/download/$($script:PublisherVersion)/mcp-publisher_$platform.tar.gz" -OutFile $archive
    $hash = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $script:PublisherSha256[$platform]) {
        Remove-Item $archive -Force
        throw "mcp-publisher archive hash $hash does not match the pinned $($script:PublisherSha256[$platform])."
    }
    tar -xzf $archive -C $directory
    if ($LASTEXITCODE -ne 0) { throw 'Extracting mcp-publisher failed.' }
    if (-not $IsWindows) { chmod +x $executable }
    $executable
}

function Test-PackagePublishedOrRetry($Package) {
    try { Test-PackagePublished $Package }
    catch {
        Write-Warning "Checking $($Package.registryType) for $($Package.identifier) failed: $($_.Exception.Message) Retrying."
        $false
    }
}

function Test-PackagePublished($Package) {
    $version = ($Package.version -split '\+')[0]
    switch ($Package.registryType) {
        'nuget' {
            $response = Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/$($Package.identifier.ToLowerInvariant())/index.json" -SkipHttpErrorCheck
            if ($response.StatusCode -eq 404) { return $false }
            if ($response.StatusCode -ne 200) { throw "NuGet.org answered $($response.StatusCode) for $($Package.identifier)." }
            return @(($response.Content | ConvertFrom-Json).versions | Where-Object { $_ -ieq $version }).Count -gt 0
        }
        'npm' {
            $response = Invoke-WebRequest "https://registry.npmjs.org/$($Package.identifier.Replace('/', '%2F'))/$version" -SkipHttpErrorCheck
            if ($response.StatusCode -eq 404) { return $false }
            if ($response.StatusCode -ne 200) { throw "npm answered $($response.StatusCode) for $($Package.identifier)." }
            return $true
        }
        default { throw "Unsupported package registry type '$($Package.registryType)'." }
    }
}

# The registry refuses a manifest that lists a package it cannot find, so an unpublished package's entry is left out; a package the workflow just published (nuget, and npm when -NpmExpected) is awaited instead.
function Select-PublishedPackage($Manifest, [int] $NuGetWaitSeconds, [bool] $NpmExpected) {
    $kept = @()
    foreach ($package in $Manifest.packages) {
        if ($package.registryType -eq 'nuget' -or ($package.registryType -eq 'npm' -and $NpmExpected)) {
            $deadline = [datetime]::UtcNow.AddSeconds($NuGetWaitSeconds)
            while (-not (Test-PackagePublishedOrRetry $package)) {
                if ([datetime]::UtcNow -ge $deadline) {
                    throw "$($package.identifier) $($package.version) is not on $($package.registryType); the registry entry is not published."
                }
                Start-Sleep -Seconds 15
            }
            $kept += $package
        }
        elseif (Test-PackagePublished $package) {
            $kept += $package
        }
        else {
            Write-Warning "$($package.identifier) $($package.version) is not on $($package.registryType); its entry is left out of the registry manifest."
        }
    }
    $Manifest.packages = $kept
    $Manifest
}

function Test-RegistryVersionPublished([string] $RegistryUrl, [string] $Name, [string] $Version) {
    $url = "$($RegistryUrl.TrimEnd('/'))/v0/servers/$([uri]::EscapeDataString($Name))/versions/$([uri]::EscapeDataString($Version))"
    $response = Invoke-WebRequest $url -SkipHttpErrorCheck
    if ($response.StatusCode -eq 200) { return $true }
    if ($response.StatusCode -eq 404) { return $false }
    throw "The registry answered $($response.StatusCode) for $Name $Version."
}

function Invoke-Publisher([string] $Publisher, [string[]] $Arguments) {
    & $Publisher @Arguments
    if ($LASTEXITCODE -ne 0) { throw "mcp-publisher $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Write-StepSummary([string] $Line) {
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -Path $env:GITHUB_STEP_SUMMARY -Value $Line }
}

$stamped = Get-StampedManifest $ArtifactsPath $OutputPath
if ($Mode -eq 'Stamp') { return }

$publisher = Get-McpPublisher $PublisherPath
foreach ($entry in $stamped) {
    Invoke-Publisher $publisher @('validate', $entry.File)
}
if ($Mode -eq 'Validate') { return }

Write-StepSummary '## MCP registry'
$loggedIn = $false
foreach ($entry in $stamped) {
    if (Test-PreviewVersion $entry.Version) {
        Write-Note "$($entry.Name) $($entry.Version) is a preview: validated, not published."
        Write-StepSummary "- $($entry.Name) $($entry.Version): preview, validated only"
        continue
    }
    if (Test-RegistryVersionPublished $RegistryUrl $entry.Name $entry.Version) {
        Write-Note "$($entry.Name) $($entry.Version) is already in the registry; nothing to do."
        Write-StepSummary "- $($entry.Name) $($entry.Version): already published"
        continue
    }

    $manifest = Select-PublishedPackage $entry.Manifest $NuGetWaitSeconds $NpmExpected.IsPresent
    $file = Join-Path $OutputPath "$($entry.Id).publish.server.json"
    $manifest | ConvertTo-Json -Depth 20 | Set-Content -Path $file -Encoding utf8
    if (-not $loggedIn) {
        Invoke-Publisher $publisher @('login', 'github-oidc')
        $loggedIn = $true
    }
    # The registry reads NuGet.org's own index, which can trail the push by a minute or two.
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        try {
            Invoke-Publisher $publisher @('publish', $file)
            break
        }
        catch {
            $publishError = $_
            $alreadyPublished = try { Test-RegistryVersionPublished $RegistryUrl $entry.Name $entry.Version } catch { $false }
            if ($alreadyPublished) {
                Write-Note "$($entry.Name) $($entry.Version) appeared in the registry during publish; treating it as published."
                break
            }
            if ($attempt -eq 4) { throw $publishError }
            Write-Warning "Publish attempt $attempt failed: $($publishError.Exception.Message) Retrying in 60 seconds."
            Start-Sleep -Seconds 60
        }
    }
    Write-StepSummary "- $($entry.Name) $($entry.Version): published ($(@($manifest.packages | ForEach-Object { $_.registryType }) -join ', '))"
}
