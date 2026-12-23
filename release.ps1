# Publishes a new version: .\release.ps1 2.1.0
param([Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version)
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot
function Invoke-Checked([scriptblock]$run) { & $run; if ($LASTEXITCODE) { throw "Stopped: $run" } }

if (git tag --list "v$Version") { throw "Version $Version was already released." }
$project = "$PSScriptRoot\src\DeskExtend\DeskExtend.csproj"
$text = [IO.File]::ReadAllText($project) -replace '<Version>.*?</Version>', "<Version>$Version</Version>"
[IO.File]::WriteAllText($project, $text)

Write-Host "Checking that it builds..."
Invoke-Checked { dotnet build $project -c Release --nologo -v quiet }
Invoke-Checked { git add -A }
git diff --cached --quiet
if ($LASTEXITCODE) { Invoke-Checked { git commit -m "Release $Version" } }
Invoke-Checked { git tag "v$Version" }
Invoke-Checked { git push origin HEAD "v$Version" }
Write-Host "Pushed. GitHub is building the release: https://github.com/iqam101/DeskExtend/actions"
