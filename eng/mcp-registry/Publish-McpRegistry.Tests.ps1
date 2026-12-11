#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }

BeforeAll {
    $script:Script = Join-Path $PSScriptRoot 'Publish-McpRegistry.ps1'
    $script:Pwsh = (Get-Process -Id $PID).Path
    $script:SourceManifest = Join-Path $PSScriptRoot '../../src/DotnetEfCoreMcp.Server/.mcp/server.json'
    $script:Ef11Manifest = Join-Path $PSScriptRoot '../../src/DotnetEfCoreMcp.Server/.mcp/server.ef11.json'

    function Write-Nupkg {
        param([string] $Directory, [string] $Id, [string] $Version, [string] $ManifestPath, [scriptblock] $Edit)

        $manifest = Get-Content $ManifestPath -Raw | ConvertFrom-Json
        if ($Edit) { & $Edit $manifest }
        $path = Join-Path $Directory "$Id.$Version.nupkg"
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::Open($path, 'Create')
        try {
            $nuspec = "<?xml version=`"1.0`"?><package><metadata><id>$Id</id><version>$Version</version></metadata></package>"
            foreach ($entry in @(@("$Id.nuspec", $nuspec), @('.mcp/server.json', ($manifest | ConvertTo-Json -Depth 20)))) {
                $writer = [IO.StreamWriter]::new($zip.CreateEntry($entry[0]).Open())
                $writer.Write($entry[1])
                $writer.Dispose()
            }
        }
        finally {
            $zip.Dispose()
        }
    }

    function Invoke-Stamp {
        param([string] $Artifacts)

        $out = Join-Path $TestDrive ('out-' + [guid]::NewGuid().ToString('N'))
        $output = & $script:Pwsh -NoProfile -File $script:Script -Mode Stamp -ArtifactsPath $Artifacts -OutputPath $out 2>&1
        [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = ($output -join "`n"); OutputPath = $out }
    }
}

Describe 'Publish-McpRegistry stamping' {
    BeforeEach {
        $script:Artifacts = Join-Path $TestDrive ('artifacts-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory $script:Artifacts | Out-Null
    }

    It 'stamps both version fields of every packed manifest with the nupkg version' {
        Write-Nupkg $script:Artifacts 'DotnetEfCoreMcp.Server' '1.2.3' $script:SourceManifest
        Write-Nupkg $script:Artifacts 'DotnetEfCoreMcp.Server.EfCore11' '1.2.3' $script:Ef11Manifest

        $result = Invoke-Stamp $script:Artifacts

        $result.ExitCode | Should -Be 0
        foreach ($id in 'DotnetEfCoreMcp.Server', 'DotnetEfCoreMcp.Server.EfCore11') {
            $manifest = Get-Content (Join-Path $result.OutputPath "$id.server.json") -Raw | ConvertFrom-Json
            $manifest.version | Should -Be '1.2.3'
            $manifest.packages.Count | Should -Be 2
            $manifest.packages.version | Should -Not -Contain '0.0.0-placeholder'
            @($manifest.packages | Where-Object version -ne '1.2.3') | Should -BeNullOrEmpty
        }
    }

    It 'stamps a preview version the same way' {
        Write-Nupkg $script:Artifacts 'DotnetEfCoreMcp.Server.EfCore11' '1.0.9-preview.gabcdef1234' $script:Ef11Manifest

        $result = Invoke-Stamp $script:Artifacts

        $result.ExitCode | Should -Be 0
        (Get-Content (Join-Path $result.OutputPath 'DotnetEfCoreMcp.Server.EfCore11.server.json') -Raw) | Should -Not -Match 'placeholder'
    }

    It 'fails when a placeholder survives somewhere other than a version field' {
        Write-Nupkg $script:Artifacts 'DotnetEfCoreMcp.Server' '1.2.3' $script:SourceManifest -Edit { param($m) $m.packages[1].identifier = '0.0.0-placeholder' }

        $result = Invoke-Stamp $script:Artifacts

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'still carries'
    }

    It 'fails when the nuget entry names another package' {
        Write-Nupkg $script:Artifacts 'DotnetEfCoreMcp.Server.EfCore11' '1.2.3' $script:SourceManifest

        $result = Invoke-Stamp $script:Artifacts

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'nuget package entry'
    }

    It 'fails when no package carries a manifest' {
        $result = Invoke-Stamp $script:Artifacts

        $result.ExitCode | Should -Not -Be 0
        $result.Output | Should -Match 'carries \.mcp/server\.json'
    }
}
