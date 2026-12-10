<#
.SYNOPSIS
    Runs a --sweep bundle against throwaway scratch databases and logs everything.

.DESCRIPTION
    Verification harness for the TraverseScripts sweep bundle. The generator never connects to
    SQL Server, so this script is the only thing that proves the emitted scripts actually
    compile and run in the order the bundle claims.

    Creates a NEW EMPTY database per target (default prefix "SweepTest_") and runs that
    target's _RunAll.sql into it. It never touches an existing database: if a scratch name
    already exists the script stops rather than reusing or dropping it.

    The password is read from your own input or from SQLCMDPASSWORD and is passed to sqlcmd
    through the child process environment. It is never written to a log, echoed, or stored.

.PARAMETER Server
    SQL Server instance. Default: localhost

.PARAMETER User
    SQL login. Default: sa. Ignored when -IntegratedAuth is set.

.PARAMETER IntegratedAuth
    Connect with Windows authentication (sqlcmd -E). No password is involved at all, which is
    the same mechanism RunUpdates.bat uses. Prefer this.

.PARAMETER Bundle
    Path to a Latest_<timestamp> bundle folder. Defaults to the newest one under ..\out (the default --out used in the README).

.PARAMETER Only
    Run just one target: AccountAdmin, SharedDB, or TenantDB. Default: all three,
    stopping at the first one that fails so it can be diagnosed before moving on.

.PARAMETER ScratchPrefix
    Prefix for the throwaway database names. Default: SweepTest_

.PARAMETER KeepGoing
    Continue to the next target even if one fails.

.EXAMPLE
    .\Run-SweepTest.ps1
    .\Run-SweepTest.ps1 -Only AccountAdmin
    .\Run-SweepTest.ps1 -Server localhost -Only TenantDB
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost',
    [string] $User = 'sa',
    [switch] $IntegratedAuth,
    [string] $Bundle,
    [ValidateSet('AccountAdmin', 'SharedDB', 'TenantDB')]
    [string] $Only,
    [string] $ScratchPrefix = 'SweepTest_',
    [switch] $KeepGoing
)

$ErrorActionPreference = 'Stop'

# --- locate sqlcmd --------------------------------------------------------------------
$sqlcmd = (Get-Command sqlcmd -ErrorAction SilentlyContinue).Source
if (-not $sqlcmd) { throw "sqlcmd is not on PATH. Install the SQL Server command line tools." }

# --- locate the bundle ---------------------------------------------------------------
if (-not $Bundle) {
    $outputRoot = Join-Path $PSScriptRoot '..\out'
    $latest = Get-ChildItem -Path $outputRoot -Directory -Filter 'Latest_*' -ErrorAction SilentlyContinue |
              Sort-Object Name | Select-Object -Last 1
    if (-not $latest) { throw "No Latest_* bundle found under $outputRoot. Run: dotnet run -- --sweep" }
    $Bundle = $latest.FullName
}
if (-not (Test-Path $Bundle)) { throw "Bundle not found: $Bundle" }

# --- authentication -------------------------------------------------------------------
# Windows auth involves no secret at all. The SQL-login path prompts and keeps the value in
# this process only: never logged, never echoed, never written to disk.
if ($IntegratedAuth) {
    $authArgs = @('-E')
    $who = "$env:USERDOMAIN\$env:USERNAME (Windows auth)"
}
else {
    $authArgs = @('-U', $User)
    $who = $User

    if ($env:SQLCMDPASSWORD) {
        Write-Host "Using the SQLCMDPASSWORD already set in this session." -ForegroundColor DarkGray
    }
    else {
        $secure = Read-Host "SQL password for $User@$Server" -AsSecureString
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        try { $env:SQLCMDPASSWORD = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
    }
}

$logDir = Join-Path $Bundle '_Logs'
New-Item -ItemType Directory -Path $logDir -Force | Out-Null

Write-Host ""
Write-Host "=================================================" -ForegroundColor Cyan
Write-Host " Sweep bundle verification"
Write-Host " Server  : $Server  (as $who)"
Write-Host " Bundle  : $Bundle"
Write-Host " Logs    : $logDir"
Write-Host "=================================================" -ForegroundColor Cyan

# Ordered smallest-first: failures surface fastest on the small ones.
$targets = @(
    @{ Name = 'AccountAdmin';       Scratch = "${ScratchPrefix}AccountAdmin" }
    @{ Name = 'SharedDB'; Scratch = "${ScratchPrefix}SharedDB" }
    @{ Name = 'TenantDB';      Scratch = "${ScratchPrefix}TenantDB" }
)
if ($Only) { $targets = $targets | Where-Object { $_.Name -eq $Only } }

function Invoke-Sql {
    param([string] $Database, [string] $Query)
    $args = @('-S', $Server) + $authArgs + @('-b', '-h', '-1', '-W')
    if ($Database) { $args += @('-d', $Database) }
    $args += @('-Q', $Query)
    & $sqlcmd @args 2>&1
}

$results = @()

foreach ($t in $targets) {
    $name = $t.Name
    $scratch = $t.Scratch
    $dir = Join-Path $Bundle $name
    $runAll = Join-Path $dir '_RunAll.sql'

    Write-Host ""
    Write-Host "--- $name -> $scratch ---" -ForegroundColor Yellow

    if (-not (Test-Path $runAll)) {
        Write-Host "  SKIP: no _RunAll.sql in $dir" -ForegroundColor DarkGray
        continue
    }

    # Refuse to reuse or drop an existing database. A scratch name that already exists might
    # be someone's real data; the caller decides, not this script.
    $exists = Invoke-Sql -Query "SET NOCOUNT ON; SELECT COUNT(*) FROM sys.databases WHERE name = N'$scratch';"
    if ($LASTEXITCODE -ne 0) {
        Write-Host "  Cannot reach the server:" -ForegroundColor Red
        $exists | ForEach-Object { Write-Host "    $_" -ForegroundColor Red }
        exit 1
    }
    if (($exists -join '').Trim() -ne '0') {
        Write-Host "  STOP: database [$scratch] already exists. Drop it yourself, or pass" -ForegroundColor Red
        Write-Host "        -ScratchPrefix with a different prefix. Nothing was changed." -ForegroundColor Red
        exit 1
    }

    Write-Host "  creating empty database [$scratch]..."
    $null = Invoke-Sql -Query "CREATE DATABASE [$scratch];"
    if ($LASTEXITCODE -ne 0) { Write-Host "  CREATE DATABASE failed." -ForegroundColor Red; exit 1 }

    $log = Join-Path $logDir "$name.log"
    $stopwatch = [Diagnostics.Stopwatch]::StartNew()

    # sqlcmd resolves :r against the working directory, not the script's location.
    Push-Location $dir
    try {
        # -v dbName is what actually targets the database; -d only opens the connection. The
        # generated files USE [$(dbName)] and refuse to run without it.
        $args = @('-S', $Server) + $authArgs +
                @('-d', $scratch, '-v', "dbName=$scratch", '-b', '-i', '_RunAll.sql')

        Write-Host "  running _RunAll.sql (logging to $log)..."
        & $sqlcmd @args *>&1 | Tee-Object -FilePath $log
        $exit = $LASTEXITCODE
    }
    finally { Pop-Location }

    $stopwatch.Stop()

    # sqlcmd -b returns non-zero on the first error, but count them anyway: PRINT output and
    # non-fatal messages both land in the log and are worth surfacing.
    $errors = @(Select-String -Path $log -Pattern '^(Msg \d+|Sqlcmd:)' -ErrorAction SilentlyContinue)

    $results += [pscustomobject]@{
        Target   = $name
        Scratch  = $scratch
        ExitCode = $exit
        Errors   = $errors.Count
        Seconds  = [math]::Round($stopwatch.Elapsed.TotalSeconds, 1)
        Log      = $log
    }

    if ($exit -eq 0) {
        Write-Host "  OK in $($stopwatch.Elapsed.TotalSeconds.ToString('F1'))s" -ForegroundColor Green
    }
    else {
        Write-Host "  FAILED (exit $exit) after $($stopwatch.Elapsed.TotalSeconds.ToString('F1'))s" -ForegroundColor Red
        Write-Host "  first errors:" -ForegroundColor Red
        $errors | Select-Object -First 5 | ForEach-Object { Write-Host "    $($_.Line)" -ForegroundColor Red }

        if (-not $KeepGoing) {
            Write-Host ""
            Write-Host "  Stopping here so this can be diagnosed. Pass -KeepGoing to continue anyway." -ForegroundColor Yellow
            break
        }
    }
}

Write-Host ""
Write-Host "=================================================" -ForegroundColor Cyan
$results | Format-Table Target, Scratch, ExitCode, Errors, Seconds -AutoSize
Write-Host " Full logs: $logDir" -ForegroundColor Cyan
Write-Host "=================================================" -ForegroundColor Cyan

Write-Host ""
Write-Host "When you are finished, drop the scratch databases:" -ForegroundColor DarkGray
foreach ($t in $targets) {
    Write-Host "  DROP DATABASE [$($t.Scratch)];" -ForegroundColor DarkGray
}
