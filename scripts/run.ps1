$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/SidMe/SidMe.csproj'
dotnet run --project $project
