$ErrorActionPreference = 'Stop'
$package = Join-Path $PSScriptRoot 'RStudio\CampusPreview'
$installer = Join-Path $PSScriptRoot 'RStudio\install.R'
if (-not (Test-Path $package) -or -not (Test-Path $installer)) {
    throw 'The RStudio package is missing. Extract the entire ZIP first.'
}
$rscript = Get-Command Rscript.exe -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
if (-not $rscript) {
    $rscript = Get-ChildItem (Join-Path $env:ProgramFiles 'R') -Filter Rscript.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\bin\\Rscript.exe$' } |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $rscript) { throw 'Rscript.exe was not found. Install R and RStudio first.' }
& $rscript $installer $package
if ($LASTEXITCODE -ne 0) { throw 'R package installation failed.' }
Write-Host 'Installed. Restart RStudio, then open Addins > Workspace Preview.'
