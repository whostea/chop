# Builds dist\Chop.exe (the app) and dist\ChopSetup.exe (installer that embeds it).
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-p:PublishSingleFile=true', '-nologo', '-v', 'q')
dotnet publish Chop.csproj @common -p:PublishReadyToRun=true -o dist
if ($LASTEXITCODE) { exit 1 }
dotnet publish setup\ChopSetup.csproj @common -o dist
if ($LASTEXITCODE) { exit 1 }
Remove-Item dist\*.pdb -ErrorAction SilentlyContinue
Get-ChildItem dist\*.exe | Select-Object Name, Length
