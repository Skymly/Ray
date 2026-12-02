param(
    [Parameter(Mandatory = $true, Position = 0)][string]$File,
    [Parameter(Position = 1)][ValidateSet("clean", "threat", "error")][string]$Result = "clean",
    [Parameter(Position = 2)][string]$AuditPath = ""
)
if (-not (Test-Path -LiteralPath $File)) { exit 5 }
if ($AuditPath) { [IO.File]::WriteAllText($AuditPath, $File) }
switch ($Result) {
    "clean" { exit 0 }
    "threat" { exit 1 }
    "error" { exit 5 }
}
