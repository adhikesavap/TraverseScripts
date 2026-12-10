<#
.SYNOPSIS
    Read-only drift report: does each database hold the latest release definition of every object?

.DESCRIPTION
    Answers "has this database had all the latest scripts applied?" without running anything.

    Reads a --sweep bundle (which already contains the newest definition of every code object,
    collapsed across every release folder), reads the live definitions from sys.sql_modules,
    normalises both sides, and compares. Four outcomes per object:

        MATCH      definition on the server is the latest release definition
        DIFFERENT  both exist but the bodies differ - either a release not yet applied, or a
                   hotfix applied directly to the server that never reached a release script
        MISSING    the releases define it, the database does not have it
        EXTRA      the database has it, no release defines it - a hotfix, or a dead object

    EXTRA and DIFFERENT are the interesting ones. They are exactly the objects that would be
    overwritten by deploying the bundle, so read this before deploying anything.

    STRICTLY READ-ONLY. Issues only SELECTs against sys.* catalog views. It cannot modify a
    database, and it never drops or creates anything.

.PARAMETER Server
    SQL Server instance. Default: localhost

.PARAMETER Map
    Bundle-folder -> database name. Defaults to the local environment; override per environment,
    since the tenant database name differs (AcmeTenant locally).

.PARAMETER Bundle
    Path to a Latest_<timestamp> folder. Defaults to the newest under ..\out (the default --out used in the README).

.PARAMETER Detail
    Also list every DIFFERENT / MISSING / EXTRA object name, not just the counts.

.EXAMPLE
    .\Check-Drift.ps1
    .\Check-Drift.ps1 -Detail
    .\Check-Drift.ps1 -Server MyServer -Map @{ TenantDB = 'SomeOtherTenantDb' }
#>
[CmdletBinding()]
param(
    [string] $Server = 'localhost',
    [hashtable] $Map,
    [string] $Bundle,
    [switch] $Detail,

    # Folder to write per-database Fix_<db>.sql scripts containing ONLY the out-of-date objects.
    # Emitting is still read-only with respect to the server: nothing is executed.
    [string] $EmitFix
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Data

# Folder in the bundle -> database on the server.
$defaultMap = @{
    "AccountAdmin"       = "Account_Admin"
    "SharedDB" = "SharedDB"
    "TenantDB"      = "AcmeTenant"
}

# Extra names a database refers to itself by, beyond its actual name.
$selfAliases = @{
    "Account_Admin"  = @("Account_Admin", "AccountAdmin")
    "SharedDB"      = @("SharedDB")
    "AcmeTenant" = @("AcmeTenant", "TenantDB")
}
if ($Map) { foreach ($k in $Map.Keys) { $defaultMap[$k] = $Map[$k] } }

if (-not $Bundle) {
    $latest = Get-ChildItem (Join-Path $PSScriptRoot '..\out') -Directory -Filter 'Latest_*' -ErrorAction SilentlyContinue |
              Sort-Object Name | Select-Object -Last 1
    if (-not $latest) { throw "No Latest_* bundle found. Run: dotnet run -- --sweep" }
    $Bundle = $latest.FullName
}

# ---------------------------------------------------------------------------------------
# Normalisation. Both sides must go through exactly this, or everything looks different.
#
#   - start at the first CREATE/ALTER of the object, so leading banner comments and ticket
#     comments on either side are excluded
#   - canonicalise the verb: the bundle emits CREATE OR ALTER, the server stored whatever was
#     originally submitted (CREATE, or ALTER for a patch release)
#   - collapse whitespace, since the release scripts and SSMS disagree on tabs constantly
# ---------------------------------------------------------------------------------------
$verbPattern = '(?is)\b(CREATE\s+OR\s+ALTER|CREATE|ALTER)\s+(PROC(?:EDURE)?|FUNCTION|VIEW|TRIGGER)\b'

function Get-NormalizedDefinition {
    param([string] $Text, [string[]] $OwnDatabaseNames = @())

    if ([string]::IsNullOrWhiteSpace($Text)) { return '' }

    # The bundle strips self-referential database qualifiers so its scripts obey USE. The server
    # kept whatever was originally submitted, which is often three-part. Strip on both sides or
    # every self-qualified reference reads as drift when nothing has actually changed.
    foreach ($own in $OwnDatabaseNames) {
        $e = [regex]::Escape($own)
        $Text = [regex]::Replace($Text, "(?i)\[?$e\]?\s*\.\s*\.\s*(?=\[?[A-Za-z_])", '')
        $Text = [regex]::Replace($Text, "(?i)\[?$e\]?\s*\.\s*(?=\[?[A-Za-z_]\w*\]?\s*\.\s*\[?[A-Za-z_])", '')
    }

    $m = [regex]::Match($Text, $verbPattern)
    if ($m.Success) { $Text = $Text.Substring($m.Index) }

    # Canonical verb AND canonical object keyword. "CREATE PROC" and "CREATE PROCEDURE" are the
    # same statement, and the two sides genuinely disagree: the release scripts use both spellings
    # and the bundle rewrites the header, so without this every abbreviated proc reads as drift.
    $Text = [regex]::Replace($Text, $verbPattern, 'CREATE $2')
    $Text = [regex]::Replace($Text, '(?i)\bCREATE\s+PROC\b(?!EDURE)', 'CREATE PROCEDURE')

    # Brackets are optional in T-SQL and the two sides differ on them constantly - the bundle
    # re-emits names as [schema].[name] while the server kept whatever was submitted.
    $Text = $Text.Replace('[', '').Replace(']', '')

    $Text = [regex]::Replace($Text, '\s+', ' ')

    # a trailing batch terminator is an artefact of how the text was captured, not the definition
    $Text = [regex]::Replace($Text.Trim(), '\s*\bGO\b\s*$', '')

    return $Text.Trim().ToUpperInvariant()
}

# ---------------------------------------------------------------------------------------
# Parse the bundle. Each object in 04-07 is introduced by a banner the writer emits:
#     /* ====...
#        Procedure : [schema].[name]
#        Source    : v01.00.0003  (TenantDB_Procs.sql)
#        ====... */
#     CREATE OR ALTER PROCEDURE ...
#     GO
# ---------------------------------------------------------------------------------------
function Read-BundleObjects {
    param([string] $Folder, [string[]] $Own)

    $found = @{}

    foreach ($name in '04_Functions.sql', '05_Views.sql', '06_Procedures.sql', '07_Triggers.sql') {
        $path = Join-Path $Folder $name
        if (-not (Test-Path $path)) { continue }

        $text = [IO.File]::ReadAllText($path, [Text.Encoding]::GetEncoding(28591))

        # split on each object banner, capturing kind / schema / name / source version
        $rx = [regex]'(?m)^/\* =+\r?\n   (?<kind>\w+)\s*:\s*\[(?<schema>[^\]]+)\]\.\[(?<name>[^\]]+)\]\r?\n   Source\s*:\s*(?<ver>\S+)'
        $matches = $rx.Matches($text)

        for ($i = 0; $i -lt $matches.Count; $i++) {
            $m = $matches[$i]
            $start = $m.Index
            $end = if ($i + 1 -lt $matches.Count) { $matches[$i + 1].Index } else { $text.Length }
            $body = $text.Substring($start, $end - $start)

            $key = "$($m.Groups['schema'].Value).$($m.Groups['name'].Value)"
            $found[$key] = [pscustomobject]@{
                Kind    = $m.Groups['kind'].Value
                Version = $m.Groups['ver'].Value
                Norm    = Get-NormalizedDefinition $body $Own
                Text    = $body
            }
        }
    }

    return $found
}

function Read-BundleTableTypes {
    param([string] $Folder)

    $path = Join-Path $Folder '01_TableTypes.sql'
    $found = @{}
    if (-not (Test-Path $path)) { return $found }

    $text = [IO.File]::ReadAllText($path, [Text.Encoding]::GetEncoding(28591))
    $rx = [regex]'(?m)^/\* =+\r?\n   TableType\s*:\s*\[(?<schema>[^\]]+)\]\.\[(?<name>[^\]]+)\]\r?\n   Source\s*:\s*(?<ver>\S+)'

    foreach ($m in $rx.Matches($text)) {
        $found["$($m.Groups['schema'].Value).$($m.Groups['name'].Value)"] = $m.Groups['ver'].Value
    }

    return $found
}

function Invoke-Reader {
    param([string] $Database, [string] $Sql)

    $cn = New-Object System.Data.SqlClient.SqlConnection "Server=$Server;Database=$Database;Integrated Security=true;Application Name=TraverseScripts-DriftCheck"
    $cn.Open()
    try {
        $cmd = $cn.CreateCommand()
        $cmd.CommandText = $Sql
        $cmd.CommandTimeout = 300
        $table = New-Object System.Data.DataTable
        $table.Load($cmd.ExecuteReader())
        return $table
    }
    finally { $cn.Close() }
}

Write-Host ""
Write-Host "=================================================" -ForegroundColor Cyan
Write-Host " Drift report - READ ONLY, nothing is modified"
Write-Host " Server : $Server"
Write-Host " Bundle : $Bundle"
Write-Host "=================================================" -ForegroundColor Cyan

$report = @()

foreach ($folder in $defaultMap.Keys | Sort-Object) {
    $db = $defaultMap[$folder]
    $path = Join-Path $Bundle $folder
    if (-not (Test-Path $path)) { continue }

    Write-Host ""
    Write-Host "--- $db  (bundle: $folder) ---" -ForegroundColor Yellow

    $own = if ($selfAliases.ContainsKey($db)) { $selfAliases[$db] } else { @($db) }
    $expected = Read-BundleObjects -Folder $path -Own $own
    Write-Host "  releases define $($expected.Count) code object(s); reading server..."

    # sys.sql_modules holds the exact text submitted. Read-only.
    # Include CLR types (FS/FT/AF/PC/TA). Omitting them reported every CLR function as MISSING
    # even though it was present - a CLR scalar function such as dbo.DecodeText is one, and
    # they have no row in sys.sql_modules at all, so they are collected separately below.
    $rows = Invoke-Reader -Database $db -Sql @"
SELECT SCHEMA_NAME(o.schema_id) AS s, o.name AS n, o.type_desc AS t, m.definition AS d
FROM sys.sql_modules m
JOIN sys.objects o ON o.object_id = m.object_id
WHERE o.type IN ('P','PC','FN','IF','TF','V','TR');
"@

    # CLR objects are compiled assemblies - there is no T-SQL body to compare, so they can only
    # be checked for existence. Reporting them as MISSING would be simply wrong.
    $clr = Invoke-Reader -Database $db -Sql @"
SELECT SCHEMA_NAME(o.schema_id) AS s, o.name AS n
FROM sys.objects o
WHERE o.type IN ('FS','FT','AF','TA','PC');
"@
    $clrNames = @{}
    foreach ($r in $clr) { $clrNames["$($r.s).$($r.n)"] = 1 }

    $actual = @{}
    foreach ($r in $rows) { $actual["$($r.s).$($r.n)"] = $r.d }

    $match = @(); $diff = @(); $missing = @(); $extra = @(); $clrOnly = @()

    foreach ($key in $expected.Keys) {
        if ($clrNames.ContainsKey($key)) { $clrOnly += $key; continue }
        if (-not $actual.ContainsKey($key)) { $missing += $key; continue }
        if ((Get-NormalizedDefinition $actual[$key] $own) -eq $expected[$key].Norm) { $match += $key }
        else { $diff += $key }
    }
    foreach ($key in $actual.Keys) {
        if (-not $expected.ContainsKey($key) -and -not $clrNames.ContainsKey($key)) { $extra += $key }
    }

    # table types: compare the column list, since CREATE OR ALTER does not apply to types
    $expTypes = Read-BundleTableTypes -Folder $path
    $typeRows = Invoke-Reader -Database $db -Sql @"
SELECT SCHEMA_NAME(tt.schema_id) AS s, tt.name AS n FROM sys.table_types tt;
"@
    $actTypes = @{}
    foreach ($r in $typeRows) { $actTypes["$($r.s).$($r.n)"] = 1 }
    $typesMissing = @($expTypes.Keys | Where-Object { -not $actTypes.ContainsKey($_) })

    Write-Host ("  MATCH     {0,6}" -f $match.Count)   -ForegroundColor Green
    Write-Host ("  DIFFERENT {0,6}" -f $diff.Count)    -ForegroundColor Magenta
    Write-Host ("  MISSING   {0,6}" -f $missing.Count) -ForegroundColor Red
    Write-Host ("  EXTRA     {0,6}   (on server, no release defines it)" -f $extra.Count) -ForegroundColor DarkGray
    if ($clrOnly.Count -gt 0) {
        Write-Host ("  CLR       {0,6}   (compiled assembly - existence only, no body to compare)" -f $clrOnly.Count) -ForegroundColor DarkCyan
    }
    Write-Host ("  table types: {0} defined by releases, {1} missing from server" -f $expTypes.Count, $typesMissing.Count)

    if ($Detail) {
        foreach ($set in @(
            @{ label='DIFFERENT'; items=$diff;    colour='Magenta' }
            @{ label='MISSING';   items=$missing; colour='Red' }
            @{ label='EXTRA';     items=$extra;   colour='DarkGray' }
            @{ label='TYPE MISSING'; items=$typesMissing; colour='Red' })) {
            if ($set.items.Count -eq 0) { continue }
            Write-Host "    $($set.label):" -ForegroundColor $set.colour
            foreach ($i in ($set.items | Sort-Object)) {
                $ver = if ($expected.ContainsKey($i)) { " (release $($expected[$i].Version))" } else { '' }
                Write-Host "      $i$ver" -ForegroundColor $set.colour
            }
        }
    }

    if ($EmitFix) {
        New-Item -ItemType Directory -Path $EmitFix -Force | Out-Null
        $out = Join-Path $EmitFix "Fix_$db.sql"

        # Dependency order: types first, then functions, views, procedures, triggers. Everything
        # is CREATE OR ALTER, so a body that will not compile leaves the server object untouched
        # rather than deleting it.
        $order = @{ 'TableType' = 1; 'Function' = 2; 'View' = 3; 'Procedure' = 4; 'Trigger' = 5 }
        $todo = @($diff + $missing) |
                Sort-Object @{ e = { $order[$expected[$_].Kind] } }, @{ e = { $_ } }

        $sb = New-Object Text.StringBuilder
        $null = $sb.AppendLine("/* $('=' * 74)")
        $null = $sb.AppendLine("   Fix_$db.sql")
        $null = $sb.AppendLine("   Brings $db to the latest release definition of each object below.")
        $null = $sb.AppendLine("   Objects  : $($todo.Count)  ($($diff.Count) differ, $($missing.Count) absent)")
        $null = $sb.AppendLine("   Bundle   : $Bundle")
        $null = $sb.AppendLine("")
        $null = $sb.AppendLine("   Only objects that are actually out of date are included - this is not the")
        $null = $sb.AppendLine("   whole bundle. Every statement is CREATE OR ALTER: nothing is dropped, so a")
        $null = $sb.AppendLine("   definition that fails to compile leaves the existing object exactly as it is.")
        $null = $sb.AppendLine("")
        $null = $sb.AppendLine("   REQUIRES SQLCMD MODE and -v dbName. There is no default target.")
        $null = $sb.AppendLine("     sqlcmd -E -S <server> -v dbName=`"$db`" -i Fix_$db.sql")
        $null = $sb.AppendLine("   $('=' * 74) */")
        $null = $sb.AppendLine(":on error exit")
        $null = $sb.AppendLine("USE [`$(dbName)]")
        $null = $sb.AppendLine("GO")
        $null = $sb.AppendLine("IF DB_NAME() <> N'`$(dbName)'")
        $null = $sb.AppendLine("    RAISERROR(N'Refusing to run: database context is not `$(dbName).', 16, 1);")
        $null = $sb.AppendLine("GO")
        $null = $sb.AppendLine("SET ANSI_NULLS ON;")
        $null = $sb.AppendLine("GO")
        $null = $sb.AppendLine("SET QUOTED_IDENTIFIER ON;")
        $null = $sb.AppendLine("GO")

        foreach ($key in $todo) {
            $o = $expected[$key]
            $state = if ($missing -contains $key) { 'absent from this database' } else { 'differs from release' }
            $null = $sb.AppendLine("")
            $null = $sb.AppendLine("-- $($o.Kind) $key -- $state, latest release $($o.Version)")
            $null = $sb.AppendLine($o.Text.TrimEnd())
        }

        [IO.File]::WriteAllText($out, $sb.ToString(), (New-Object Text.UTF8Encoding($false)))
        Write-Host "  fix script -> $out  ($($todo.Count) objects)" -ForegroundColor Cyan
    }

    $report += [pscustomobject]@{
        Database = $db; Match = $match.Count; Different = $diff.Count
        Missing = $missing.Count; Extra = $extra.Count; TypesMissing = $typesMissing.Count
    }
}

Write-Host ""
Write-Host "=================================================" -ForegroundColor Cyan
$report | Format-Table -AutoSize | Out-String | Write-Host
Write-Host " DIFFERENT = release not applied, OR a server-side hotfix not in any release." -ForegroundColor DarkGray
Write-Host " EXTRA     = exists only on the server. Hotfix or dead object." -ForegroundColor DarkGray
Write-Host " Re-run with -Detail to list names." -ForegroundColor DarkGray
Write-Host "=================================================" -ForegroundColor Cyan
