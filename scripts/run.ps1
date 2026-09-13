$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src/SidFpNet10Player/SidFpNet10Player.csproj'
dotnet run --project $project
