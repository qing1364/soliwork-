param(
    [string]$Configuration = "Release",
    [string]$SolidWorksInstallDir = "D:\SOLIDWORKS"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    dotnet restore PartReuse.sln -p:SolidWorksInstallDir="$SolidWorksInstallDir"
    dotnet build PartReuse.sln -c $Configuration --no-restore -p:SolidWorksInstallDir="$SolidWorksInstallDir"
    dotnet test PartReuse.sln -c $Configuration --no-build -p:SolidWorksInstallDir="$SolidWorksInstallDir"
    dotnet publish .\src\PartReuse.App\PartReuse.App.csproj `
        -c $Configuration -r win-x64 --self-contained true `
        -p:SolidWorksInstallDir="$SolidWorksInstallDir" `
        -o .\artifacts\PartReuseStudio
}
finally {
    Pop-Location
}
