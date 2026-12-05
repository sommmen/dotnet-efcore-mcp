#Requires -Version 7.0

<#
.SYNOPSIS
    Checks a drafted feedback issue body for references that would stop it
    standing alone.
.DESCRIPTION
    A feedback issue must be workable by someone holding only a clone of the
    target repository and the issue text. This check flags what most often
    breaks that: local paths, session ids, links to other repositories or
    private trackers, credentials, and any private identifier the caller
    passes in through -Forbidden. It also warns on stderr, without failing,
    when the draft itself sits inside a git working tree.

    It is a heuristic backstop, not a proof. A clean result does not replace
    rereading the draft as a stranger would.
.PARAMETER Path
    The drafted issue body (Markdown file).
.PARAMETER Repository
    The target repository as owner/name, e.g. sommmen/stallions. Links to its
    own issues, pull requests, and files are allowed.
.PARAMETER Forbidden
    Private identifiers to reject case-insensitively: the reporter's repository
    names, project names, type names, host names, and so on.
.INPUTS
    None.
.OUTPUTS
    System.String - one line per finding, or "0 findings".
.EXAMPLE
    pwsh -NoProfile -File ./Test-FeedbackIssueBody.ps1 -Path ./issue.md -Repository sommmen/stallions -Forbidden acme-billing, InvoiceLine
#>

#----------------------------------------------------------[Parameters]-----------------------------------------------------------

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Path,

    [Parameter(Mandatory)]
    [ValidatePattern('^[\w.-]+/[\w.-]+$')]
    [string]$Repository,

    [string[]]$Forbidden = @(),

    # pwsh -File splits "-Forbidden a, b" into separate tokens; the rest land here.
    [Parameter(ValueFromRemainingArguments, DontShow)]
    [string[]]$ForbiddenRest = @()
)

#---------------------------------------------------------[Initialization]--------------------------------------------------------

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

#----------------------------------------------------------[Functions]------------------------------------------------------------

function Get-Rule {
    @(
        @{ Category = 'local-path'; Pattern = '(?<![\w<])[A-Za-z]:[\\/](?!/)' }
        @{ Category = 'local-path'; Pattern = '(?<![\w<])/(home|Users)/[^/\s<>]+' }
        @{ Category = 'local-path'; Pattern = '\\\\[\w.-]+\\[\w$.-]+' }
        @{ Category = 'session-id'; Pattern = '\b\d{8}T\d{6}Z-[0-9a-f]{4}\b' }
        @{ Category = 'session-id'; Pattern = '(?i)session-state[\\/][0-9a-f-]{8,}' }
        @{ Category = 'worktree'; Pattern = '(?i)\.worktrees[\\/]' }
        @{ Category = 'private-tracker'; Pattern = '(?i)\b[\w-]+\.(slack\.com|atlassian\.net|sentry\.io)\b|\blinear\.app/' }
        @{ Category = 'credential'; Pattern = '(?i)\b(password|pwd|accountkey|sharedaccesssignature)\s*=' }
        @{ Category = 'credential'; Pattern = '\bgh[pousr]_[A-Za-z0-9]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b' }
    )
}

function Get-ForeignRepositoryMatch {
    param(
        [Parameter(Mandatory)][string]$Line,
        [Parameter(Mandatory)][string]$Repository
    )

    $patterns = @(
        '(?i)github\.com/(?<repo>[\w.-]+/[\w.-]+)'
        '(?<![\w/.-])(?<repo>[\w.-]+/[\w.-]+)#\d+'
    )
    foreach ($pattern in $patterns) {
        foreach ($match in [regex]::Matches($Line, $pattern)) {
            $repo = $match.Groups['repo'].Value -replace '\.git$', ''
            if ($repo -ne $Repository) {
                $match.Value
            }
        }
    }
}

#-----------------------------------------------------------[Execution]-----------------------------------------------------------

if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
    throw "Issue body not found: $Path"
}

if (Get-Command git -ErrorAction SilentlyContinue) {
    $draftDirectory = Split-Path -Parent (Resolve-Path -LiteralPath $Path).ProviderPath
    $insideWorkTree = git -C $draftDirectory rev-parse --is-inside-work-tree 2>$null
    if ($LASTEXITCODE -eq 0 -and $insideWorkTree -eq 'true') {
        # stderr keeps stdout limited to findings, which callers parse.
        [Console]::Error.WriteLine("warning: the draft $Path is inside a git working tree and will show up in git status; move it to New-TemporaryFile or [IO.Path]::GetTempPath(), or the session workspace, and delete it once filing ends.")
    }
}

$unknownParameter = @($ForbiddenRest | Where-Object { $_ -match '^-\w' })
if ($unknownParameter) {
    throw "Unknown parameter: $($unknownParameter -join ', ')"
}

# pwsh -File passes "-Forbidden a,b" as one string and "-Forbidden a, b" as "a," plus "b", so accept both.
$Forbidden = @(@($Forbidden) + @($ForbiddenRest) | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

$lines = @(Get-Content -LiteralPath $Path)
$rules = Get-Rule
$findings = [System.Collections.Generic.List[string]]::new()

for ($index = 0; $index -lt $lines.Count; $index++) {
    $line = [string]$lines[$index]
    $number = $index + 1
    if ([string]::IsNullOrWhiteSpace($line)) { continue }

    foreach ($rule in $rules) {
        foreach ($match in [regex]::Matches($line, $rule.Pattern)) {
            $findings.Add("line ${number}: $($rule.Category): $($match.Value)")
        }
    }

    foreach ($value in Get-ForeignRepositoryMatch -Line $line -Repository $Repository) {
        $findings.Add("line ${number}: other-repository: $value")
    }

    foreach ($term in $Forbidden) {
        if ($line.IndexOf($term, [StringComparison]::OrdinalIgnoreCase) -ge 0) {
            $findings.Add("line ${number}: forbidden-term: $term")
        }
    }
}

if ($findings.Count -eq 0) {
    Write-Output '0 findings'
    exit 0
}

$findings | Write-Output
Write-Output "$($findings.Count) finding(s); rewrite each as a generic description and rerun."
exit 1
