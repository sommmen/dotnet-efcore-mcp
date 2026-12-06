# PSScriptAnalyzer configuration for this repository.
#
# PSScriptAnalyzer only auto-discovers a settings file sitting next to the script being
# analysed, so nothing picks this up implicitly from the repository root. Pass it explicitly:
#
#   Invoke-ScriptAnalyzer -Path <file> -Settings ./PSScriptAnalyzerSettings.psd1
@{
    Severity = @('ParseError', 'Error', 'Warning')

    # Exclude only a rule the repository deliberately and repeatedly violates, and say why next to it.
    # Fix a finding rather than widening this list.
    ExcludeRules = @(
    )
}
