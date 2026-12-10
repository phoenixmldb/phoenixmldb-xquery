using System.Diagnostics;
using System.Reflection;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Cli;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.Xdm.Nodes;

// Wire fn:transform() by registering the XSLT provider eagerly. PhoenixmlDb.Xslt 1.2.8+
// ships a [ModuleInitializer] that does this on assembly load, but the runtime only
// loads an assembly when one of its types is first executed — `typeof(...)` is not
// enough on net10. The new() forces JIT of XsltTransformProvider, which loads the
// assembly, runs ModuleInitializer, and assigns TransformFunction.Provider. Doing it
// explicitly here also serves as a belt-and-braces guard for older Xslt versions.
// Windows consoles default to a legacy code page (1252/437), and anything outside it is
// written as a replacement character. That is visible in --trace, where a template match
// renders as "[match] Line ␦ match=..." instead of "[match] Line → match=..."
// (Martin Honnen, 2026-09-27) — but the cosmetic case is not the reason this matters.
//
// The TRANSFORMATION RESULT goes to stdout through the same writer. Redirecting inherits the
// console encoding, so `xquery sheet.xsl in.xml > out.xml` on such a console wrote a file whose
// bytes were code-page encoded while its XML declaration announced UTF-8 — a corrupted document
// for any non-ASCII content, reported by nobody because it looks like a mojibake problem at the
// far end. Writing with -o was never affected: File.WriteAllText defaults to UTF-8.
//
// UTF8Encoding(false) rather than Encoding.UTF8, which carries a BOM preamble. .NET's console
// writer suppresses it today, but a BOM in front of piped XML is not a thing to leave depending
// on framework internals.
//
// Guarded because setting it is not always possible — no attached console, an unusual host, a
// platform that refuses. Failing to set an encoding must never fail the run.
try
{
    Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (System.IO.IOException)
{
    // No console attached. Output still goes wherever it was redirected.
}
catch (PlatformNotSupportedException)
{
    // Host does not allow changing it; leave the default.
}

PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new PhoenixmlDb.Xslt.XsltTransformProvider();

var options = CliOptions.Parse(args);

if (options.ShowVersion)
{
    var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";
    Console.WriteLine($"xquery {version} (PhoenixmlDb XQuery/XPath 4.0)");

    // Report the BUNDLED engines too. This tool provides fn:transform by embedding
    // PhoenixmlDb.Xslt, and that reference sat at 1.6.6 while the tool itself read 1.6.9 — so
    // four releases of XSLT fixes were unreachable and nothing here said so. Martin Honnen had
    // to infer it from a repro that kept failing against a version that supposedly contained
    // the fix. A version number describes the package, not what it carries; print both.
    foreach (var (label, asm) in new[]
             {
                 ("PhoenixmlDb.XQuery", typeof(PhoenixmlDb.XQuery.XQueryFacade).Assembly),
                 ("PhoenixmlDb.Xslt", typeof(PhoenixmlDb.Xslt.XsltTransformer).Assembly),
                 ("PhoenixmlDb.Core", typeof(PhoenixmlDb.Core.QName).Assembly),
             })
    {
        var v = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                   .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                   .FirstOrDefault()?.InformationalVersion
                ?? asm.GetName().Version?.ToString(3)
                ?? "unknown";
        // Strip any build metadata suffix (+sha) so the line stays readable.
        var plus = v.IndexOf('+', StringComparison.Ordinal);
        Console.WriteLine($"  {label} {(plus >= 0 ? v[..plus] : v)}");
    }
    return 0;
}

if (options.ShowHelp || (options.Query == null && options.QueryFile == null))
{
    PrintUsage();
    return options.ShowHelp ? 0 : 1;
}

if (options.InvalidValidation is { } invalidValidation)
{
    await Console.Error.WriteLineAsync($"Error: --validation takes strict or lax, not '{invalidValidation}'").ConfigureAwait(true);
    return 1;
}

if (options.OutputMethodError is { } badMethod)
{
    await Console.Error.WriteLineAsync(
        $"Error: unknown output method '{badMethod}' (expected one of: {OutputMethods.Names})").ConfigureAwait(true);
    return 1;
}

// --xinclude-root: the folders whose files XInclude may read, as full paths. Each must exist.
var xIncludeRoots = new List<string>();
if (options.XIncludeRootMissing)
{
    await Console.Error.WriteLineAsync("Error: --xinclude-root takes a folder").ConfigureAwait(true);
    return 1;
}
foreach (var root in options.XIncludeRoots)
{
    var fullRoot = string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root);
    if (fullRoot is null || !Directory.Exists(fullRoot))
    {
        await Console.Error.WriteLineAsync($"Error: --xinclude-root: folder not found: '{root}'").ConfigureAwait(true);
        return 1;
    }
    xIncludeRoots.Add(fullRoot);
}

try
{
    var totalSw = Stopwatch.StartNew();

    // Resolve the query text
    string query;
    if (options.QueryFile != null)
    {
        if (!File.Exists(options.QueryFile))
        {
            await Console.Error.WriteLineAsync($"Error: Query file not found: {options.QueryFile}").ConfigureAwait(true);
            return 1;
        }
        query = await File.ReadAllTextAsync(options.QueryFile).ConfigureAwait(true);
    }
    else
    {
        query = options.Query!;
    }

    // If no explicit -o flag was given, the method the query's prolog declares (declare option
    // output:method), read by the library as fn:serialize and the facade read it: the name as written
    // (Serialization 3.1 §3), Q{} allowed, the references of the string literal expanded; SEPM0016 for
    // a name that is not a method. The CLI had its own pattern and a case-insensitive parser for it.
    var outputMethod = options.OutputMethod;
    if (!options.OutputMethodExplicit && PhoenixmlDb.XQuery.XQueryFacade.DeclaredOutputMethod(query) is { } declared)
        outputMethod = OutputMethods.FromEngine(declared);

    // Set up the document environment
    var loadSw = Stopwatch.StartNew();
    var env = new DocumentEnvironment();
    // XInclude in the XML documents the store reads (the sources and fn:doc): only with
    // --xinclude-root, and only below those folders.
    if (xIncludeRoots.Count > 0)
    {
        env.Store.XInclude = new PhoenixmlDb.Core.Xml.XIncludeOptions
        {
            Enabled = true,
            Resolver = new PhoenixmlDb.Core.Xml.LocalFileResourceResolver { AllowedRoots = xIncludeRoots },
        };
    }
    // The first source: a document, or the map or array of a JSON source.
    object? contextDocument = null;

    // Load input sources. One that cannot be loaded (not well-formed, not valid JSON, not
    // readable, not reachable) is a one-line error and exit code 1. It escaped to the
    // catch-all below, which rethrew it, and the process ended with a stack trace.
    foreach (var source in options.Sources)
    {
        try
        {
            if (Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
                (uri.Scheme == "http" || uri.Scheme == "https"))
            {
                var doc = env.LoadFromUrl(source);
                contextDocument ??= doc;
            }
            else if (Directory.Exists(source))
            {
                var docs = env.LoadDirectory(source);
                if (docs.Count > 0)
                    contextDocument ??= docs[0];
            }
            else if (File.Exists(source) && DocumentEnvironment.IsJsonFile(source))
            {
                var item = env.LoadJsonFile(source);
                contextDocument ??= item;
            }
            else if (File.Exists(source))
            {
                var doc = env.LoadFile(source);
                contextDocument ??= doc;
            }
            else
            {
                // A source that does not exist cannot be loaded either. It was a warning, and the
                // query then ran without it and failed later on the absent context item.
                await Console.Error.WriteLineAsync($"Error: Cannot load source '{source}': no such file or directory").ConfigureAwait(true);
                return 1;
            }
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException or IOException
                                       or UnauthorizedAccessException or HttpRequestException
                                       or TaskCanceledException or UriFormatException)
        {
            await Console.Error.WriteLineAsync($"Error: Cannot load source '{source}': {OneLine(ex.Message)}").ConfigureAwait(true);
            return 1;
        }
    }

    // Read from stdin if explicitly requested or if data is available on a pipe
    if (options.Sources.Count == 0 && options.ReadStdin)
    {
        var stdin = Console.OpenStandardInput();
        var buf = new byte[1];
        // Peek first byte with timeout to detect if data is coming
        var peekTask = Task.Run(() => stdin.Read(buf, 0, 1));
        var timeoutMs = options.ExplicitStdin ? Timeout.Infinite : options.StdinTimeout;

        // WaitAsync rather than WhenAny with Task.Delay, whose timer ran on after the read (CA2027).
        bool gotByte;
        try
        {
            gotByte = await peekTask.WaitAsync(timeoutMs == Timeout.Infinite
                ? Timeout.InfiniteTimeSpan
                : TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(true) > 0;
        }
        catch (TimeoutException)
        {
            gotByte = false;
        }
        if (gotByte)
        {
            // First byte received — read the rest without timeout
            using var ms = new MemoryStream();
            await ms.WriteAsync(buf).ConfigureAwait(true);
            await stdin.CopyToAsync(ms).ConfigureAwait(true);
            ms.Position = 0;
            using var reader = new StreamReader(ms);
            var xml = await reader.ReadToEndAsync().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(xml))
            {
                // JSON on stdin: an object or an array. XML cannot begin with '{' or '['.
                var first = xml.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
                try
                {
                    contextDocument = first.StartsWith('{') || first.StartsWith('[')
                        ? env.LoadJsonFromString(xml, "stdin")
                        : env.LoadFromString(xml, "stdin:");
                }
                catch (Exception ex) when (ex is System.Xml.XmlException or InvalidDataException)
                {
                    await Console.Error.WriteLineAsync($"Error: Cannot load source 'stdin': {OneLine(ex.Message)}").ConfigureAwait(true);
                    return 1;
                }
            }
        }
    }
    env.PublishDefaultCollection();
    loadSw.Stop();

    // Create and configure the query engine
    // fn:put writes only where --allow-write allows it; with no --allow-write there is no policy,
    // as before, and fn:put is refused (Lucas, 2026-11-20). With one, reads are as with no policy.
    PhoenixmlDb.XQuery.Security.ResourcePolicy? writePolicy = null;
    if (options.AllowWrite.Count > 0)
    {
        var builder = PhoenixmlDb.XQuery.Security.ResourcePolicy.CreateBuilder().AllowScheme("*").AllowDtdProcessing();
        foreach (var directory in options.AllowWrite)
        {
            if (!Directory.Exists(directory))
            {
                await Console.Error.WriteLineAsync($"Error: --allow-write: '{directory}' is not a directory").ConfigureAwait(true);
                return 1;
            }
            // The directory with every link resolved: a write is judged by where it leads.
            builder.AllowWriteTo("file", null, PhoenixmlDb.XQuery.Security.ResourcePolicy.CanonicalPath(directory));
        }
        writePolicy = builder.Build();
    }
    var engine = new QueryEngine(
        nodeProvider: env.Store,
        documentResolver: env.Store)
    {
        InputValidation = options.InputValidation,
        ResourcePolicy = writePolicy,
    };

    // Compile the query — pass base URI for module import resolution
    var compileSw = Stopwatch.StartNew();
    var queryBaseUri = options.QueryFile != null
        ? new Uri(Path.GetFullPath(options.QueryFile)).AbsoluteUri
        : new Uri(Path.GetFullPath(".") + "/").AbsoluteUri;
    var compilationResult = engine.Compile(query, new CompilationOptions { BaseUri = queryBaseUri });
    compileSw.Stop();

    if (!compilationResult.Success)
    {
        var errorMessages = string.Join("; ", compilationResult.Errors.Select(e => e.Message));
        // Same as XQueryFacade: report the analyzer's code, not a blanket XPST0003.
        var firstCode = compilationResult.Errors.Count > 0 ? compilationResult.Errors[0].Code : "XPST0003";
        throw new XQueryRuntimeException(firstCode, $"Compilation failed: {errorMessages}");
    }

    if (options.Timing)
    {
        if (options.Sources.Count > 0 || contextDocument != null)
        {
            await Console.Error.WriteLineAsync(
                $"  load:    {loadSw.Elapsed.TotalMilliseconds,8:F1} ms  ({env.Documents.Count} document(s){(env.JsonItems.Count > 0 ? $", {env.JsonItems.Count} JSON" : "")})")
                .ConfigureAwait(true);
        }
        await Console.Error.WriteLineAsync(
            $"  compile: {compileSw.Elapsed.TotalMilliseconds,8:F1} ms")
            .ConfigureAwait(true);
    }

    // Show execution plan if requested
    if (options.ShowPlan)
    {
        await Console.Error.WriteLineAsync("Execution Plan:").ConfigureAwait(true);
        DumpPlan(compilationResult.ExecutionPlan!.Root, Console.Error, indent: 2);
        await Console.Error.WriteLineAsync().ConfigureAwait(true);
    }

    if (options.DryRun)
    {
        if (options.Timing)
        {
            totalSw.Stop();
            await Console.Error.WriteLineAsync(
                $"  total:   {totalSw.Elapsed.TotalMilliseconds,8:F1} ms")
                .ConfigureAwait(true);
        }
        await Console.Error.WriteLineAsync("Query compiled successfully.").ConfigureAwait(true);
        return 0;
    }

    // Execute with context document if available
    var serializer = new ResultSerializer(env.Store, Console.Out, outputMethod);

    var execSw = Stopwatch.StartNew();
    PhoenixmlDb.XQuery.Execution.QueryExecutionLimits? cliLimits = null;
    if (options.MaxResultItems is { } cap)
    {
        // 0 (or any non-positive value) disables the cap by raising it to int.MaxValue.
        cliLimits = new PhoenixmlDb.XQuery.Execution.QueryExecutionLimits
        {
            MaxResultItems = cap <= 0 ? int.MaxValue : cap
        };
    }
    using var context = engine.CreateContext(
        initialContextItem: contextDocument,
        staticBaseUri: compilationResult.BaseUri,
        limits: cliLimits);

    foreach (var (name, value) in options.Parameters)
    {
        context.SetExternalVariable(name, value);
    }

    var itemCount = 0;
    if (outputMethod is OutputMethod.Html or OutputMethod.Xhtml or OutputMethod.Text)
    {
        // The HTML/XHTML methods serialize the result as ONE document (void elements, no
        // self-closing tags, the XHTML space-before-slash rule), and the text method writes the
        // string values of the text nodes of the whole result (Serialization 3.1 §8), so the
        // per-item loop below does not apply. The engine's serializer implements them; delegate
        // rather than keep another implementation in the CLI. The CLI's own text method wrote
        // an element or a document as XML.
        var items = new List<object?>();
        await foreach (var result in compilationResult.ExecutionPlan!.ExecuteAsync(context))
        {
            if (outputMethod == OutputMethod.Text)
                AddTextItem(items, result);
            else
                items.Add(result);
        }

        // A rule of the CLI, not of Serialization 3.1: with the text method an attribute at the
        // top of the result is written as its string value, as the CLI always wrote it
        // (`-o text //@href`). fn:serialize gives SENR0001 for it (§2 step 7). Arrays are
        // flattened first, as §2 step 1 flattens them, so an attribute in an array is at the top.
        static void AddTextItem(List<object?> items, object? item)
        {
            switch (item)
            {
                case XdmAttribute attribute:
                    items.Add(attribute.Value);
                    break;
                case List<object?> array:
                    foreach (var member in array)
                        AddTextItem(items, member);
                    break;
                case object?[] sequence:
                    foreach (var member in sequence)
                        AddTextItem(items, member);
                    break;
                default:
                    items.Add(item);
                    break;
            }
        }
        itemCount = items.Count;
        var serialized = PhoenixmlDb.XQuery.XQueryResultSerializer.Serialize(
            items.Count == 1 ? items[0] : items.ToArray(), env.Store, OutputMethods.ToEngine(outputMethod));
        await Console.Out.WriteAsync(serialized).ConfigureAwait(true);
        if (serialized.Length > 0)
            await Console.Out.WriteLineAsync().ConfigureAwait(true);
    }
    else
    await foreach (var result in compilationResult.ExecutionPlan!.ExecuteAsync(context))
    {
        // Adaptive serialization: separate items with newlines (XQuery Serialization §12)
        if (itemCount > 0 && outputMethod == OutputMethod.Adaptive)
            Console.WriteLine();
        serializer.Serialize(result);
        itemCount++;
    }
    execSw.Stop();

    if (itemCount > 0 && outputMethod is not (OutputMethod.Html or OutputMethod.Xhtml or OutputMethod.Text))
    {
        serializer.WriteNewline();
    }

    if (options.Timing)
    {
        await Console.Error.WriteLineAsync(
            $"  execute: {execSw.Elapsed.TotalMilliseconds,8:F1} ms")
            .ConfigureAwait(true);
        totalSw.Stop();
        await Console.Error.WriteLineAsync(
            $"  total:   {totalSw.Elapsed.TotalMilliseconds,8:F1} ms")
            .ConfigureAwait(true);
        var peakBytes = Process.GetCurrentProcess().PeakWorkingSet64;
        var allocBytes = GC.GetTotalAllocatedBytes(precise: false);
        await Console.Error.WriteLineAsync(
            $"  memory:  peak={FormatBytes(peakBytes)}  allocated={FormatBytes(allocBytes)}")
            .ConfigureAwait(true);
    }

    return 0;
}
catch (Exception ex) when (ex is PhoenixmlDb.XQuery.Parser.XQueryParseException)
{
    await Console.Error.WriteLineAsync($"Parse error: {ex.Message}").ConfigureAwait(true);
    return 2;
}
catch (XQueryRuntimeException ex)
{
    await Console.Error.WriteLineAsync($"Runtime error [{ex.ErrorCode}]: {ex.Message}").ConfigureAwait(true);
    return 3;
}
// Errors raised by built-in functions are XQueryException, a separate type from the engine's
// XQueryRuntimeException by design. Only the engine family was handled here, so anything a
// function raised fell through to the catch-all below and its `throw` aborted the process with
// a stack dump: `error()` and `xs:integer('nope')` both did, while `1 + 'a'` exited cleanly.
// A spec-defined error is a normal outcome for a query, not a crash.
catch (PhoenixmlDb.XQuery.Functions.XQueryException ex)
{
    await Console.Error.WriteLineAsync($"Runtime error [{ex.ErrorCode}]: {ex.Message}").ConfigureAwait(true);
    return 3;
}
#pragma warning disable CA1031 // the last handler: any failure is reported in one line, not as a crash
catch (Exception ex)
#pragma warning restore CA1031
{
    // One line and exit code 1; the stack trace only with --verbose. It was rethrown, and
    // the runtime printed the trace and ended the process with an abort.
    await Console.Error.WriteLineAsync($"Error: {OneLine(ex.Message)}").ConfigureAwait(true);
    if (options.Verbose)
    {
        await Console.Error.WriteLineAsync(ex.ToString()).ConfigureAwait(true);
    }

    return 1;
}

static string OneLine(string message) => string.Join(' ', message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();

static string FormatBytes(long bytes)
{
    const double KiB = 1024d;
    const double MiB = KiB * 1024d;
    const double GiB = MiB * 1024d;
    if (bytes >= GiB) return $"{bytes / GiB:F2} GiB";
    if (bytes >= MiB) return $"{bytes / MiB:F2} MiB";
    if (bytes >= KiB) return $"{bytes / KiB:F2} KiB";
    return $"{bytes} B";
}

static void DumpPlan(PhysicalOperator op, TextWriter writer, int indent)
{
    var prefix = new string(' ', indent);
    var typeName = op.GetType().Name;

    // Remove "Operator" suffix for readability
    if (typeName.EndsWith("Operator", StringComparison.Ordinal))
        typeName = typeName[..^8];
    if (typeName.EndsWith("Node", StringComparison.Ordinal))
        typeName = typeName[..^4];

    // Collect key properties (non-operator, non-method descriptors)
    var details = new List<string>();
    foreach (var prop in op.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
    {
        if (prop.Name is "EstimatedCost" or "EstimatedCardinality")
            continue;
        if (typeof(PhysicalOperator).IsAssignableFrom(prop.PropertyType))
            continue;
        if (typeof(IEnumerable<PhysicalOperator>).IsAssignableFrom(prop.PropertyType))
            continue;

        try
        {
            var val = prop.GetValue(op);
            if (val == null) continue;

            // Skip large/noisy values
            if (val is System.Delegate) continue;
            if (val is PhysicalOperator) continue;

            var str = val switch
            {
                string s => $"\"{s}\"",
                QName q => q.ToString(),
                bool b => b.ToString().ToLowerInvariant(),
                _ => val.ToString()
            };

            if (!string.IsNullOrEmpty(str) && str != val.GetType().FullName)
                details.Add($"{prop.Name}={str}");
        }
        catch (TargetInvocationException)
        {
            // Skip properties that throw during reflection
        }
    }

    var detailStr = details.Count > 0 ? $"  ({string.Join(", ", details)})" : "";
    writer.WriteLine($"{prefix}{typeName}{detailStr}");

    // Recurse into child operators
    foreach (var prop in op.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
    {
        if (typeof(PhysicalOperator).IsAssignableFrom(prop.PropertyType))
        {
            if (prop.GetValue(op) is PhysicalOperator child)
            {
                writer.WriteLine($"{prefix}  {prop.Name}:");
                DumpPlan(child, writer, indent + 4);
            }
        }
        else if (typeof(IEnumerable<PhysicalOperator>).IsAssignableFrom(prop.PropertyType))
        {
            if (prop.GetValue(op) is IEnumerable<PhysicalOperator> children)
            {
                var list = children.ToList();
                if (list.Count > 0)
                {
                    writer.WriteLine($"{prefix}  {prop.Name}:");
                    foreach (var child in list)
                        DumpPlan(child, writer, indent + 4);
                }
            }
        }
    }
}

static void PrintUsage()
{
    Console.Error.WriteLine("""
        xquery - XQuery 4.0 processor by Endpoint Systems
        Part of PhoeniXML - https://phoenixml.net

        Usage: xquery [options] <expression> [sources...]
               xquery [options] -f <query-file> [sources...]
               command | xquery [options] <expression>

        Execute XQuery expressions against XML and JSON files, directories, or URLs.

        Arguments:
          <expression>       Inline XQuery expression to execute
          [sources...]       XML or JSON files, directories, or URLs to query

        Options:
          -f, --file <path>  Read XQuery from a file instead of inline
          -o, --output <method>
                             Output method: adaptive (default), xml, text, json,
                             html, xhtml
          --stdin            Read XML or JSON input from stdin (waits indefinitely)
          --timeout <ms>     Stdin auto-detection timeout in ms (default: 200)
          -p, --param <name=value>
                             Bind an external variable. Repeat for multiple.
                             Also supports -p:name=value / --param:name=value.
          --timing           Show parse/compile/execute timing + memory usage
          --max-results <N>  Raise the materialization cap (default 2,000,000).
                             Use 0 to disable. Needed for queries that build very
                             large sequences or element constructors.
          --plan             Show the execution plan before running
          --dry-run          Parse and compile only, do not execute
          --validation <strict|lax>
                             Validate the context document against the schemas the
                             query imports, so its nodes are typed. An invalid
                             document is an error (XQDY0027; with strict, XQDY0084
                             for an element with no declaration). Also --val:strict
                             and --val:lax. Default: the document is untyped.
          --allow-write <directory>
                             Let fn:put write files in this directory (and below
                             it, after links are resolved). Repeat for more than
                             one. Without it fn:put is refused.
          --xinclude-root <directory>
                             Turn on XInclude; read local included files only
                             below <directory>. Repeatable.
          -v, --verbose      Show detailed error information
          -h, --help         Show this help message
          --version          Show version information

        Sources:
          Files              Path to an XML file (loaded as fn:doc() target)
          JSON files         Path to a *.json file (its map or array)
          Directories        Path to a directory (all *.xml and *.json files loaded)
          URLs               HTTP/HTTPS URL to fetch XML from
          stdin              XML, or JSON when it begins with '{' or '['

        The first source becomes the context item (.): a document, or the map or
        array of a JSON source. XML sources are available via fn:doc($uri) by
        their path or URL. fn:collection() returns all loaded documents, then the
        JSON items. A source that cannot be loaded is an error (exit code 1).

        A directory can also be read from a query, as in Saxon:
          collection('dir?select=*.json;recurse=yes')
        with select=<glob>, match=<regex>, recurse=yes|no,
        on-error=fail|warning|ignore and content-type=<media type>.

        Examples:
          xquery '//title' books.xml
          xquery 'count(//item)' catalog.xml
          xquery -f transform.xq input.xml
          xquery 'collection()//product' ./data/
          xquery '?items?*?name' order.json
          xquery 'count(collection())' ./orders/
          xquery 'for $o in collection("orders?select=*.json") return $o?id'
          echo '{"a":[1,2,3]}' | xquery 'sum(?a?*)'
          xquery --plan 'for $x in 1 to 10 return $x * $x'
          xquery --timing '//item' large-catalog.xml
          xquery --dry-run -f complex-query.xq
          curl http://example.com/data.xml | xquery '//item/@name'
        """);
}

/// <summary>
/// Parsed command-line options.
/// </summary>
file sealed class CliOptions
{
    public string? Query { get; init; }
    public string? QueryFile { get; init; }
    public List<string> Sources { get; init; } = [];
    public OutputMethod OutputMethod { get; init; } = OutputMethod.Adaptive;
    public bool OutputMethodExplicit { get; init; }
    /// <summary>An -o value that names no output method; reported rather than guessed.</summary>
    public string? OutputMethodError { get; init; }
    public bool ReadStdin { get; init; }
    public bool ExplicitStdin { get; init; }
    public int StdinTimeout { get; init; } = 200;
    public bool Timing { get; init; }
    public bool ShowPlan { get; init; }
    public bool DryRun { get; init; }
    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }
    public bool Verbose { get; init; }
    public List<(string Name, string Value)> Parameters { get; init; } = [];
    /// <summary>The directories <c>--allow-write</c> names: fn:put may write in them, nowhere else.</summary>
    public List<string> AllowWrite { get; init; } = [];
    /// <summary><c>--xinclude-root</c>, repeatable: the folders whose files XInclude may read. Empty: XInclude is off.</summary>
    public List<string> XIncludeRoots { get; init; } = [];
    /// <summary>True if <c>--xinclude-root</c> was the last argument, with no folder.</summary>
    public bool XIncludeRootMissing { get; init; }
    /// <summary>
    /// Cap on items materialised into a single in-memory collection. The default
    /// 2,000,000 fits well within process memory for typical query results but
    /// rejects legitimate large-output queries (e.g. constructing a 10M-child
    /// element). Pass <c>--max-results=0</c> to disable the cap entirely.
    /// </summary>
    public int? MaxResultItems { get; init; }

    /// <summary>
    /// <c>--validation strict|lax</c> (or <c>--val:strict</c>, <c>--val:lax</c>): validation of
    /// the context document. Null, the default, leaves it untyped.
    /// </summary>
    public PhoenixmlDb.XQuery.ValidationMode? InputValidation { get; init; }
    /// <summary>The value given to <c>--validation</c> when it is neither strict nor lax.</summary>
    public string? InvalidValidation { get; init; }

    private static PhoenixmlDb.XQuery.ValidationMode? ValidationModeOf(string value) => value switch
    {
        "strict" => PhoenixmlDb.XQuery.ValidationMode.Strict,
        "lax" => PhoenixmlDb.XQuery.ValidationMode.Lax,
        _ => null,
    };

    public static CliOptions Parse(string[] args)
    {
        var expectingValidation = false;
        PhoenixmlDb.XQuery.ValidationMode? inputValidation = null;
        string? invalidValidation = null;
        string? query = null;
        string? queryFile = null;
        var sources = new List<string>();
        var outputMethod = OutputMethod.Adaptive;
        var outputMethodExplicit = false;
        string? outputMethodError = null;
        var readStdin = false;
        var explicitStdin = false;
        var stdinTimeout = 200;
        var timing = false;
        var showPlan = false;
        var dryRun = false;
        var showHelp = false;
        var showVersion = false;
        var verbose = false;
        var expectingFile = false;
        var expectingOutput = false;
        var expectingTimeout = false;
        var expectingParam = false;
        var expectingMaxResults = false;
        var expectingAllowWrite = false;
        var allowWrite = new List<string>();
        var expectingXIncludeRoot = false;
        var xIncludeRoots = new List<string>();
        int? maxResultItems = null;
        var parameters = new List<(string Name, string Value)>();

        static bool TryParseParam(string spec, out string name, out string value)
        {
            var eq = spec.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                name = "";
                value = "";
                return false;
            }
            name = spec[..eq];
            value = spec[(eq + 1)..];
            return true;
        }

        foreach (var arg in args)
        {
            if (expectingValidation)
            {
                inputValidation = ValidationModeOf(arg);
                if (inputValidation is null)
                    invalidValidation = arg;
                expectingValidation = false;
                continue;
            }

            if (expectingFile)
            {
                queryFile = arg;
                expectingFile = false;
                continue;
            }

            if (expectingAllowWrite)
            {
                allowWrite.Add(arg);
                expectingAllowWrite = false;
                continue;
            }

            if (expectingXIncludeRoot)
            {
                xIncludeRoots.Add(arg);
                expectingXIncludeRoot = false;
                continue;
            }

            if (expectingParam)
            {
                if (TryParseParam(arg, out var pn, out var pv))
                    parameters.Add((pn, pv));
                expectingParam = false;
                continue;
            }

            if (expectingOutput)
            {
                if (OutputMethods.Parse(arg) is { } parsed)
                    outputMethod = parsed;
                else
                    outputMethodError = arg;
                outputMethodExplicit = true;
                expectingOutput = false;
                continue;
            }

            if (expectingTimeout)
            {
                if (int.TryParse(arg, out var ms))
                    stdinTimeout = ms;
                expectingTimeout = false;
                continue;
            }

            if (expectingMaxResults)
            {
                if (int.TryParse(arg, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var cap))
                    maxResultItems = cap;
                expectingMaxResults = false;
                continue;
            }

            switch (arg)
            {
                case "--validation":
                    expectingValidation = true;
                    continue;
                // Saxon's style: -val:strict, -val:lax.
                case "--val:strict" or "--val:lax" or "-val:strict" or "-val:lax":
                    inputValidation = ValidationModeOf(arg[(arg.IndexOf(':', StringComparison.Ordinal) + 1)..]);
                    continue;
                case "-h" or "--help":
                    showHelp = true;
                    break;
                case "--version":
                    showVersion = true;
                    break;
                case "-f" or "--file":
                    expectingFile = true;
                    break;
                case "-o" or "--output":
                    expectingOutput = true;
                    break;
                case "--stdin":
                    readStdin = true;
                    explicitStdin = true;
                    break;
                case "--timeout":
                    expectingTimeout = true;
                    break;
                case "--timing":
                    timing = true;
                    break;
                case "--plan":
                    showPlan = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "-v" or "--verbose":
                    verbose = true;
                    break;
                case "-p" or "--param":
                    expectingParam = true;
                    break;
                case "--max-results":
                    expectingMaxResults = true;
                    break;
                case "--allow-write":
                    expectingAllowWrite = true;
                    break;
                case "--xinclude-root":
                    expectingXIncludeRoot = true;
                    break;
                default:
                    if (arg.StartsWith("--allow-write=", StringComparison.Ordinal))
                        allowWrite.Add(arg["--allow-write=".Length..]);
                    else if (arg.StartsWith("--max-results=", StringComparison.Ordinal))
                    {
                        if (int.TryParse(arg["--max-results=".Length..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var cap))
                            maxResultItems = cap;
                    }
                    else if (arg.StartsWith("-p:", StringComparison.Ordinal) || arg.StartsWith("--param:", StringComparison.Ordinal))
                    {
                        var spec = arg.StartsWith("--param:", StringComparison.Ordinal) ? arg["--param:".Length..] : arg["-p:".Length..];
                        if (TryParseParam(spec, out var pn, out var pv))
                            parameters.Add((pn, pv));
                    }
                    else if (query == null && queryFile == null)
                        query = arg;
                    else
                        sources.Add(arg);
                    break;
            }
        }

        // Auto-detect stdin when piped and no sources given
        if (!readStdin && sources.Count == 0 && !Console.IsInputRedirected)
        {
            // Not piped, no stdin
        }
        else if (!readStdin && sources.Count == 0 && Console.IsInputRedirected)
        {
            readStdin = true;
        }

        return new CliOptions
        {
            Query = query,
            QueryFile = queryFile,
            Sources = sources,
            OutputMethod = outputMethod,
            OutputMethodExplicit = outputMethodExplicit,
            OutputMethodError = outputMethodError,
            ReadStdin = readStdin,
            ExplicitStdin = explicitStdin,
            StdinTimeout = stdinTimeout,
            Timing = timing,
            ShowPlan = showPlan,
            DryRun = dryRun,
            ShowHelp = showHelp,
            ShowVersion = showVersion,
            Verbose = verbose,
            Parameters = parameters,
            AllowWrite = allowWrite,
            XIncludeRoots = xIncludeRoots,
            XIncludeRootMissing = expectingXIncludeRoot,
            MaxResultItems = maxResultItems,
            InputValidation = inputValidation,
            InvalidValidation = expectingValidation ? "" : invalidValidation,
        };
    }
}
