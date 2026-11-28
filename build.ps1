# Builds dist\Chop.exe (the app, one file) and dist\ChopSetup.exe (Windows installer that embeds it).
# Other systems: dotnet publish Chop.csproj -c Release -r linux-x64 (or osx-arm64) --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-p:PublishSingleFile=true', '-nologo', '-v', 'q')
dotnet publish Chop.csproj @common -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=true -p:DebugType=none -o dist
if ($LASTEXITCODE) { exit 1 }
dotnet publish setup\ChopSetup.csproj @common -p:DebugType=none -o dist
if ($LASTEXITCODE) { exit 1 }
# Compressed copy for the updater (about 2.5x smaller; GitHub downloads can be slow).
$src = [IO.File]::OpenRead("$PSScriptRoot\dist\Chop.exe")
$dst = [IO.File]::Create("$PSScriptRoot\dist\Chop.exe.gz")
$gz = New-Object IO.Compression.GZipStream($dst, [IO.Compression.CompressionLevel]::Optimal)
$src.CopyTo($gz); $gz.Dispose(); $dst.Dispose(); $src.Dispose()
Get-ChildItem dist\Chop.exe, dist\Chop.exe.gz, dist\ChopSetup.exe | Select-Object Name, Length
