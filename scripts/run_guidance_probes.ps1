param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('session-input', 'clone-lifecycle', 'daily-resume', 'mirror-settlement')]
    [string]$Probe,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ProbeArgs
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root ".agents/skills/verify-$Probe/scripts/Probe.csproj"
if (-not (Test-Path $project)) {
    throw "Probe project not found: $project"
}

& dotnet run --project $project -c Release -- @ProbeArgs
exit $LASTEXITCODE
