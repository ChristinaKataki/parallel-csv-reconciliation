<#
.SYNOPSIS
  Generates five large CSV file pairs, to try the reconciliation tool on a lot of data.

.DESCRIPTION
  Writes FolderA and FolderB with the same five file names. Every file has -Rows data rows.
  - A has the ids 1..Rows, written as "ID-00000001".
  - B has the ids (Offset+1)..(Rows+Offset), written as " id-00000001 " (lowercase, with spaces),
    where Offset is 10% of Rows. So the tool only matches them if it ignores case and trims spaces.
  - The rows are written in a scrambled order, so the sorting has real work to do.

  The expected result per file is therefore known in advance:
    matched = Rows - Offset,  only in A = Offset,  only in B = Offset
  The script prints these numbers. Compare them with the tool's output.

.EXAMPLE
  ./scripts/generate-large.ps1 -Rows 200000 -OutDir artifacts/large
  dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a artifacts/large/FolderA --folder-b artifacts/large/FolderB --config samples/config/id-field.json --output artifacts/large-run --threads 4
#>
param(
    [int]$Rows = 100000,
    [string]$OutDir = "artifacts/large"
)
$ErrorActionPreference = 'Stop'
if (Test-Path $OutDir) { throw "Output folder already exists: $OutDir" }

$folderA = Join-Path $OutDir 'FolderA'
$folderB = Join-Path $OutDir 'FolderB'
New-Item -ItemType Directory $folderA, $folderB | Out-Null

$offset = [int]($Rows / 10)
$names = 'Orders', 'Invoices', 'Payments', 'Refunds', 'Customers'

function Get-Gcd([long]$x, [long]$y) { while ($y -ne 0) { $x, $y = $y, ($x % $y) }; $x }

# Walking the ids with a fixed step (modulo Rows) visits every id exactly once, in a scrambled order,
# as long as the step and Rows have no common divisor. Start from a large prime-like number and adjust.
function Get-Step([long]$start) { $s = $start; while ((Get-Gcd $s $Rows) -ne 1) { $s++ }; $s }

function Write-Csv([string]$path, [int]$firstId, [long]$step, [bool]$messy) {
    $writer = [System.IO.StreamWriter]::new($path, $false, [System.Text.UTF8Encoding]::new($false))
    try {
        $writer.WriteLine('Id,Amount,Currency')
        for ($i = 0; $i -lt $Rows; $i++) {
            $n = $firstId + (([long]$i * $step) % $Rows)        # the id of this row
            $id = if ($messy) { ' id-{0:D8} ' -f $n } else { 'ID-{0:D8}' -f $n }
            $writer.WriteLine(('{0},{1},EUR' -f $id, ($n % 1000)))   # extra parentheses: the comma must not split the call
        }
    }
    finally { $writer.Dispose() }
}

$stepA = Get-Step 1000003
$stepB = Get-Step 999983
foreach ($name in $names) {
    Write-Csv (Join-Path $folderA "$name.csv") 1 $stepA $false
    Write-Csv (Join-Path $folderB "$name.csv") ($offset + 1) $stepB $true
    Write-Host "wrote $name.csv  ($Rows rows per side)"
}

$matched = $Rows - $offset
Write-Host ''
Write-Host 'Expected result for EACH file:'
Write-Host "  matched = $matched   only in A = $offset   only in B = $offset"
Write-Host 'Expected total over the five files:'
Write-Host ("  matched = {0}   only in A = {1}   only in B = {2}" -f ($matched * 5), ($offset * 5), ($offset * 5))
Write-Host ''
Write-Host 'Run the tool with:'
Write-Host "  dotnet run --project src/CsvReconciliation.Cli -c Release -- --folder-a $folderA --folder-b $folderB --config samples/config/id-field.json --output <new-folder> --threads 4"
