# TraverseScripts

A .NET 10 command-line tool that **walks a versioned SQL release tree** (`v01.00.0000`,
`v01.00.0001`, …) and turns years of incremental migration scripts into something you can
actually use:

- the **current definition of any stored procedure**, with its dependencies and the schema they touch;
- a **"latest runnable" bundle** of every database, collapsed and numbered in run order;
- **idempotent baseline scripts** read from a live server's catalogs;
- a **safe, stop-on-error deployer** that reproduces a legacy batch runner's exact order;
- a **drift check** that compares a live database with the release history.

It never edits your scripts. Only two modes touch a server (baseline and verify read `sys.*`; deploy
runs SQL, and says so loudly).

```
samples/releases/            a synthetic 4-release tree to try it on (no real data)
src/TraverseScripts/         the tool
tests/TraverseScripts.Tests/ 86 NUnit tests
scripts/                     Check-Drift.ps1, Run-SweepTest.ps1
```

## Quick start

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download). `sqlcmd` is needed only for deploy mode.

```powershell
dotnet build
dotnet test

cd src/TraverseScripts

# Mode 1 - extract the procedures listed in Modules/Orders.txt, with dependencies and schema
dotnet run -- --root ../../samples/releases --out ../../out --module Orders

# Mode 2 - the latest runnable bundle for every database
dotnet run -- --root ../../samples/releases --out ../../out --sweep
```

Open `out/Orders_<date>/Orders_Manifest.md` or `out/Latest_<timestamp>/Sweep_Manifest.md` first.

## The input: a release tree

```
releases/
  RunUpdates.bat              the runner whose order the tool can reproduce (modes 4 and 5)
  ReportJobs.sql              SQL outside the releases (found by the "supplemental" pass)
  Report Scripts/             ...and in non-release folders
  v01.00.0000/
    TenantDB_Tables.sql       <Database>_Tables*.sql       schema (CREATE / ALTER)
    TenantDB_Table_Types.sql  <Database>_Table_Types*.sql  table types
    TenantDB_Procs.sql        <Database>_Procs*.sql        procedures, functions, views, triggers
    TenantDB_Data.sql         <Database>_Data*.sql         one-shot data migrations
    Account_Admin_*.sql       a second database
    SharedDB_*.sql            a third
  v01.00.0001/ ...
```

Files are GO-delimited T-SQL. Each release restates code objects behind a DROP guard and amends
tables incrementally; the tool is built around that asymmetry (see below). The databases and their
file globs are one small table in [`DatabaseTargets.cs`](src/TraverseScripts/DatabaseTargets.cs) -
change it to match your own naming.

## The five modes

| Mode | Command | Reads | Writes / executes |
|---|---|---|---|
| **1. Module** (default) | `--module <names>` | release files | `Output/<Module>_<date>/` |
| **2. Sweep** | `--sweep` | release files | `Output/Latest_<timestamp>/` |
| **3. Baseline** | `--baseline --baseline-server <s>` | live `sys.*` catalogs, read-only | idempotent scripts |
| **4. Deploy** | `--deploy-tenant-db --server <s> --db <d>` | `RunUpdates.bat`, release files, `SchemaChangeLog` | **runs SQL** via `sqlcmd` |
| **5. Verify** | `--verify-tenant-db --server <s> --db <d>` | live `sys.*` + a sweep bundle | `Verify_<db>_<ts>.md` |

Common flags: `--root <releases>` (default `./releases`), `--out <folder>` (default `./Output`). Run
`dotnet run -- --help` for everything.

### Mode 1 - module-scoped extraction

Put procedure names in `Modules/<Name>.txt`, one per line (`#` comments; `GetX`, `dbo.GetX` and
`[dbo].[GetX]` all work). Three passes run, and they deliberately run in **different directions**:

1. **Procedures - newest to oldest, stop early.** The first definition found is the current one.
2. **Dependencies - pattern matching.** `FROM`, `JOIN`, `INSERT`, `UPDATE`, `EXEC` and table-valued
   parameters, after comments and string literals are stripped. Temp tables, variables, CTE names and
   aliases are filtered out. Procedures built from dynamic SQL are flagged because their dependency
   list is necessarily incomplete.
3. **Schema - oldest to newest, no early exit.** A table's current shape is its `CREATE` *plus every
   `ALTER` since*. Newest-`CREATE`-wins would hand you procedures that reference columns the schema
   says do not exist.

Names no release defines are searched for in every other `.sql` file under the root (the
**supplemental** pass). With no release order to go on, the first definition in a fixed search order
is taken and every other copy is listed.

Output per module:

| File | Purpose |
|---|---|
| `<Module>_Manifest.md` | where to start: what was found, from which release, tickets, dependencies, what is missing |
| `<Module>_<Db>_Prerequisites.sql` | `CREATE TYPE`s the procedures need - **run first** |
| `<Module>_<Db>_Procs.sql` | runnable; every procedure DROP-guarded, `ALTER` normalised to `CREATE` |
| `<Module>_Supplemental_Procs.sql` | found outside the releases - review first |
| `<Module>_Schema_Reference.sql` | **read only**: each table's `CREATE` plus every `ALTER`, in order |

Release notes (ticket numbers, rationale) are carried over from the batch that dropped the procedure,
because that is where release scripts put them, not on the `CREATE`.

### Mode 2 - the latest runnable bundle

```
Latest_<timestamp>/
  00_ReadMe.md   Sweep_Manifest.md
  TenantDB/  AccountAdmin/  SharedDB/
      00_Schemas  01_TableTypes  02_Tables  03_Indexes  04_Functions  05_Views
      06_Procedures  07_Triggers  08_Data  98_Superseded  99_Unclassified  _RunAll.sql
  Supplemental/  procedures defined outside the release scripts (reference only)
```

The one idea to understand:

| Category | Treatment | Why |
|---|---|---|
| types, functions, views, procedures, triggers | **newest definition only** (`CREATE OR ALTER`) | every release restates them in full |
| schemas, tables, indexes, data | **every batch, every release, in order** | incremental migrations; the newest `CREATE TABLE` alone is missing every later column |

Duplicates are resolved in a single oldest-first pass, last write wins, keyed on
`(database, schema, name)` - all three, because the same name legitimately exists in several
databases. Section 1 of the manifest is a **coverage gate**: batches read must equal batches
accounted for, so SQL cannot go missing silently. `98_Superseded.sql` and `99_Unclassified.sql` exist
so that count balances; they are excluded from `_RunAll.sql`.

Ordering is category-major, not release-major, so use this bundle for reviewing and refreshing code
objects; use mode 4 to bring a database forward. Run a database's bundle from inside its folder:

```powershell
cd out/Latest_*/TenantDB
sqlcmd -S localhost -d MyTenant -v dbName="MyTenant" -i _RunAll.sql
```

### Mode 3 - baseline from live catalogs

`--baseline --baseline-server <name> [--baseline-map TenantDB=<db>] [--require-version <n>]`

Reconstructing desired state from hundreds of migration scripts is approximate. Reading it from
`sys.tables`, `sys.columns`, `sys.indexes`, `sys.sql_modules` and friends is exact, so this mode does
that - read-only - and writes idempotent scripts. `--require-version` refuses to generate unless the
source is at the release you expect, so a stale baseline can't be baked into an artifact every
future database inherits.

### Mode 4 - deploy one database

```powershell
dotnet run -- --deploy-tenant-db --server localhost --db MyTenant --dry-run
dotnet run -- --deploy-tenant-db --server localhost --db MyTenant
```

The release-major path. The **order comes from `RunUpdates.bat` itself**, parsed at run time (its
`if %ERRORLEVEL%==N goto install_vNNNNNNNN` jump table and its section chain), not from a second,
hand-written copy that could drift.

| Question | Answer |
|---|---|
| Current version? | `MAX(PatchNumber)` in `SchemaChangeLog` |
| Where to start? | the runner's own jump table |
| What order? | each release's `<Db>_*.sql`, in `dir /b /o:-n` order (emulated by `RunnerFileOrder`: `_` sorts before letters) |
| How is a file run? | `sqlcmd -b -r0 -d <db> -v tdbName=<db>` in the release folder |
| If a file fails? | **stop**, report, exit `2` - the legacy runner's loop ignored the exit code and carried on |

Safety, before anything executes: it prints the server and what the server says its name is, the
database, login, and the full plan; refuses system databases, other databases' targets and anything
without a `SchemaChangeLog`; refuses if `DB_NAME()` is not the requested database, or it is offline
or read-only; refuses if any planned script contains a live `USE` of another database; refuses if the
runner has no jump for the current version or a shape it cannot reproduce rather than guessing; and
makes you **type the database name** to confirm. Passwords never go on the command line - they come
from `SQLCMDPASSWORD` or a hidden prompt. `--create` builds a database that does not exist from
`v01.00.0000`.

Exit codes: `0` deployed / dry run, `1` refused before executing, `2` a script failed (database may
be partly updated; rerun to resume), `3` cancelled.

### Mode 5 - verify a live database

`--verify-tenant-db --server <s> --db <d> [--bundle <path>]` compares a live database with the newest
sweep bundle on a read-only connection and writes a Markdown report (exit `0` none, `2` differences,
`1` could not run).

| Finding | Exactness |
|---|---|
| Missing / extra / different procedure, function, view, trigger (definitions normalised exactly as `scripts/Check-Drift.ps1` does) | exact |
| Missing / extra / different table type | exact |
| Missing / extra table or column (static replay of CREATE / ALTER / DROP / `sp_rename`) | approximate |

Objects a later release dropped are not expected; if still present they are reported as extra. "No
difference" means agreement on what was compared - never proof the database equals the history.

## How it works

| Area | Files |
|---|---|
| Lexing and scanning | `SqlLexer` (nesting block comments, strings, matching parens), `SqlScanner` (batch splitting, object identity, byte-exact Latin-1 round trip), `DependencyDetector` |
| Extraction | `Program`, `ScriptWriter`, `ManifestWriter`, `SweepExtractor`, `SweepStreams`, `SupplementalSources`, `SupplementalSweep`, `VersionCatalog` |
| Schema replay and drift | `ExpectedSchema` (`TableReplay`, `DefinitionNormalizer`), `TenantDbVerifier` |
| Baseline | `BaselineReader`, `BaselineModel`, `BaselineWriter`, `BaselineExtractor` |
| Runner and deploy | `RunnerScript`, `RunnerFileOrder`, `DeploymentPlanner`, `ReleaseHistory`, `ReleaseScripts`, `TenantDbDeployer`, `TenantDbServer`, `SqlcmdExecutor`, `SqlLogin` |

Details worth knowing:

- **Comment- and string-aware scanning.** Parenthesis matching and keyword detection ignore comments
  and literals; a `)` inside a `--` comment used to truncate a table type mid-column.
- **Neutralised batches.** A batch that adds columns and then ends with an unrelated `DROP` of a real
  object is emitted fully commented in reference files, so it stays readable but cannot execute.
- **Pluggable dependency detection.** `RegexDependencyDetector` implements `IDependencyDetector`; a
  parser-based implementation can replace it without touching anything else.
- **Testable seams.** `ISqlcmdExecutor`, `ITenantDbServer` and `IOperatorConsole` let the deployer's
  safety checks be tested without a server.

## Limitations

1. **Release history, not production truth.** The authoritative definition of a live object is
   `sys.sql_modules`. Hotfixes applied outside the release folders are invisible here.
2. **Dependency lists are a floor, not a ceiling.** Dynamic SQL is invisible to pattern matching; it
   is flagged, not solved.
3. **Replayed schema misses out-of-band changes** that were never in a release script.
4. **Sweep data scripts (`08_Data.sql`) are one-shot migrations** and not idempotent. The sweep never
   connects to a server; that a script was emitted is no evidence it compiles.
5. Deploy, baseline and verify are unit-tested with fakes; the real-server tests are opt-in (above).
   Try them on a disposable database before trusting them with a real one.

## Scripts

- `scripts/Run-SweepTest.ps1` - runs each database's `_RunAll.sql` into a **new, empty** scratch database (it refuses to reuse an existing one), so you learn whether the emitted bundle really compiles and runs in the order it claims.
- `scripts/Check-Drift.ps1` - compares a live database's modules with a bundle (PowerShell version of mode 5's exact checks).

Both default to the `out/` folder used above.

## Tests

```powershell
dotnet test
```

86 NUnit tests: the lexer and scanner, dependency detection, `CREATE TYPE` extraction, table replay,
runner parsing and `dir /o:-n` file ordering (including a check of every sample release folder against
the real `cmd dir`), the deployer's refusals and resume behaviour, verify comparison, and an end-to-end
sweep and module run over `samples/releases`. A further set that drives the real `sqlcmd` against a
server is marked explicit and never runs by default:

```powershell
$env:TRAVERSE_SERVER = "localhost"; $env:TRAVERSE_DB = "MyTenant"
dotnet test --filter TestCategory=LiveSql
```

## License

MIT - see [LICENSE](LICENSE).
