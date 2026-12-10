using System.Diagnostics;

namespace TraverseScripts;

/// <summary>
/// Mode 2: sweep every release folder and emit the current runnable state of all three
/// databases. No input list - everything the runner would execute is included.
///
/// ONE pass, oldest release first. That single direction is enough because of how the two
/// classes of object behave:
///
///   REPLAY  (tables, indexes, data) are incremental migrations. Streamed straight to disk in
///           release order, nothing dropped, nothing merged. They cannot be collapsed: taking
///           the newest CREATE TABLE alone would discard every ALTER since.
///
///   COLLAPSE (procedures, functions, views, triggers, types) are restated in full by every
///           release that changes them. Recorded last-write-wins, so walking oldest-to-newest
///           leaves exactly the newest definition standing.
///
/// Last-write-wins also reproduces the runner's within-version behaviour for free. A procedure
/// defined twice in one release is resolved the way RunUpdates.bat resolves it: files run in DESCENDING name
/// order, so the last write is the one that survives on the server.
/// </summary>
internal static class SweepExtractor
{
    public static void Run(CliOptions options, DatabaseTarget[] targets, IReadOnlyList<VersionFolder> catalog)
    {
        // Non-version folders (Report Scripts, ...) parse to 0.0 and are not
        // releases. The runner never visits them, so neither does the sweep.
        var versions = catalog
            .Where(v => v.Version > new Version(0, 0))
            .OrderBy(v => v.Version)
            .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (versions.Count == 0)
        {
            Console.Error.WriteLine($"No release folders found under {options.SqlRoot}.");
            return;
        }

        string dir = Path.Combine(options.OutputRoot, $"Latest_{DateTime.Now:yyyy-MM-dd_HHmmss}");
        Directory.CreateDirectory(dir);

        var result = new SweepResult
        {
            VersionsScanned = versions.Count,
            FirstVersion = versions[0].Name,
            LastVersion = versions[^1].Name,
        };

        foreach (var target in targets)
            result.Databases.Add(new DatabaseSweep(target.Name));

        var stopwatch = Stopwatch.StartNew();

        Console.WriteLine();
        Console.WriteLine("=================================================");
        Console.WriteLine("SQL Sweep - latest runnable scripts");
        Console.WriteLine($"SQL root  : {options.SqlRoot}");
        Console.WriteLine($"Releases  : {versions.Count}  ({result.FirstVersion} -> {result.LastVersion})");
        Console.WriteLine($"Databases : {string.Join(", ", targets.Select(t => t.Name))}");
        Console.WriteLine($"Output    : {dir}");
        Console.WriteLine("=================================================");

        // Replay streams stay open for the whole sweep so nothing is buffered: a release tree can be
        // hundreds of MB and a StringBuilder would not hold it.
        using (var streams = new SweepStreams(dir, targets))
        {
            foreach (var folder in versions)
                ScanVersion(folder, targets, result, streams);
        }

        Console.WriteLine();
        Console.WriteLine("Writing collapsed definitions...");

        foreach (var target in targets)
        {
            ScriptWriter.WriteSchemas(dir, target, result.For(target.Name));
            ScriptWriter.WriteCollapsedCategories(dir, target, result.For(target.Name));
        }

        ScriptWriter.WriteRunAllScripts(dir, targets, result);

        // Procedures the three release globs never reach - the root scripts and non-release
        // folders the runner skips. Reference only, in its own folder, outside every _RunAll.sql.
        SupplementalSweep.Write(dir, SupplementalSources.Discover(options.SqlRoot, catalog, targets));

        ScriptWriter.WriteSweepReadMe(dir, targets, result);
        ManifestWriter.WriteSweepManifest(Path.Combine(dir, "Sweep_Manifest.md"), targets, result, options.SqlRoot);

        stopwatch.Stop();
        Report(result, targets, dir, stopwatch.Elapsed);
    }

    private static void ScanVersion(
        VersionFolder folder,
        DatabaseTarget[] targets,
        SweepResult result,
        SweepStreams streams)
    {
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var target in targets)
        {
            var sweep = result.For(target.Name);

            // DESCENDING name order, matching "dir /o:-n" in RunUpdates.bat. Because
            // 'T' > 'P' > 'D' that reverse sort is what yields Tables -> Procs -> Data, and it
            // also puts feature-suffixed files ("Tables_Extra") before the base file.
            // RunnerFileOrder, shared with the deploy mode: OrdinalIgnoreCase had Table_Types
            // before Tables in some releases, the reverse of what the runner executes.
            var files = Directory.GetFiles(folder.Path, target.SweepPattern)
                .Order(RunnerFileOrder.Descending)
                .ToList();

            foreach (var file in files)
            {
                claimed.Add(Path.GetFileName(file));
                ScanFile(file, folder, target, targets, sweep, result, streams);
            }
        }

        // Anything the three globs did not claim. The runner skips these too - a leading "_"
        // defeats its %DBNAME%_* glob - so they are reported, not silently dropped.
        foreach (var file in Directory.GetFiles(folder.Path, "*.sql"))
        {
            string name = Path.GetFileName(file);

            if (!claimed.Contains(name))
                result.UnmatchedFiles.Add($"{folder.Name}\\{name}");
        }
    }

    private static void ScanFile(
        string file,
        VersionFolder folder,
        DatabaseTarget target,
        DatabaseTarget[] allTargets,
        DatabaseSweep sweep,
        SweepResult result,
        SweepStreams streams)
    {
        // Every configured database except this one. A qualifier naming one of these is a real
        // cross-database reference and must survive; only self-references get stripped.
        var foreignNames = allTargets
            .Where(t => t.Name != target.Name)
            .SelectMany(t => t.DatabaseAliases)
            .ToArray();

        string fileName = Path.GetFileName(file);
        var info = new FileInfo(file);
        string? useLine = null;

        // Data scripts are DML end to end; their batches are expected to be unclassifiable, so
        // they go to the Data file rather than the Unclassified bucket.
        bool isDataScript = fileName.Contains("_Data", StringComparison.OrdinalIgnoreCase);

        foreach (var raw in SqlScanner.ReadBatches(file))
        {
            sweep.BatchesRead++;
            useLine ??= FirstUseLine(raw);

            // Strip self-referential database qualifiers BEFORE anything else sees the batch, so
            // a three-part name cannot reach past USE into the real database. Everything
            // downstream - classification, emission, the guards - works on the redirectable text.
            string batch = SqlScanner.StripSelfDatabaseQualifier(raw, target.DatabaseAliases, out int stripped);

            if (stripped > 0)
            {
                sweep.SelfQualifiersStripped += stripped;
                sweep.SelfQualifierSources.Add($"{folder.Name}\\{fileName}");
            }

            foreach (string foreign in SqlScanner.ForeignDatabaseQualifiers(batch, foreignNames))
                sweep.CrossDatabaseRefs.Add($"{foreign}  ({folder.Name}\\{fileName})");

            var objects = SqlScanner.IdentifyAll(batch);

            // Older releases wrap a whole definition in EXEC('...') or sp_executesql. Classifying
            // the raw batch captures the ESCAPED text - doubled quotes and a trailing wrapper
            // fragment - which cannot compile. Unwrap when the header is inside the wrapper, or
            // when nothing was classified at all, and only keep the result if it yields a real
            // definition. Falling back means a bad unwrap can never lose an object.
            if (objects.Count == 0 || SqlScanner.DefinitionIsInsideDynamicSql(batch))
            {
                if (SqlScanner.TryUnwrapDynamicDefinition(batch) is { } unwrapped)
                {
                    var inner = SqlScanner.IdentifyAll(unwrapped);

                    if (inner.Count > 0)
                    {
                        objects = inner;
                        batch = unwrapped;
                        sweep.UnwrappedDynamicDefinitions++;
                    }
                }
            }

            if (objects.Count == 0)
            {
                // A DROP guard or a USE/SET preamble - the sweep emits its own, and replaying
                // the guards would drop the procedures the collapsed files just created.
                if (SqlScanner.IsSupersededPreambleOrGuard(batch))
                {
                    streams.Append(target.Name, SweepCategory.Superseded, batch, folder.Name, fileName);
                    Bump(sweep, SweepCategory.Superseded);
                    sweep.BatchesAccounted++;
                    continue;
                }

                // A standalone DROP TABLE is table DDL, and almost always the first half of a
                // drop-and-recreate whose CREATE lands in the very next batch. It belongs in the
                // Tables category, live.
                //
                // Commenting these out was tried first, as a data-loss guard, and it broke the
                // replay: with the DROP suppressed the following CREATE collided with the table
                // an earlier release had made - Msg 2714 on a table created
                // unguarded in one release and dropped-then-recreated in the next. So they run,
                // and carry the same warning as the batches that drop and redefine in one go.
                if (SqlScanner.DropsRealTable(batch))
                {
                    sweep.TableDrops.Add($"{folder.Name}\\{fileName}  ->  "
                        + SweepRouting.FileName(SweepCategory.Tables));

                    streams.Append(
                        target.Name, SweepCategory.Tables, batch, folder.Name, fileName,
                        reference: null, warnDropsTable: true);

                    Bump(sweep, SweepCategory.Tables);
                    sweep.BatchesAccounted++;
                    continue;
                }

                var bucket = isDataScript ? SweepCategory.Data : SweepCategory.Unclassified;

                if (bucket == SweepCategory.Unclassified)
                    sweep.UnclassifiedSources.Add($"{folder.Name}\\{fileName}");

                streams.Append(target.Name, bucket, batch, folder.Name, fileName);
                Bump(sweep, bucket);
                sweep.BatchesAccounted++;
                continue;
            }

            foreach (var obj in objects)
            {
                var extracted = new ExtractedBatch(
                    obj.Ref,
                    obj.Kind,
                    target.Name,
                    folder.Name,
                    fileName,
                    obj.WasAlter,
                    batch)
                {
                    UsesDynamicSql = SqlScanner.UsesDynamicSql(batch),
                };

                // Every schema an object lands in must exist before it. 00_Schemas.sql creates
                // them: the release folders never do, that happens in the root bootstrap scripts.
                sweep.Schemas.Add(obj.Ref.Schema);

                if (SqlScanner.SchemaWasInferred(obj.Ref, batch))
                    sweep.InferredSchema.Add($"{obj.Kind}  {obj.Ref.Qualified}  ({folder.Name}\\{fileName})");

                if (SweepRouting.IsCollapsible(obj.Kind))
                {
                    // Last write wins: this pass runs oldest-first, so the newest definition
                    // is whatever overwrites last.
                    var key = new CollapseKey(target.Name, obj.Ref.Schema, obj.Ref.Name);

                    if (sweep.Collapsed.ContainsKey(key))
                        sweep.SupersededByNewerRelease++;

                    sweep.Collapsed[key] = extracted;
                }
                else
                {
                    var category = SweepRouting.CategoryOf(obj.Kind);

                    // This batch carries DDL, so a DROP TABLE in it is a drop-and-redefine, not
                    // pure destruction. It stays runnable - commenting it out would take the
                    // CREATE with it - but it is flagged inline and in the manifest.
                    bool dropsTable = SqlScanner.DropsRealTable(batch);

                    if (dropsTable)
                        sweep.TableDrops.Add($"{folder.Name}\\{fileName}  ->  {SweepRouting.FileName(category)}");

                    streams.Append(target.Name, category, batch, folder.Name, fileName, obj.Ref, dropsTable);
                    Bump(sweep, category);

                    // A batch naming several tables is written once, not once per table.
                    break;
                }
            }

            sweep.BatchesAccounted++;
        }

        result.Files.Add(new SweepFile(
            target.Name,
            folder.Name,
            fileName,
            info.Length,
            useLine,
            UseAgrees(useLine, target)));
    }

    private static void Bump(DatabaseSweep sweep, SweepCategory category) =>
        sweep.ReplayCounts[category] = sweep.ReplayCounts.TryGetValue(category, out int n) ? n + 1 : 1;

    /// <summary>The batch's leading USE statement, if it opens with one.</summary>
    private static string? FirstUseLine(string batch)
    {
        foreach (var raw in batch.Split('\n'))
        {
            string line = raw.Trim();

            if (line.Length == 0 || line.StartsWith("--"))
                continue;

            return line.StartsWith("USE", StringComparison.OrdinalIgnoreCase) ? line : null;
        }

        return null;
    }

    /// <summary>
    /// Cross-check only. Routing is by filename because that is what the runner globs on; this
    /// exists so a script filed under the wrong prefix is visible rather than silently misrouted.
    /// </summary>
    private static bool UseAgrees(string? useLine, DatabaseTarget target)
    {
        if (useLine is null)
            return true;

        // TenantDB scripts say "USE $(tdbName)" - a SQLCMD variable, not a database name.
        if (target.Name == "TenantDB")
            return useLine.Contains("tdbName", StringComparison.OrdinalIgnoreCase);

        return target.DatabaseAliases.Any(a => useLine.Contains(a, StringComparison.OrdinalIgnoreCase));
    }

    private static void Report(SweepResult result, DatabaseTarget[] targets, string dir, TimeSpan elapsed)
    {
        Console.WriteLine();
        Console.WriteLine("=================================================");

        bool balanced = true;

        foreach (var target in targets)
        {
            var sweep = result.For(target.Name);
            int collapsed = sweep.Collapsed.Count;
            int replayed = sweep.ReplayCounts.Values.Sum();

            Console.WriteLine();
            Console.WriteLine($"{target.Name}:");
            Console.WriteLine($"  batches read      : {sweep.BatchesRead:N0}");
            Console.WriteLine($"  batches accounted : {sweep.BatchesAccounted:N0}");
            Console.WriteLine($"    superseded by a newer release : {sweep.SupersededByNewerRelease:N0}");
            Console.WriteLine($"  collapsed objects : {collapsed:N0}");
            Console.WriteLine($"  replayed batches  : {replayed:N0}");

            foreach (var category in SweepRouting.InRunOrder)
            {
                int n = sweep.Count(category);

                if (n > 0)
                    Console.WriteLine($"      {SweepRouting.FileName(category),-24} {n,8:N0}");
            }

            if (sweep.BatchesRead != sweep.BatchesAccounted)
            {
                balanced = false;
                Console.Error.WriteLine(
                    $"  !! COVERAGE GAP: {sweep.BatchesRead - sweep.BatchesAccounted:N0} batch(es) unaccounted.");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"Done in {elapsed.TotalSeconds:F1}s. Output: {dir}");

        Console.WriteLine(balanced
            ? "Coverage balances: every batch read was written or explicitly superseded."
            : "COVERAGE DOES NOT BALANCE - see Sweep_Manifest.md. Do not deploy this bundle.");

        Console.WriteLine("=================================================");
    }
}
