using System.Text;

namespace TraverseScripts;

/// <summary>
/// Writes the agent-facing index. This is the artifact a module agent should read first:
/// it maps every procedure to its source release and its dependencies, and is explicit
/// about what could NOT be found, so the agent knows where its knowledge stops.
/// </summary>
internal static class ManifestWriter
{
    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// The sweep's accountability report. Its first section is the point of the whole thing:
    /// batches read versus batches written. A bundle whose coverage does not balance has
    /// silently lost SQL, and a batch you never knew was missing is the worst failure mode
    /// this tool has.
    /// </summary>
    public static void WriteSweepManifest(
        string path,
        DatabaseTarget[] targets,
        SweepResult result,
        string sqlRoot)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# SQL Sweep Manifest");
        sb.AppendLine();
        sb.AppendLine($"Generated `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` from `{sqlRoot}`.");
        sb.AppendLine($"Swept **{result.VersionsScanned} releases**, `{result.FirstVersion}` → `{result.LastVersion}`.");
        sb.AppendLine();

        AppendCoverage(sb, targets, result);
        AppendPerDatabase(sb, targets, result);
        AppendCrossDatabaseDuplicates(sb, result);
        AppendUseCrossCheck(sb, result);
        AppendExcluded(sb, result);
        AppendInferredSchema(sb, targets, result);
        AppendBlindSpots(sb);

        File.WriteAllText(path, sb.ToString(), NoBom);
    }

    private static void AppendCoverage(StringBuilder sb, DatabaseTarget[] targets, SweepResult result)
    {
        bool balanced = targets.All(t => result.For(t.Name) is { } s && s.BatchesRead == s.BatchesAccounted);

        sb.AppendLine("## 1. Coverage — the gate");
        sb.AppendLine();
        sb.AppendLine("Every GO-delimited batch read from a release script must be accounted for: either");
        sb.AppendLine("written to an output file, or deliberately superseded. **Read** and **Accounted** must");
        sb.AppendLine("be equal. A gap means SQL went missing with no other trace.");
        sb.AppendLine();
        sb.AppendLine("| Database | Batches read | Accounted | Balanced | → written | → superseded by a newer release |");
        sb.AppendLine("|---|---:|---:|---|---:|---:|");

        foreach (var target in targets)
        {
            var sweep = result.For(target.Name);
            bool ok = sweep.BatchesRead == sweep.BatchesAccounted;
            int written = sweep.BatchesAccounted - sweep.SupersededByNewerRelease;

            sb.AppendLine($"| {target.Name} | {sweep.BatchesRead:N0} | {sweep.BatchesAccounted:N0} "
                + $"| {(ok ? "yes" : $"**NO — {sweep.BatchesRead - sweep.BatchesAccounted:N0} lost**")} "
                + $"| {written:N0} | {sweep.SupersededByNewerRelease:N0} |");
        }

        sb.AppendLine();
        sb.AppendLine(balanced
            ? "**Coverage balances.** Every batch read was either written or explicitly superseded."
            : "**COVERAGE DOES NOT BALANCE. Do not deploy this bundle** — batches were read but neither "
              + "written nor superseded, which means SQL is missing with no other trace.");
        sb.AppendLine();
        sb.AppendLine("### Why \"written\" is smaller than \"read\"");
        sb.AppendLine();
        sb.AppendLine("The superseded column is the collapse doing its job. A procedure redefined in 40");
        sb.AppendLine("releases is read 40 times and written once; the other 39 bodies are older versions of");
        sb.AppendLine("the same object and are meant to be discarded. This is why the bundle is smaller than");
        sb.AppendLine("the release corpus it came from, and it applies only to the collapsible kinds — types,");
        sb.AppendLine("functions, views, procedures and triggers. Tables, indexes and data are never");
        sb.AppendLine("superseded; every one of their batches is written.");
        sb.AppendLine();
    }

    private static void AppendPerDatabase(StringBuilder sb, DatabaseTarget[] targets, SweepResult result)
    {
        sb.AppendLine("## 2. What each database got");
        sb.AppendLine();

        foreach (var target in targets)
        {
            var sweep = result.For(target.Name);
            var files = result.Files.Where(f => f.Database == target.Name).ToList();

            sb.AppendLine($"### {target.Name}");
            sb.AppendLine();
            sb.AppendLine($"{files.Count:N0} release file(s), {files.Sum(f => f.Bytes) / 1024 / 1024:N0} MB read.");
            sb.AppendLine();
            sb.AppendLine("| File | Objects / batches | Treatment |");
            sb.AppendLine("|---|---:|---|");

            foreach (var category in SweepRouting.InRunOrder)
            {
                int n = sweep.Count(category);

                if (n == 0)
                    continue;

                bool collapsed = sweep.Collapsed.Values.Any(b => SweepRouting.CategoryOf(b.Kind) == category);

                sb.AppendLine($"| `{SweepRouting.FileName(category)}` | {n:N0} | "
                    + (collapsed ? "newest definition each" : "cumulative replay") + " |");
            }

            sb.AppendLine();
            sb.AppendLine($"`{SweepRouting.FileName(SweepCategory.Superseded)}` and "
                + $"`{SweepRouting.FileName(SweepCategory.Unclassified)}` are **not** in `_RunAll.sql`.");
            sb.AppendLine();

            if (sweep.SelfQualifiersStripped > 0)
            {
                sb.AppendLine($"#### Self-referential database qualifiers removed — "
                    + $"{sweep.SelfQualifiersStripped:N0}, across {sweep.SelfQualifierSources.Count} file(s)");
                sb.AppendLine();
                sb.AppendLine("**This is the only place the sweep does not emit a batch verbatim, and it is a**");
                sb.AppendLine("**safety fix.** Some release scripts fully qualify their own objects:");
                sb.AppendLine();
                sb.AppendLine("```sql");
                sb.AppendLine("alter table [tenantdb].[dbo].Orders alter column Status ...");
                sb.AppendLine("```");
                sb.AppendLine();
                sb.AppendLine("A three-part name binds to the database it names and **ignores `USE` entirely**, so");
                sb.AppendLine("a bundle pointed at a scratch copy would reach across and modify the real database.");
                sb.AppendLine("A live database can therefore be altered by a run whose `USE` named a scratch");
                sb.AppendLine("database. The qualifier is now stripped so the statement obeys `USE`.");
                sb.AppendLine();
                sb.AppendLine("Only this database's *own* names are stripped. Qualifiers naming a different");
                sb.AppendLine("database are genuine cross-database references and are left untouched.");
                sb.AppendLine();
            }

            if (sweep.CrossDatabaseRefs.Count > 0)
            {
                sb.AppendLine($"#### Cross-database references left as written — {sweep.CrossDatabaseRefs.Count}");
                sb.AppendLine();
                sb.AppendLine("These name one of the other configured databases. They are **not** rewritten —");
                sb.AppendLine("repointing one silently would be worse than the problem — so they will bind to that");
                sb.AppendLine("database wherever this bundle runs. Check them before running against a scratch copy.");
                sb.AppendLine();

                foreach (string entry in sweep.CrossDatabaseRefs)
                    sb.AppendLine($"- `{entry}`");

                sb.AppendLine();
            }

            if (sweep.TableDrops.Count > 0)
            {
                sb.AppendLine($"#### Batches that drop a real table — {sweep.TableDrops.Count}");
                sb.AppendLine();
                sb.AppendLine("These are **left runnable** and are included in `_RunAll.sql`. Each drops a real");
                sb.AppendLine("table before redefining it, so commenting it out would remove the `CREATE` too and");
                sb.AppendLine("leave no table at all. The drop was correct at its own release; replaying it onto a");
                sb.AppendLine("database that **already holds rows in that table will destroy them**. Read these");
                sb.AppendLine("before running `02_Tables.sql` against anything you care about.");
                sb.AppendLine();

                foreach (string entry in sweep.TableDrops)
                    sb.AppendLine($"- `{entry}`");

                sb.AppendLine();
            }

            if (sweep.UnclassifiedSources.Count > 0)
            {
                sb.AppendLine($"<details><summary>{sweep.UnclassifiedSources.Count} source file(s) contributed "
                    + "unclassified batches</summary>");
                sb.AppendLine();

                foreach (string source in sweep.UnclassifiedSources)
                    sb.AppendLine($"- `{source}`");

                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }
        }
    }

    /// <summary>
    /// Names defined in more than one database. This section is the visible proof that the
    /// collapse key includes the database: keying on schema+name alone silently dropped one of
    /// every pair here, and never reported it missing.
    /// </summary>
    private static void AppendCrossDatabaseDuplicates(StringBuilder sb, SweepResult result)
    {
        var byName = new Dictionary<string, List<(string Database, ExtractedBatch Batch)>>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var sweep in result.Databases)
        {
            foreach (var batch in sweep.Collapsed.Values)
            {
                string key = batch.Ref.Name;

                if (!byName.TryGetValue(key, out var list))
                    byName[key] = list = [];

                list.Add((sweep.Name, batch));
            }
        }

        var shared = byName
            .Where(kv => kv.Value.Select(v => v.Database).Distinct().Count() > 1)
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        sb.AppendLine("## 3. Objects defined in more than one database");
        sb.AppendLine();

        if (shared.Count == 0)
        {
            sb.AppendLine("None.");
            sb.AppendLine();
            return;
        }

        sb.AppendLine($"**{shared.Count:N0} name(s)** exist in two or more databases. Each is emitted to every");
        sb.AppendLine("database that defines it, because they are genuinely different objects that happen to");
        sb.AppendLine("share a name.");
        sb.AppendLine();
        sb.AppendLine("| Object | Databases (with source release) |");
        sb.AppendLine("|---|---|");

        foreach (var (name, copies) in shared)
        {
            string where = string.Join(", ", copies
                .OrderBy(c => c.Database, StringComparer.OrdinalIgnoreCase)
                .Select(c => $"{c.Database} `{c.Batch.Version}`"));

            sb.AppendLine($"| `{name}` | {where} |");
        }

        sb.AppendLine();
    }

    private static void AppendUseCrossCheck(StringBuilder sb, SweepResult result)
    {
        var mismatches = result.Files.Where(f => !f.UseAgreesWithFilename).ToList();

        sb.AppendLine("## 4. USE-statement cross-check");
        sb.AppendLine();
        sb.AppendLine("Routing is by **filename prefix**, because that is what `RunUpdates.bat` globs on");
        sb.AppendLine("(`set FILENAME=%DBNAME%_*`). TenantDB scripts cannot be routed by `USE` at all — being");
        sb.AppendLine("multi-tenant they say `USE $(tdbName)`, a SQLCMD variable, not a database name.");
        sb.AppendLine();
        sb.AppendLine("This check reads each file's own `USE` line and flags any that disagrees with the prefix");
        sb.AppendLine("it was routed by. An empty list means the two signals agree everywhere.");
        sb.AppendLine();

        if (mismatches.Count == 0)
        {
            sb.AppendLine($"**No disagreements** across {result.Files.Count:N0} files.");
            sb.AppendLine();
            return;
        }

        sb.AppendLine($"**{mismatches.Count:N0} file(s) disagree** — each is worth a look, as it suggests a");
        sb.AppendLine("script filed under the wrong prefix upstream.");
        sb.AppendLine();
        sb.AppendLine("| Release | File | Routed to | Its USE line |");
        sb.AppendLine("|---|---|---|---|");

        foreach (var f in mismatches.OrderBy(f => f.Version).ThenBy(f => f.FileName))
            sb.AppendLine($"| `{f.Version}` | `{f.FileName}` | {f.Database} | `{f.FirstUseLine ?? "(none)"}` |");

        sb.AppendLine();
    }

    private static void AppendExcluded(StringBuilder sb, SweepResult result)
    {
        sb.AppendLine("## 5. Files in release folders that were NOT swept");
        sb.AppendLine();
        sb.AppendLine("These matched none of the three database globs — and therefore none of");
        sb.AppendLine("`RunUpdates.bat`'s globs either, so the runner never executes them. A leading `_`");
        sb.AppendLine("is enough to exclude a file from `%DBNAME%_*`. They are listed rather than");
        sb.AppendLine("included, so the omission is a decision you can see and disagree with.");
        sb.AppendLine();

        if (result.UnmatchedFiles.Count == 0)
        {
            sb.AppendLine("None — every `.sql` in every release folder was claimed by a database.");
            sb.AppendLine();
            return;
        }

        sb.AppendLine($"<details><summary>{result.UnmatchedFiles.Count:N0} file(s) skipped</summary>");
        sb.AppendLine();

        foreach (string file in result.UnmatchedFiles)
            sb.AppendLine($"- `{file}`");

        sb.AppendLine();
        sb.AppendLine("</details>");
        sb.AppendLine();
    }

    private static void AppendInferredSchema(StringBuilder sb, DatabaseTarget[] targets, SweepResult result)
    {
        var all = targets
            .SelectMany(t => result.For(t.Name).InferredSchema.Select(s => (t.Name, Entry: s)))
            .ToList();

        sb.AppendLine("## 6. Objects whose schema was guessed");
        sb.AppendLine();
        sb.AppendLine("When a DDL header names no schema, the scanner assumes `dbo`. That guess is then");
        sb.AppendLine("written into the emitted `OBJECT_ID(N'[dbo].[X]')` guard — so if the object really lives");
        sb.AppendLine("in `Tenant_Data`, the guard quietly matches nothing and the following `CREATE` makes a");
        sb.AppendLine("**duplicate in the wrong schema**. Worth scanning this list before running.");
        sb.AppendLine();

        if (all.Count == 0)
        {
            sb.AppendLine("None — every definition named its schema explicitly.");
            sb.AppendLine();
            return;
        }

        sb.AppendLine($"<details><summary>{all.Count:N0} object(s) with an assumed <code>dbo</code></summary>");
        sb.AppendLine();

        foreach (var (database, entry) in all)
            sb.AppendLine($"- **{database}** — `{entry}`");

        sb.AppendLine();
        sb.AppendLine("</details>");
        sb.AppendLine();
    }

    private static void AppendBlindSpots(StringBuilder sb)
    {
        sb.AppendLine("## 7. Known blind spots");
        sb.AppendLine();
        sb.AppendLine("1. **Release history is not production truth.** These are the scripts that shipped.");
        sb.AppendLine("   Hotfixes applied out of band, and anything changed directly on a server, are not");
        sb.AppendLine("   here. `sys.sql_modules` is the authority for what a body actually is today.");
        sb.AppendLine("2. **Ordering is category-major, not release-major.** The runner goes Tables → Procs →");
        sb.AppendLine("   Data *per release*; this bundle groups by category across all releases. Equivalent");
        sb.AppendLine("   for code objects, not necessarily for `02_Tables` versus `08_Data`. See `00_ReadMe.md`.");
        sb.AppendLine("3. **Batch splitting is comment-blind.** Batches are split on a lone `GO` line, so a `GO`");
        sb.AppendLine("   inside a block comment or string literal mis-splits, and `GO -- note` or `GO 5` is not");
        sb.AppendLine("   recognised as a separator at all.");
        sb.AppendLine("4. **Classification is regex-based, not a T-SQL parser.** `DependencyDetector` exposes");
        sb.AppendLine("   `IDependencyDetector` as the swap point for `Microsoft.SqlServer.TransactSql.ScriptDom`");
        sb.AppendLine("   if that ever becomes worth the dependency.");
        sb.AppendLine("5. **Nothing here was executed.** The tool never connects to a database. That a script");
        sb.AppendLine("   was emitted is not evidence that it compiles — run it against a scratch restore.");
        sb.AppendLine();
    }

    public static void Write(string path, ModuleResult module, DatabaseTarget[] targets, string sqlRoot)
    {
        var sb = new StringBuilder();

        sb.AppendLine($"# {module.ModuleName} — SQL Extract Manifest");
        sb.AppendLine();
        sb.AppendLine($"Generated `{DateTime.Now:yyyy-MM-dd HH:mm:ss}` from `{sqlRoot}`.");
        sb.AppendLine();

        sb.AppendLine("## How to read this");
        sb.AppendLine();
        sb.AppendLine("Each procedure below was taken from the **newest release folder that defines it**.");
        sb.AppendLine("Bodies live in the `*_Procs.sql` files beside this manifest; dependent table and type");
        sb.AppendLine("schema lives in `*_Schema_Reference.sql`.");
        sb.AppendLine();
        sb.AppendLine("**Limitations — do not treat this as production truth:**");
        sb.AppendLine();
        sb.AppendLine("1. These are release scripts, a historical trail, not the live database. The");
        sb.AppendLine("   authoritative current body is `sys.sql_modules` on the server. Hotfixes exist");
        sb.AppendLine("   outside the versioned folders (e.g. a loose script at the root of the tree).");
        sb.AppendLine("2. Dependencies are detected by pattern matching. Dynamic SQL is invisible, so the");
        sb.AppendLine("   dependency lists are a floor, not a ceiling.");
        sb.AppendLine("3. Table schema is replayed from CREATE + later ALTERs; out-of-band manual changes");
        sb.AppendLine("   to a database will not appear.");
        sb.AppendLine();

        sb.AppendLine("## Summary");
        sb.AppendLine();
        sb.AppendLine("| | Count |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| Procedures found | {module.Procedures.Count} |");
        sb.AppendLine($"| … of which outside the release scripts | {module.ProceduresFor(SupplementalSources.Name).Count()} |");
        sb.AppendLine($"| Procedures missing | {module.Missing.Count} |");
        sb.AppendLine($"| Dependent objects extracted | {module.Schema.Count} |");
        sb.AppendLine($"| … of which views | {module.Schema.Values.Count(h => h.Kind == SqlObjectKind.View)} |");
        sb.AppendLine($"| Indexes captured | {module.Schema.Values.Sum(h => h.IndexCount)} |");
        sb.AppendLine($"| Triggers captured | {module.Schema.Values.Sum(h => h.TriggerCount)} |");
        sb.AppendLine($"| Unresolved cross-database refs | {module.UnresolvedCrossDatabase.Count} |");
        sb.AppendLine($"| Cross-database name collisions | {module.CrossDatabaseNameCollisions.Count} |");
        sb.AppendLine();

        foreach (var target in targets)
        {
            var procs = module.ProceduresFor(target.Name).ToList();

            if (procs.Count == 0)
                continue;

            if (target.Name == SupplementalSources.Name)
            {
                AppendSupplementalProcedures(sb, module.ModuleName, procs);
                continue;
            }

            sb.AppendLine($"## {target.Name} procedures ({procs.Count})");
            sb.AppendLine();
            sb.AppendLine("| Procedure | Version | Source file | Tickets | Dynamic SQL |");
            sb.AppendLine("|---|---|---|---|---|");

            foreach (var p in procs.OrderBy(p => p.Ref.Name, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine(
                    $"| `{p.Ref.Qualified}` | {p.Version}{(p.WasAlter ? " (ALTER)" : "")} | {p.SourceFile} "
                    + $"| {(p.Tickets.Count > 0 ? string.Join(" ", p.Tickets) : "")} "
                    + $"| {(p.UsesDynamicSql ? "**yes — deps incomplete**" : "")} |");

            sb.AppendLine();
        }

        var withWhy = module.Procedures.Where(p => p.Provenance is not null).ToList();

        if (withWhy.Count > 0)
        {
            sb.AppendLine("## Change history (why these versions exist)");
            sb.AppendLine();
            sb.AppendLine("Release notes taken from the DROP-guard batch that precedes each procedure in");
            sb.AppendLine("the source script — the rationale, not the code. Full text is in the `.sql` files.");
            sb.AppendLine();

            foreach (var p in withWhy.OrderBy(p => p.Ref.Name, StringComparer.OrdinalIgnoreCase))
            {
                string tickets = p.Tickets.Count > 0 ? $" — {string.Join(", ", p.Tickets)}" : string.Empty;
                sb.AppendLine($"### `{p.Ref.Qualified}` ({p.Version}){tickets}");
                sb.AppendLine();
                sb.AppendLine("```text");

                // Keep the manifest scannable; the .sql file carries the untruncated note.
                foreach (var line in Summarise(p.Provenance!, maxLines: 12))
                    sb.AppendLine(line);

                sb.AppendLine("```");
                sb.AppendLine();
            }
        }

        var dynamic = module.Procedures.Where(p => p.UsesDynamicSql).ToList();

        if (dynamic.Count > 0)
        {
            sb.AppendLine("## Procedures using dynamic SQL");
            sb.AppendLine();
            sb.AppendLine("These build SQL as strings. Detection strips string literals, so the dependency");
            sb.AppendLine("lists below are **substantially incomplete** for them — read the bodies directly.");
            sb.AppendLine();

            foreach (var p in dynamic.OrderBy(p => p.Ref.Name, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"- `{p.Ref.Qualified}`");

            sb.AppendLine();
        }

        if (module.Dependencies.Count > 0)
        {
            sb.AppendLine("## Dependency map");
            sb.AppendLine();

            foreach (var (procRef, deps) in module.Dependencies.OrderBy(d => d.Key.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (deps.Count == 0)
                    continue;

                sb.AppendLine($"### `{procRef.Qualified}`");
                sb.AppendLine();

                foreach (var group in deps.GroupBy(d => d.Kind).OrderBy(g => g.Key.ToString()))
                {
                    string names = string.Join(", ", group
                        .Select(d => $"`{d}`")
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));

                    sb.AppendLine($"- **{group.Key}**: {names}");
                }

                sb.AppendLine();
            }
        }

        if (module.Schema.Count > 0)
        {
            sb.AppendLine("## Extracted schema objects");
            sb.AppendLine();
            sb.AppendLine("| Object | Kind | Defined | ALTERs | Indexes | Triggers |");
            sb.AppendLine("|---|---|---|---|---|---|");

            foreach (var h in module.Schema.Values.OrderBy(h => h.Ref.Name, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine(
                    $"| `{h.Ref.Qualified}` | {h.Kind} | {h.Create?.Version ?? "not found"} "
                    + $"| {h.AlterCount} | {h.IndexCount} | {h.TriggerCount} |");

            sb.AppendLine();
        }

        if (module.UnresolvedCrossDatabase.Count > 0)
        {
            sb.AppendLine("## Unresolved cross-database references");
            sb.AppendLine();
            sb.AppendLine("Referenced by these procedures but owned by a database outside the configured targets.");
            sb.AppendLine();

            foreach (var name in module.UnresolvedCrossDatabase.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"- `{name}`");

            sb.AppendLine();
        }

        if (module.CrossDatabaseNameCollisions.Count > 0)
        {
            sb.AppendLine("## Cross-database name collisions");
            sb.AppendLine();
            sb.AppendLine("These bare names resolved to a real definition in more than one configured database.");
            sb.AppendLine("Unqualified references can't say which database they mean, so only the first database");
            sb.AppendLine("found (oldest release, then target order) is kept in the schema reference below - the");
            sb.AppendLine("other database's definition was **not** merged in, to avoid presenting two unrelated");
            sb.AppendLine("objects as one continuous history. Check which database the module's procedures");
            sb.AppendLine("actually mean before trusting the extracted shape.");
            sb.AppendLine();

            foreach (var name in module.CrossDatabaseNameCollisions)
                sb.AppendLine($"- {name}");

            sb.AppendLine();
        }

        if (module.Missing.Count > 0)
        {
            sb.AppendLine("## Not found");
            sb.AppendLine();
            sb.AppendLine("Requested but defined in no release script, and in no other .sql file under the SQL root");
            sb.AppendLine("(root-level scripts, non-release folders, unclaimed release-folder files were all searched).");
            sb.AppendLine("They may exist only on a server, be misspelled, or may no longer exist.");
            sb.AppendLine();

            foreach (var name in module.Missing.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"- `{name}`");

            sb.AppendLine();
        }

        File.WriteAllText(path, sb.ToString());
    }

    /// <summary>
    /// Procedures found only outside the release scripts. A different table from the per-database
    /// ones: there is no release version to show, and what matters instead is which database the
    /// source USEs and whether other copies exist.
    /// </summary>
    private static void AppendSupplementalProcedures(StringBuilder sb, string moduleName, List<ExtractedBatch> procs)
    {
        sb.AppendLine($"## Found outside the release scripts ({procs.Count})");
        sb.AppendLine();
        sb.AppendLine("Defined in no TenantDB / Account_Admin / SharedDB release script, but found in");
        sb.AppendLine("SQL those scripts never reach: root-level scripts, the non-release folders, or release-folder");
        sb.AppendLine("files no database glob claims. That SQL carries no release order, so each row is **a**");
        sb.AppendLine("definition, not provably the live one — every other copy is listed beside it. Bodies are in");
        sb.AppendLine($"`{moduleName}_{SupplementalSources.Name}_Procs.sql`. Their table dependencies were matched by name");
        sb.AppendLine("against the three release databases only, so the schema reference may not describe the database");
        sb.AppendLine("these procedures actually run in.");
        sb.AppendLine();
        sb.AppendLine("| Procedure | Location | Source file | USE in source | Other definitions |");
        sb.AppendLine("|---|---|---|---|---|");

        foreach (var p in procs.OrderBy(p => p.Ref.Name, StringComparer.OrdinalIgnoreCase))
            sb.AppendLine(
                $"| `{p.Ref.Qualified}` | {p.Version} | {p.SourceFile} | {p.UseDatabase ?? "not stated"} "
                + $"| {(p.AlsoDefinedIn.Count > 0 ? string.Join("<br>", p.AlsoDefinedIn.Select(a => $"`{a}`")) : "")} |");

        sb.AppendLine();
    }

    /// <summary>Strips comment markers and caps length so the manifest stays scannable.</summary>
    private static IEnumerable<string> Summarise(string provenance, int maxLines)
    {
        var lines = provenance
            .Split('\n')
            .Select(l => l.TrimEnd('\r').TrimStart().TrimStart('-').TrimStart())
            .Where(l => l.Length > 0 && l.Trim('=', ' ').Length > 0)
            .ToList();

        foreach (var line in lines.Take(maxLines))
            yield return line;

        if (lines.Count > maxLines)
            yield return $"... ({lines.Count - maxLines} more lines — see the .sql file)";
    }
}
