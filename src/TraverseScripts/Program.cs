using System.Diagnostics;
using TraverseScripts;

// ---------------------------------------------------------------------------------------
// Module-scoped SQL extractor.
//
//   Pass 1  procedures   newest release first, first hit wins, stop when the list empties
//   Pass 2  dependencies pattern-match each body for the objects it touches
//   Pass 3  schema       OLDEST release first, replaying CREATE + every later ALTER
//
// Pass 3 runs in the opposite direction to pass 1 on purpose: a table's current shape is
// its original CREATE plus every ALTER applied since. Taking the newest CREATE alone would
// produce a schema missing every column added afterwards.
// ---------------------------------------------------------------------------------------

var options = CliOptions.Parse(args);

if (options.ShowHelp)
{
    CliOptions.PrintUsage();
    return options.ArgumentError ? 1 : 0;
}

if (!Directory.Exists(options.SqlRoot))
{
    Console.Error.WriteLine($"SQL root not found: {options.SqlRoot}");
    return 1;
}

DatabaseTarget[] targets = DatabaseTargets.Default;

// Deploy mode executes the release scripts against one tenant database, in RunUpdates.bat's
// order. Verify mode compares one tenant database with a sweep bundle, read-only.
if (options.DeployTenantDb)
    return TenantDbDeployer.Run(options);

if (options.VerifyTenantDb)
    return TenantDbVerifier.Run(options);

// Baseline mode reads the desired state from live catalogs rather than the scripts, so it needs
// neither module lists nor the version catalog up front.
if (options.BaselineMode)
    return BaselineExtractor.Run(options, targets);

// Sweep mode needs no module lists - it takes everything - so it branches before discovery.
if (options.SweepMode)
{
    SweepExtractor.Run(options, targets, VersionCatalog.Load(options.SqlRoot));
    return 0;
}

var modules = ModuleList.Discover(options.ModulesDirectory, options.Modules);

if (modules.Count == 0)
{
    Console.Error.WriteLine($"No module lists found in: {options.ModulesDirectory}");
    Console.Error.WriteLine("Create <Module>.txt files there, one procedure name per line.");
    return 1;
}

var versions = VersionCatalog.Load(options.SqlRoot);
var detector = new RegexDependencyDetector();
var stopwatch = Stopwatch.StartNew();

// Module mode also writes procedures found only outside the release scripts. The Supplemental
// target's patterns are empty, so every pass that walks the release folders by target skips it.
DatabaseTarget[] moduleTargets = [.. targets, SupplementalSources.Target];
IReadOnlyList<SupplementalFile>? supplementalFiles = null;

Console.WriteLine();
Console.WriteLine("=================================================");
Console.WriteLine("Module-Scoped SQL Extractor");
Console.WriteLine($"SQL root       : {options.SqlRoot}");
Console.WriteLine($"Release folders: {versions.Count}");
Console.WriteLine($"Databases      : {string.Join(", ", targets.Select(t => t.Name))}");
Console.WriteLine($"Modules        : {string.Join(", ", modules.Select(m => m.Name))}");
Console.WriteLine($"Dependencies   : {(options.ExtractDependencies ? "on" : "off")}");
Console.WriteLine("=================================================");

foreach (var module in modules)
{
    Console.WriteLine();
    Console.WriteLine($"--- {module.Name} ({module.ProcedureNames.Count} procedures requested) ---");

    var result = new ModuleResult(module.Name);
    var wanted = module.ProcedureNames.Select(ProcedureRequest.Parse).ToList();

    ExtractProcedures(result, wanted, versions, targets);

    if (wanted.Count > 0)
    {
        supplementalFiles ??= SupplementalSources.Discover(options.SqlRoot, versions, targets);
        ExtractSupplemental(result, wanted, supplementalFiles);
    }

    result.Missing.AddRange(wanted.Select(w => w.Text));
    Console.WriteLine($"    -> {result.Procedures.Count} found, {result.Missing.Count} missing");

    if (options.ExtractDependencies)
    {
        var wantedSchema = DetectDependencies(result, detector, targets);

        if (wantedSchema.Count > 0)
        {
            Console.WriteLine($"    {wantedSchema.Count} dependent object(s) to resolve; sweeping schema history...");
            ReplaySchema(result, wantedSchema, versions, targets);

            // Views can also be defined inside *_Procs*.sql files rather than the Tables
            // scripts ReplaySchema sweeps. In a long history CREATE VIEW/TRIGGER/FUNCTION/TYPE
            // statements routinely sit inside _Procs files, with no dedicated _Views file
            // anywhere. Without this, such a view
            // silently vanishes from the schema reference with no "missing" entry anywhere.
            ResolveViewsAndTriggers(result, versions, targets);

            // Table types are mostly defined inside the *_Procs*.sql scripts rather than the
            // Tables scripts, so the schema sweep alone misses them. Types are restated in
            // full, so this is a newest-first hunt with an early exit, not a replay.
            //
            // moduleTargets, not targets: the Supplemental target has no patterns, so its
            // procedures' types are not searched, but they are still reported as unresolved
            // instead of vanishing.
            ResolveTypes(result, versions, moduleTargets);

            // Views are wrappers over tables: resolve what each view body references, one
            // level deep, so the underlying tables land in the schema file too.
            var viewDeps = DetectViewDependencies(result, detector, targets, wantedSchema);

            if (viewDeps.Count > 0)
            {
                Console.WriteLine($"    {viewDeps.Count} table(s) referenced by views; second sweep...");
                ReplaySchema(result, viewDeps, versions, targets);
            }
        }
    }

    WriteOutputs(result, moduleTargets, options);
}

stopwatch.Stop();
Console.WriteLine();
Console.WriteLine("=================================================");
Console.WriteLine($"Done in {stopwatch.Elapsed.TotalSeconds:F1}s. Output: {options.OutputRoot}");
return 0;

// ---------------------------------------------------------------------------------------

/// <summary>Pass 1: newest release wins, then stop looking.</summary>
static void ExtractProcedures(
    ModuleResult result,
    List<ProcedureRequest> wanted,
    IReadOnlyList<VersionFolder> versions,
    DatabaseTarget[] targets)
{
    foreach (var folder in versions)
    {
        if (wanted.Count == 0)
            break;

        int before = wanted.Count;

        foreach (var target in targets)
        {
            if (wanted.Count == 0)
                break;

            foreach (var file in VersionCatalog.MatchingFiles(folder, target.ProcPatterns))
            {
                if (wanted.Count == 0)
                    break;

                // Release scripts attach the change rationale to the DROP-guard batch, which
                // sits a few batches before the CREATE. Keep a short window to look back into.
                var recent = new Queue<string>();

                foreach (var batch in SqlScanner.ReadBatches(file))
                {
                    var identity = SqlScanner.Identify(batch);

                    if (identity is not { Kind: SqlObjectKind.Procedure })
                    {
                        Remember(recent, batch);
                        continue;
                    }

                    var objectRef = identity.Refs[0];

                    // One definition can satisfy several lines (GetX and Reports.GetX in the
                    // same list), so it is taken once for all of them.
                    if (wanted.RemoveAll(w => w.Matches(objectRef)) == 0)
                    {
                        Remember(recent, batch);
                        continue;
                    }

                    string? provenance = FindProvenance(recent, objectRef.Name);

                    result.Procedures.Add(new ExtractedBatch(
                        objectRef,
                        SqlObjectKind.Procedure,
                        target.Name,
                        folder.Name,
                        Path.GetFileName(file),
                        identity.WasAlter,
                        batch)
                    {
                        Provenance = provenance,
                        UsesDynamicSql = SqlScanner.UsesDynamicSql(batch),
                        Tickets = provenance is null ? [] : SqlScanner.Tickets(provenance),
                    });

                    Console.WriteLine(
                        $"    FOUND {objectRef.Name,-46} {folder.Name}  {Path.GetFileName(file)}"
                        + (identity.WasAlter ? "  [ALTER]" : string.Empty)
                        + (provenance is not null ? "  [+why]" : string.Empty));

                    Remember(recent, batch);

                    if (wanted.Count == 0)
                        break;
                }
            }
        }

        // Progress line only for folders that yielded something, so hundreds of folders don't
        // produce hundreds of lines of silence.
        if (wanted.Count < before)
            Console.WriteLine($"    {folder.Name}: {before - wanted.Count} found, {wanted.Count} remaining");
    }
}

/// <summary>
/// Pass 1b: whatever the release scripts did not define, looked for in the SQL they never reach
/// (see SupplementalSources). In practice procedures that look "not found" are often defined
/// only there - for example in a loose root-level script, in a non-release "Report Scripts\"
/// folder, or in a stand-alone script inside a release folder that no database glob claims.
///
/// That SQL has no release order, so the first definition in search order is taken and every later
/// one is recorded in AlsoDefinedIn - no early exit, because those alternatives are the point.
/// </summary>
static void ExtractSupplemental(
    ModuleResult result,
    List<ProcedureRequest> wanted,
    IReadOnlyList<SupplementalFile> files)
{
    var taken = new List<(ProcedureRequest[] Requests, ExtractedBatch Batch)>();

    foreach (var file in files)
    {
        var recent = new Queue<string>();
        string? use = null;

        foreach (var batch in SqlScanner.ReadBatches(file.Path))
        {
            use = SupplementalSources.UseDatabaseIn(batch) ?? use;

            var identity = SqlScanner.Identify(batch);

            if (identity is not { Kind: SqlObjectKind.Procedure })
            {
                Remember(recent, batch);
                continue;
            }

            var objectRef = identity.Refs[0];
            var earlier = taken.FirstOrDefault(t => t.Requests.Any(r => r.Matches(objectRef)));

            if (earlier.Batch is not null)
            {
                earlier.Batch.AlsoDefinedIn.Add(file.Display
                    + (objectRef.Equals(earlier.Batch.Ref) ? string.Empty : $"  as {objectRef.Qualified}"));

                Remember(recent, batch);
                continue;
            }

            var matched = wanted.Where(w => w.Matches(objectRef)).ToArray();

            if (matched.Length == 0)
            {
                Remember(recent, batch);
                continue;
            }

            wanted.RemoveAll(matched.Contains);

            string? provenance = FindProvenance(recent, objectRef.Name);

            var extracted = new ExtractedBatch(
                objectRef,
                SqlObjectKind.Procedure,
                SupplementalSources.Name,
                file.Location,
                file.FileName,
                identity.WasAlter,
                batch)
            {
                Provenance = provenance,
                UsesDynamicSql = SqlScanner.UsesDynamicSql(batch),
                Tickets = provenance is null ? [] : SqlScanner.Tickets(provenance),
                UseDatabase = use,
            };

            result.Procedures.Add(extracted);
            taken.Add((matched, extracted));

            Console.WriteLine(
                $"    FOUND {objectRef.Name,-46} {file.Display}  [outside releases"
                + (use is null ? "]" : $", USE {use}]"));

            Remember(recent, batch);
        }
    }

    if (taken.Count > 0)
        Console.WriteLine($"    outside the release scripts: {taken.Count} found, {wanted.Count} remaining");
}

/// <summary>Keeps the look-back window small and bounded.</summary>
static void Remember(Queue<string> recent, string batch)
{
    const int LookBackBatches = 5;

    recent.Enqueue(batch);

    while (recent.Count > LookBackBatches)
        recent.Dequeue();
}

/// <summary>
/// Finds the release note for a procedure: the comment block on the batch that drops THIS
/// procedure. Matching on the procedure name is what stops a neighbouring procedure's
/// comment being attached to the wrong body. Newest candidate wins.
/// </summary>
static string? FindProvenance(Queue<string> recent, string procName)
{
    string? found = null;

    foreach (var batch in recent)
    {
        if (!SqlScanner.DropsProcedure(batch, procName))
            continue;

        if (SqlScanner.LeadingComments(batch) is { } comments)
            found = comments;
    }

    return found;
}

/// <summary>Pass 2: what does each body touch? Returns the object names to go hunting for.</summary>
static HashSet<WantedSchemaObject> DetectDependencies(
    ModuleResult result,
    IDependencyDetector detector,
    DatabaseTarget[] targets)
{
    var wantedSchema = new HashSet<WantedSchemaObject>();

    foreach (var proc in result.Procedures)
    {
        var deps = detector.Detect(proc.Text);
        result.Dependencies[proc.Ref] = [.. deps];

        foreach (var dep in deps)
        {
            if (dep.Kind == DependencyKind.Procedure)
                continue;

            // A three-part name pointing outside the configured databases can't be resolved.
            if (dep.Database is not null && !targets.Any(t => t.Owns(dep.Database)))
            {
                result.UnresolvedCrossDatabase.Add(dep.ToString());
                continue;
            }

            // Keep the database qualifier when the reference named one of our own targets
            // explicitly. An unqualified reference (Database == null - most references in a
            // procedure body) still means "search every target", unchanged: a bare two-part
            // name genuinely doesn't say which database it means, and guessing would silently
            // miss tables just as badly. What changes is that a QUALIFIED reference no longer
            // loses that information downstream in ReplaySchema - see WantedSchemaObject.
            string? owned = dep.Database is { } db && targets.Any(t => t.Owns(db)) ? db : null;
            wantedSchema.Add(new WantedSchemaObject(owned, dep.Name));
        }
    }

    return wantedSchema;
}

/// <summary>
/// Pass 3: sweep OLDEST to newest, appending every CREATE/ALTER that touches a wanted
/// object. No early exit - later releases are exactly where the missing columns live.
/// Matching is by object name, not schema, because unqualified references in procedure
/// bodies don't say which schema they mean and guessing "dbo" would silently miss tables.
///
/// A wanted entry qualified to one specific database (see WantedSchemaObject) only matches a
/// batch from that database; an unqualified entry still searches every target, exactly as
/// before. This does not by itself stop two DIFFERENT databases from both genuinely wanting
/// the same bare name (most references are unqualified, by design) - see the collision guard
/// below for that case.
/// </summary>
static void ReplaySchema(
    ModuleResult result,
    HashSet<WantedSchemaObject> wantedSchema,
    IReadOnlyList<VersionFolder> versions,
    DatabaseTarget[] targets)
{
    foreach (var folder in versions.Reverse())
    {
        foreach (var target in targets)
        {
            foreach (var file in VersionCatalog.MatchingFiles(folder, target.SchemaPatterns))
            {
                foreach (var batch in SqlScanner.ReadBatches(file))
                {
                    var identity = SqlScanner.Identify(batch);

                    // Functions are excluded here alongside procedures: they are code, not
                    // schema, and the reference file is about table/type shape. Sweep mode
                    // emits them properly as their own runnable category.
                    if (identity is null || identity.Kind is SqlObjectKind.Procedure or SqlObjectKind.Function)
                        continue;

                    foreach (var objectRef in identity.Refs)
                    {
                        bool wanted = wantedSchema.Any(w =>
                            w.Name.Equals(objectRef.Name, StringComparison.OrdinalIgnoreCase)
                            && (w.Database is null || target.Owns(w.Database)));

                        if (!wanted)
                            continue;

                        if (result.Schema.TryGetValue(objectRef, out var history))
                        {
                            // The same bare name can be a genuinely different table,
                            // with a different shape, in TenantDB and in Account_Admin.
                            // A batch from a DIFFERENT database
                            // than the one already recorded under this bare name is a real
                            // collision, not an amendment - splicing them together would
                            // present two unrelated objects as one continuous history. Keep
                            // whichever database was found first (oldest release, then target
                            // order) and report the collision instead of merging silently.
                            string existingDatabase = history.Batches[0].Database;

                            if (!existingDatabase.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
                            {
                                result.CrossDatabaseNameCollisions.Add(
                                    $"{objectRef.Qualified} - {existingDatabase} and {target.Name} both define this name");
                                continue;
                            }
                        }
                        else
                        {
                            result.Schema[objectRef] = history = new ObjectHistory(objectRef, identity.Kind);
                        }

                        // ObjectHistory applies the per-kind rule: tables accumulate ALTERs,
                        // views/triggers keep only the newest full definition.
                        history.Add(new ExtractedBatch(
                            objectRef,
                            identity.Kind,
                            target.Name,
                            folder.Name,
                            Path.GetFileName(file),
                            identity.WasAlter,
                            batch));
                    }
                }
            }
        }
    }

    int replayed = result.Schema.Values.Sum(h => h.AlterCount);
    int indexes = result.Schema.Values.Sum(h => h.IndexCount);
    int views = result.Schema.Values.Count(h => h.Kind == SqlObjectKind.View);
    Console.WriteLine(
        $"    -> {result.Schema.Count} object(s): {views} view(s), {indexes} index(es), {replayed} ALTER(s) replayed");
}

/// <summary>
/// Finds views whose only definition lives inside a *_Procs*.sql file rather than the Tables
/// scripts ReplaySchema sweeps. In a long history CREATE VIEW/TRIGGER/FUNCTION/TYPE statements
/// routinely sit inside _Procs files, with no dedicated _Views file anywhere. CREATE TYPE already has its own fix below (ResolveTypes); this closes
/// the same gap for views.
///
/// Triggers and functions are NOT resolved here despite the method name covering the wider
/// antipattern: nothing in a procedure body is ever detected as "wanting" a function
/// (DependencyKind has no Function case) or a trigger by name, so neither ever reaches
/// ReplaySchema's file-glob restriction in the first place - there is nothing for this method
/// to find for them. Kept here as the natural place to add that resolution if a future audit
/// ever proves procedures DO need to depend on functions by name.
///
/// Restated in full whenever changed (the same rule ResolveTypes relies on for CREATE TYPE), so
/// this is a newest-first hunt with an early exit, not a replay - scanning every *_Procs*.sql
/// file with no early exit (as ReplaySchema does for tables) would cost far more than the gap
/// is worth, since Procs files are the largest files in the tree.
///
/// The candidate set is deliberately narrowed to DependencyKind.TableOrView (recovered from
/// result.Dependencies, which still has it - wantedSchema itself does not, it is a flattened
/// bare-name set shared with TableType). Without that filter, the one wanted name that is actually a table type
/// (OrderLineType - resolved correctly by ResolveTypes right after
/// this method runs) can never match a CREATE VIEW header, so the early exit never fires and
/// this method burns a full unbounded sweep of every *_Procs*.sql file in every release for a
/// name it was never going to find - a lot of otherwise-dead time on a run that should
/// be quick. Restricting to TableOrView candidates removes that cost entirely.
/// </summary>
static void ResolveViewsAndTriggers(
    ModuleResult result,
    IReadOnlyList<VersionFolder> versions,
    DatabaseTarget[] targets)
{
    var candidates = result.Dependencies.Values
        .SelectMany(deps => deps)
        .Where(d => d.Kind == DependencyKind.TableOrView)
        .Select(d => new WantedSchemaObject(
            d.Database is { } db && targets.Any(t => t.Owns(db)) ? db : null,
            d.Name));

    var stillWanted = new HashSet<WantedSchemaObject>(
        candidates.Where(w => !result.Schema.Keys.Any(k => k.Name.Equals(w.Name, StringComparison.OrdinalIgnoreCase))));

    if (stillWanted.Count == 0)
        return;

    int total = stillWanted.Count;
    int resolved = 0;

    foreach (var folder in versions)
    {
        if (stillWanted.Count == 0)
            break;

        foreach (var target in targets)
        {
            if (stillWanted.Count == 0)
                break;

            foreach (var file in VersionCatalog.MatchingFiles(folder, target.ProcPatterns))
            {
                if (stillWanted.Count == 0)
                    break;

                foreach (var batch in SqlScanner.ReadBatches(file))
                {
                    var identity = SqlScanner.Identify(batch);

                    if (identity is not { Kind: SqlObjectKind.View })
                        continue;

                    foreach (var objectRef in identity.Refs)
                    {
                        var match = stillWanted.FirstOrDefault(w =>
                            w.Name.Equals(objectRef.Name, StringComparison.OrdinalIgnoreCase)
                            && (w.Database is null || target.Owns(w.Database)));

                        // FirstOrDefault on a not-found struct match returns default(WantedSchemaObject),
                        // whose Name is null - the sentinel for "nothing matched".
                        if (match.Name is null || !stillWanted.Remove(match))
                            continue;

                        resolved++;

                        var history = new ObjectHistory(objectRef, SqlObjectKind.View);

                        history.Add(new ExtractedBatch(
                            objectRef,
                            SqlObjectKind.View,
                            target.Name,
                            folder.Name,
                            Path.GetFileName(file),
                            identity.WasAlter,
                            batch));

                        result.Schema[objectRef] = history;
                    }
                }
            }
        }
    }

    if (resolved > 0)
        Console.WriteLine($"    -> {resolved}/{total} view definition(s) found in *_Procs*.sql files");
}

/// <summary>
/// Finds the newest definition of every table type the procedures take as a parameter.
///
/// These cannot come from the schema sweep: most CREATE TYPE statements in a long history sit
/// in *_Procs*.sql, only a few in the Tables scripts. A type is restated in full whenever it
/// changes, so the newest definition wins outright and the sweep stops as soon as all are
/// found - the same shape as the procedure pass, not the accumulate-everything schema pass.
/// </summary>
static void ResolveTypes(
    ModuleResult result,
    IReadOnlyList<VersionFolder> versions,
    DatabaseTarget[] targets)
{
    int total = 0;
    int resolved = 0;

    // Swept per database, not globally: a type needed by a TenantDB procedure must be
    // resolved from TenantDB scripts. Sweeping every target at once let an AccountAdmin
    // definition satisfy a TenantDB need and land in the wrong prerequisites file.
    foreach (var target in targets)
    {
        var wanted = result.ProceduresFor(target.Name)
            .SelectMany(p => result.Dependencies.TryGetValue(p.Ref, out var deps) ? deps : [])
            .Where(d => d.Kind == DependencyKind.TableType)
            .Select(d => d.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (wanted.Count == 0)
            continue;

        total += wanted.Count;
        string[] patterns = [.. target.ProcPatterns, .. target.SchemaPatterns];

        foreach (var folder in versions)
        {
            if (wanted.Count == 0)
                break;

            foreach (var file in VersionCatalog.MatchingFiles(folder, patterns))
            {
                if (wanted.Count == 0)
                    break;

                foreach (var batch in SqlScanner.ReadBatches(file))
                {
                    var identity = SqlScanner.Identify(batch);

                    if (identity is not { Kind: SqlObjectKind.TableType })
                        continue;

                    foreach (var objectRef in identity.Refs)
                    {
                        if (!wanted.Remove(objectRef.Name))
                            continue;

                        resolved++;

                        var history = new ObjectHistory(objectRef, SqlObjectKind.TableType);

                        history.Add(new ExtractedBatch(
                            objectRef,
                            SqlObjectKind.TableType,
                            target.Name,
                            folder.Name,
                            Path.GetFileName(file),
                            WasAlter: false,
                            batch));

                        // Newest definition replaces anything the schema sweep found earlier.
                        result.Schema[objectRef] = history;
                    }
                }
            }
        }

        foreach (var missing in wanted)
            result.UnresolvedTypes.Add($"{target.Name}: {missing}");
    }

    if (total > 0)
        Console.WriteLine($"    -> {resolved}/{total} table type(s) resolved"
            + (resolved < total ? $", {total - resolved} NOT FOUND" : string.Empty));
}

/// <summary>
/// One level of view recursion: what tables do the extracted view bodies reference that we
/// have not already resolved? Returns names for one more ReplaySchema sweep.
/// </summary>
static HashSet<WantedSchemaObject> DetectViewDependencies(
    ModuleResult result,
    IDependencyDetector detector,
    DatabaseTarget[] targets,
    HashSet<WantedSchemaObject> alreadyWanted)
{
    var discovered = new HashSet<WantedSchemaObject>();

    foreach (var history in result.Schema.Values.Where(h => h.Kind == SqlObjectKind.View))
    {
        foreach (var batch in history.Batches.Where(b => b.Kind == SqlObjectKind.View))
        {
            foreach (var dep in detector.Detect(batch.Text))
            {
                if (dep.Kind == DependencyKind.Procedure)
                    continue;

                if (dep.Database is not null && !targets.Any(t => t.Owns(dep.Database)))
                {
                    result.UnresolvedCrossDatabase.Add(dep.ToString());
                    continue;
                }

                // Skip the view itself and anything the first sweep already covered.
                if (dep.Name.Equals(history.Ref.Name, StringComparison.OrdinalIgnoreCase)
                    || alreadyWanted.Any(w => w.Name.Equals(dep.Name, StringComparison.OrdinalIgnoreCase)))
                    continue;

                // Same qualifier-preserving rule as DetectDependencies: keep the database only
                // when the reference named one of our own targets explicitly.
                string? owned = dep.Database is { } db && targets.Any(t => t.Owns(db)) ? db : null;
                discovered.Add(new WantedSchemaObject(owned, dep.Name));
            }
        }
    }

    return discovered;
}

static void WriteOutputs(ModuleResult result, DatabaseTarget[] targets, CliOptions options)
{
    // Date-stamped folder per module: extracts accumulate as an archive instead of
    // overwriting. Re-running on the same day refreshes that day's folder.
    string dir = Path.Combine(options.OutputRoot, $"{result.ModuleName}_{DateTime.Now:yyyy-MM-dd}");
    Directory.CreateDirectory(dir);

    foreach (var target in targets)
    {
        // Skip databases this module never touches rather than littering empty files.
        if (!result.ProceduresFor(target.Name).Any())
            continue;

        // Prerequisites first: the procs file depends on these types existing.
        if (result.RequiredTypesFor(target.Name).Any())
            ScriptWriter.WritePrerequisites(
                Path.Combine(dir, $"{result.ModuleName}_{target.Name}_Prerequisites.sql"), target, result);

        ScriptWriter.WriteProcedures(
            Path.Combine(dir, $"{result.ModuleName}_{target.Name}_Procs.sql"), target, result);
    }

    if (result.Schema.Count > 0)
        ScriptWriter.WriteSchemaReference(
            Path.Combine(dir, $"{result.ModuleName}_Schema_Reference.sql"), result);

    ManifestWriter.Write(
        Path.Combine(dir, $"{result.ModuleName}_Manifest.md"), result, targets, options.SqlRoot);

    Console.WriteLine($"    -> written to {dir}");
}
