<#
Repeatable validation for the research analysis package (tools/ResearchAnalysis). Read-only: runs unit tests only; never reads market data, never touches production.
  .\validate.ps1            Python unit tests (eligibility rules, fail-closed loader, normalization, composite and calibration, artifact validator)
  .\validate.ps1 -Artifact  <file> additionally validates a calibration artifact file against its hash and schema
  .\validate.ps1 -Full      additionally runs the C# Research export tests (filter Research) from the repository root
Exit code 0 only if every selected step passed.
#>
param([switch]$Full, [string]$Artifact = '')
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $here
try {
    python -W ignore -m unittest discover -s tests
    if ($LASTEXITCODE -ne 0) { throw 'Python tests failed' }
    if ($Artifact) {
        python -W ignore -c "import json,sys; from nsr import artifact as A; a=json.load(open(sys.argv[1],encoding='utf-8')); A.validate(a); print('artifact valid', a['artifact_id'], a['body_sha256'][:12])" $Artifact
        if ($LASTEXITCODE -ne 0) { throw 'Artifact validation failed' }
    }
    if ($Full) {
        Push-Location (Resolve-Path (Join-Path $here '..\..'))
        dotnet test NiftySignal.Tests/NiftySignal.Tests.csproj -c Release --filter "FullyQualifiedName~Research" --nologo -v q
        $rc = $LASTEXITCODE; Pop-Location
        if ($rc -ne 0) { throw 'C# Research tests failed' }
    }
    Write-Host 'VALIDATION PASSED'
} finally { Pop-Location }
