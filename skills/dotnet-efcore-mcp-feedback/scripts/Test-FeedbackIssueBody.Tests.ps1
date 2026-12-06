#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0.0' }

BeforeAll {
    $script:Script = Join-Path $PSScriptRoot 'Test-FeedbackIssueBody.ps1'
    $script:Pwsh = (Get-Process -Id $PID).Path

    function Invoke-Check {
        param([string]$Body, [string[]]$Extra = @())

        $file = Join-Path $TestDrive ([guid]::NewGuid().ToString('N') + '.md')
        Set-Content -LiteralPath $file -Value $Body
        $output = & $script:Pwsh -NoProfile -File $script:Script -Path $file -Repository sommmen/dotnet-efcore-mcp @Extra 2>$null
        [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = ($output -join "`n") }
    }
}

Describe 'Test-FeedbackIssueBody' {
    It 'passes a self-contained body' {
        $result = Invoke-Check -Body "run_query returns no rows.`nSee https://github.com/sommmen/dotnet-efcore-mcp/issues/1."

        $result.ExitCode | Should -Be 0
        $result.Output | Should -Be '0 findings'
    }

    It 'flags a local path' {
        $result = Invoke-Check -Body 'Built at C:\work\app\bin.'

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'local-path'
    }

    It 'flags a link to another repository' {
        $result = Invoke-Check -Body 'See https://github.com/other/repo/issues/9.'

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'other-repository'
    }

    It 'flags a credential' {
        $result = Invoke-Check -Body 'Connection string has Password=hunter2.'

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'credential'
    }

    It 'flags a forbidden term case-insensitively' {
        $result = Invoke-Check -Body 'The AcmeBilling context fails.' -Extra @('-Forbidden', 'acmebilling')

        $result.ExitCode | Should -Be 1
        $result.Output | Should -Match 'forbidden-term: acmebilling'
    }
}
