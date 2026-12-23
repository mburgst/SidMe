param(
    # The graphical player instead of the terminal one.
    [switch]$Gui,

    # Passed on, for example a .sid file or a folder.
    [Parameter(ValueFromRemainingArguments)]
    [string[]]$Arguments
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$name = if ($Gui) { 'SidMe.Gui' } else { 'SidMe.Tui' }
dotnet run --project (Join-Path $root "src/$name/$name.csproj") -- @Arguments
