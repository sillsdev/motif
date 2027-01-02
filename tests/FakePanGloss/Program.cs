using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SIL.Motif.FakePanGloss;

/// <summary>
/// Stands in for the real <c>pangloss</c> executable at Motif's process boundary.
/// </summary>
/// <remarks>
/// <para>
/// The fake answers each subcommand used by Motif, including <c>facts</c>, and its <c>describe</c>
/// declaration, exercising the real process
/// boundary without a Rust build.
/// </para>
/// <para>
/// Behaviour is read from <c>_fake-pangloss.json</c> beside the grammar source rather than from the
/// environment. A test owns the candidate directory it exports into, so control travels with the
/// invocation instead of leaking through a variable that outlives it — which matters because xUnit runs
/// test classes in parallel and an environment variable is process-wide.
/// </para>
/// </remarks>
internal static class Program
{
    private static bool _killAfterCommand;

    internal const string BehaviourFileName = "_fake-pangloss.json";

    /// <summary>
    /// Where the exact argv this invocation received is recorded, beside whatever this command's own
    /// behaviour file lives beside — the same convention, so a forwarding test can read back precisely
    /// what reached the process boundary.
    /// </summary>
    internal const string ArgvFileName = "_pangloss-argv.json";

    internal const string EnvironmentFileName = "_pangloss-environment.json";

    /// <summary>Beside a copy of the fake, replaces the version line <c>--version</c> prints.</summary>
    internal const string VersionFileName = "_fake-pangloss-version";

    private const string DescribeOmissionsFileName = "_fake-pangloss-describe-omissions.json";

    /// <summary>Beside a copy of the fake, asks it to log every command it runs to <see cref="InvocationsFileName"/>.</summary>
    internal const string RecordInvocationsSentinel = "_fake-pangloss-record-invocations";

    /// <summary>One command name per line, for each invocation of a copy that carries the sentinel.</summary>
    internal const string InvocationsFileName = "_pangloss-invocations.log";

    /// <summary>Beside a copy, makes --describe declare interfaces.serveOps.generate.</summary>
    internal const string ServeGenerateSentinel = "_fake-pangloss-serve-generate";

    /// <summary>Beside a copy, makes --describe declare interfaces.serveOps.effects; the file holds the declared object, recorded from a real PanGloss.</summary>
    internal const string ServeEffectsSentinel = "_fake-pangloss-serve-effects";

    /// <summary>Beside a recording copy, one word per trace request a resident serve answered.</summary>
    // Open for one record with ReadWrite sharing, so a test reading the log meanwhile is not denied on Windows.
    private static bool ShouldHangLoad(string? directory, int hangCount)
    {
        if (directory is null) return false;
        var counterPath = Path.Combine(directory, "serve-load-attempt.count");
        var attempt = 1;
        if (File.Exists(counterPath) && int.TryParse(File.ReadAllText(counterPath).Trim(), out var previous))
            attempt = previous + 1;
        File.WriteAllText(counterPath, attempt.ToString(CultureInfo.InvariantCulture));
        return attempt <= hangCount;
    }

    private static void AppendLine(string path, string line)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        var bytes = new UTF8Encoding(false).GetBytes(line + "\n");
        stream.Write(bytes, 0, bytes.Length);
    }

    internal const string ServeTraceRequestsFileName = "_pangloss-serve-trace-requests.log";

    /// <summary>One <c>--stored-analyses</c> value per grammar-health run, for a copy that carries the sentinel.</summary>
    internal const string StoredAnalysesFileName = "_pangloss-stored-analyses.log";

    private sealed record Flag(string Name, bool TakesValue);

    private sealed record Command(string Name, string[] Positionals, Flag[] Flags, Func<string[], int> Run);

    private static readonly Command[] Dispatch =
    [
        new("batch", ["grammar", "words.txt"],
            [new("--out", true), new("--word-timeout-ms", true), new("--work-cap", true), new("--capture-cap-mib", true), new("--threads", true),
                new("--work-columns", false), new("--analyses", true), new("--morph-occurrences", false), new("--max-words", true), new("--screen-first", true)], RunBatch),
        new("screen", ["grammar", "wordforms.tsv"],
            [new("--out", true), new("--summary-out", true), new("--query", true), new("--deadline-ms", true), new("--cache-dir", true)], RunScreen),
        new("facts", ["snapshot.json"],
            [new("--out", true), new("--context", true), new("--light", false), new("--json", false)], RunFacts),
        new("import", ["project.fwdata"], [new("--out", true), new("--digest", false)], RunImport),
        new("generate", ["grammar", "root-morpheme-id?", "other-morpheme-id..."], [new("--requests", true), new("--out", true)], RunGenerateBatch),
        new("parse", ["grammar", "word"],
            [new("--trace", true), new("--json", false), new("--trace-details", false), new("--morph-occurrences", false),
                new("--work-cap", true), new("--trace-rejections", true), new("--trace-max-paths", true), new("--rule-costs", true)], RunParse),
        new("serve", [],
            [new("--project", true), new("--work-cap", true), new("--word-timeout-ms", true),
                new("--guess", true)], RunServe),
        new("grammar-health", ["grammar"],
            [new("--out", true), new("--fw-project", true), new("--stored-analyses", true),
                new("--snapshot-out", true), new("--facts-out", true), new("--facts-context", true),
                new("--facts-light", false), new("--shadowed", false)], RunGrammarHealth),
    ];

    private static int Main(string[] args)
    {
        // Emulate a legacy console in a private fake copy so encoding regressions reproduce on every OS.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-legacy-console")))
            Console.OutputEncoding = Encoding.ASCII;
        // Match PanGloss's UTF-8 stdout and stderr even when Windows supplies a legacy console code page.
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        if (args is ["--probe-stream-encoding", var text])
        {
            Console.Out.Write(text);
            Console.Error.Write(text);
            return 0;
        }
        if (args is ["--help"])
        {
            Console.Out.WriteLine("usage: pangloss <command> [options]");
            return 0;
        }
        if (args is ["--version"])
        {
            var behaviour = Behaviour.Read(AppContext.BaseDirectory, "version", probe: true);
            if (behaviour.StandardError is { } error) Console.Error.Write(error);
            if (behaviour.DelayMilliseconds > 0) Thread.Sleep(behaviour.DelayMilliseconds);
            if (behaviour.Mode == "fail") return behaviour.ExitCode;
            var versionFile = Path.Combine(AppContext.BaseDirectory, VersionFileName);
            Console.WriteLine(File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "pangloss " + PinnedVersion());
            return 0;
        }
        if (args is ["--allocate-memory", var requestedBytes])
            return ProbeMemoryLimit(requestedBytes);
        if (args is ["--allocate-memory", var delayedRequestedBytes, var holdMilliseconds])
            return ProbeMemoryLimit(delayedRequestedBytes, holdMilliseconds);
        if (args is ["--reserve-thread-stacks", var threads, var stackBytes])
            return ReserveThreadStacks(threads, stackBytes);
        // Dies from an unhandled exception on purpose: the suite proves no crash dialog holds such a process.
        if (args is ["--crash-unhandled"]) throw new InvalidOperationException("The fake parser was told to crash.");
        if (args.Length == 0)
        {
            Console.Error.WriteLine("usage: pangloss <batch|import> ...");
            return 64;
        }
        var command = args[0] == "--describe" ? null : Dispatch.FirstOrDefault(command => command.Name == args[0]);
        var exitCode = args[0] == "--describe" ? RunDescription(args) : command is null ? Unrecognised(args[0]) : command.Run(args);
        if (_killAfterCommand) System.Diagnostics.Process.GetCurrentProcess().Kill();
        return exitCode;
    }

    /// <summary>The version the embedded pin names, which the default <c>--version</c> reports.</summary>
    private static string PinnedVersion()
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream("pangloss-release.json")!;
        using var pin = JsonDocument.Parse(stream);
        return pin.RootElement.GetProperty("version").GetString()!;
    }

    private static int ProbeMemoryLimit(string requestedBytes, string? holdMilliseconds = null)
    {
        if (!int.TryParse(requestedBytes, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length <= 0)
            return 64;
        var delay = 0;
        if (holdMilliseconds is not null &&
            (!int.TryParse(holdMilliseconds, NumberStyles.None, CultureInfo.InvariantCulture, out delay) || delay < 0))
            return 64;
        try
        {
            var allocation = new byte[length];
            for (var index = 0; index < allocation.Length; index += 4096) allocation[index] = 1;
            if (holdMilliseconds is not null)
                Thread.Sleep(delay);
            GC.KeepAlive(allocation);
            return 0;
        }
        catch (OutOfMemoryException)
        {
            Console.Error.WriteLine("allocation-refused");
            return 73;
        }
    }

    // Runs every thread at once on a stack it reserves and barely touches, as PanGloss's parser threads do.
    private static int ReserveThreadStacks(string requestedThreads, string requestedStackBytes)
    {
        if (!int.TryParse(requestedThreads, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
            count <= 0 ||
            !int.TryParse(requestedStackBytes, NumberStyles.None, CultureInfo.InvariantCulture, out var stackBytes) ||
            stackBytes <= 0)
            return 64;
        using var allStarted = new Barrier(count + 1);
        var threads = new List<Thread>();
        try
        {
            for (var index = 0; index < count; index++)
            {
                var thread = new Thread(() => allStarted.SignalAndWait(), stackBytes) { IsBackground = true };
                thread.Start();
                threads.Add(thread);
            }
        }
        catch (Exception exception) when (exception is OutOfMemoryException or ThreadStartException)
        {
            Console.Error.WriteLine($"thread-start-refused after {threads.Count}: {exception.Message}");
            return 73;
        }
        allStarted.SignalAndWait();
        foreach (var thread in threads) thread.Join();
        Console.WriteLine($"threads-started {threads.Count}");
        return 0;
    }

    private static int RunDescription(string[] args)
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, RecordInvocationsSentinel)))
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, InvocationsFileName), "describe\n");
        var behaviour = Behaviour.Read(AppContext.BaseDirectory, "describe", probe: true);
        if (behaviour.StandardError is { } error) Console.Error.Write(error);
        if (behaviour.Mode == "fail") return behaviour.ExitCode;
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-wrong-description")))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { schema = "pangloss.describe", schemaVersion = 999, binary = "not-pangloss" }));
            return 0;
        }
        // These named sentinels isolate --describe failure modes from the default valid surface.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-describe-malformed")))
        {
            Console.WriteLine("not-json");
            return 0;
        }
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-describe-fail")))
        {
            Console.Error.WriteLine("the fake --describe command was told to fail");
            return 17;
        }
        // This sentinel makes --describe exceed the caller's timeout without affecting normal commands.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-describe-hang")))
        {
            File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-describe-started"), string.Empty);
            Thread.Sleep(Timeout.Infinite);
            return 0;
        }

        var omissionsPath = Path.Combine(AppContext.BaseDirectory, DescribeOmissionsFileName);
        var omissions = File.Exists(omissionsPath)
            ? (JsonSerializer.Deserialize<string[]>(File.ReadAllText(omissionsPath)) ?? []).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        Console.WriteLine(JsonSerializer.Serialize(new
        {
            schema = "pangloss.describe",
            schemaVersion = 2,
            binary = "pangloss",
            interfaces = DescribedInterfaces(),
            facts = new
            {
                format = FactsArtifact.Format,
                schemaVersion = FactsArtifact.SchemaVersion,
                applicationId = FactsArtifact.ApplicationId,
                contextSchema = FactsArtifact.ContextSchema,
                contextSchemaVersion = FactsArtifact.ContextVersion,
            },
            commands = Dispatch.Where(command => !omissions.Contains(command.Name))
                .Select(command => new
            {
                name = command.Name,
                summary = "Controlled test implementation of " + command.Name,
                hidden = false,
                positionals = command.Positionals,
                flags = command.Flags
                    .Where(flag => !omissions.Contains(command.Name + " " + flag.Name)).Select(flag => new
                {
                    name = flag.Name,
                    takes_value = flag.TakesValue,
                    summary = "Test invocation option",
                }),
            }),
        }));
        return 0;
    }

    // Described so the interface pin finds generate; the fake answers no batch.
    private static int RunGenerateBatch(string[] args)
    {
        RecordArgv(AppContext.BaseDirectory, args);
        Console.Error.WriteLine("the fake pangloss describes generate but does not answer it");
        return 64;
    }

    private static int Unrecognised(string command)
    {
        Console.Error.WriteLine($"usage: pangloss <batch|import> ... (got '{command}')");
        return 64;
    }

    // The plain screen; its rows and summary come from the behaviour file.
    private static int RunScreen(string[] args)
    {
        var rowsPath = string.Empty;
        var summaryPath = string.Empty;
        for (var i = 3; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length) rowsPath = args[++i];
            else if (args[i] == "--summary-out" && i + 1 < args.Length) summaryPath = args[++i];
            else if (args[i] is "--query" or "--deadline-ms" or "--cache-dir" && i + 1 < args.Length) i++;
        }
        var directory = Path.GetDirectoryName(Path.GetFullPath(args[1]));
        RecordArgv(directory, args);
        var behaviour = Behaviour.Read(directory, "screen");
        using var deaf = behaviour.IgnoreTermination
            ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => context.Cancel = true)
            : null;
        if (behaviour.HeartbeatPath is { } heartbeat) return Tick(heartbeat, behaviour.ProcessIdPath);
        var refused = behaviour.ScreenBuild;
        var words = File.ReadAllLines(args[2]).Where(line => line.Length > 0).Select(line => line.Split('\t')[0]).ToArray();
        var rows = words.Select((word, index) =>
        {
            var answer = behaviour.ScreenAnswers is { } map && map.TryGetValue(word, out var named) ? named : "undecided";
            var parts = answer.Split(':', 2);
            var reason = parts.Length == 2 ? parts[1] : parts[0] == "undecided" ? "construct.unsupported" : null;
            var row = new Dictionary<string, object?>
            {
                ["type"] = "screen-row", ["index"] = index, ["wordform"] = word, ["outcome"] = parts[0], ["reason"] = reason,
            };
            if (behaviour.ScreenAffected is { } affected) row["affected"] = affected.GetValueOrDefault(word, "maybe");
            return JsonSerializer.Serialize(row);
        });
        File.WriteAllLines(rowsPath, rows);
        File.WriteAllText(summaryPath, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["build"] = new Dictionary<string, object?> { ["status"] = refused ?? "built", ["reason"] = refused is null ? null : "fake" },
        }));
        return 0;
    }

    // batch <project> <words.txt> <out.tsv> [--word-timeout-ms N] [--threads N]
    private static int RunBatch(string[] args)
    {
        if (args.Length < 5 || !args.Contains("--out"))
        {
            Console.Error.WriteLine(
                "usage: pangloss batch <grammar> <words.txt> --out <out.tsv> [--word-timeout-ms N] [--threads N]");
            WriteError("batch", "usage", "batch needs a grammar, a words file and --out.", "See pangloss batch --help.");
            return 2;
        }
        var projectPath = args[1];
        var wordsPath = args[2];
        var outPath = string.Empty;
        string? analysesPath = null;
        var wordTimeoutMs = 0;
        var workCap = "20000000";
        // Only --threads 1 selects the sequential writer; a run that names no number uses several.
        var threads = 0;
        var maxWords = int.MaxValue;
        var workColumns = args.Contains("--work-columns");
        for (var i = 3; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length) outPath = args[++i];
            else if (args[i] == "--word-timeout-ms" && i + 1 < args.Length)
                int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out wordTimeoutMs);
            else if (args[i] == "--work-cap" && i + 1 < args.Length) workCap = args[++i];
            else if (args[i] == "--threads" && i + 1 < args.Length)
                int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out threads);
            else if (args[i] == "--max-words" && i + 1 < args.Length)
            {
                if (int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var limit)) maxWords = limit;
            }
            else if (args[i] == "--analyses" && i + 1 < args.Length) analysesPath = args[++i];
        }
        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath));
        RecordArgv(directory, args);
        var behaviour = Behaviour.Read(directory, "batch");
        // A timed-out word with recoversAtTimeoutMs completes once given that limit, as a slow word does unloaded.
        var recovered = behaviour.Words.Any(word => word.Outcome == "timed-out" &&
            word.RecoversAtTimeoutMs is { } at && wordTimeoutMs >= at);
        behaviour = behaviour with
        {
            Words = behaviour.Words.Select(word => word.Outcome == "timed-out" && word.RecoversAtTimeoutMs is { } at &&
                wordTimeoutMs >= at ? word with
                {
                    Outcome = word.RecoveredOutcome ?? "complete",
                    Attempts = word.RecoveredAttempts ?? word.Attempts,
                    ParserWork = word.RecoveredParserWork ?? word.ParserWork,
                } : word).ToArray(),
        };
        // A capped word with recoversAtWorkCap completes once the work cap is that high, or removed.
        bool RecoversAtThisCap(FakeWord word) => word.Outcome == "capped" && word.RecoversAtWorkCap is { } at &&
            (workCap == "unbounded" || long.TryParse(workCap, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cap) && cap >= at);
        recovered |= behaviour.Words.Any(RecoversAtThisCap);
        behaviour = behaviour with
        {
            Words = behaviour.Words.Select(word => RecoversAtThisCap(word)
                ? word with { Outcome = word.RecoveredOutcome ?? "complete" } : word).ToArray(),
        };
        var words = File.Exists(wordsPath) ? File.ReadAllLines(wordsPath) : Array.Empty<string>();
        if (behaviour.BatchWordsLogPath is { } wordsLogPath)
            File.AppendAllText(wordsLogPath, string.Join(',', words) + "\n");
        if (behaviour.StartedPath is { } startedPath) File.WriteAllText(startedPath, string.Empty);
        if (behaviour.StartOrderPath is { } startOrderPath)
        {
            var order = behaviour.StartOrderAfterPath is { } requiredPath && File.Exists(requiredPath)
                ? "after"
                : "before";
            var pendingPath = startOrderPath + ".pending";
            File.WriteAllText(pendingPath, order);
            File.Move(pendingPath, startOrderPath, overwrite: true);
        }
        if (behaviour.ProcessIdPath is { } processIdPath)
            File.WriteAllText(processIdPath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        var sequential = threads == 1;
        if (behaviour.HoldUntilPath is { } holdUntilPath)
        {
            using var stream = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\n" };
            if (sequential && words.Length > 0) writer.WriteLine($"0\t{words[0]}\tSTARTED");
            var holdExit = WaitForHoldRelease(holdUntilPath, behaviour.HoldTimeoutMs);
            if (holdExit != 0) return holdExit;
        }
        if (behaviour.HeartbeatPath is { } heartbeat)
        {
            using var wordsHandle = File.Open(wordsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Tick(heartbeat, behaviour.ProcessIdPath);
        }
        if (behaviour.DelayMilliseconds > 0)
            Thread.Sleep(behaviour.DelayMilliseconds);
        switch (behaviour.Mode)
        {
            case "noReport":
                // Exits cleanly having written nothing: the caller must not read success from the code alone.
                return behaviour.ExitCode;
            case "crash":
                throw new InvalidOperationException("The fake parser was told to crash during batch analysis.");
            case "malformedReport":
                File.WriteAllText(outPath, BatchTsv(Answers(behaviour, words, maxWords), words, workColumns));
                if (analysesPath is { } malformedPath)
                    File.WriteAllText(malformedPath,
                        "{\"schema\":\"pangloss.parse-analysis\",\"schemaVersion\":1,\"index\":0,\"word\":\"motifa\",\"elapsedMs\":3,\"capped\":false,\"timedOut\":false,\"invalidShape\":false,\"analyses\":[{\"morphs\":[]}],\"unavailable\":[]}\n");
                return behaviour.ExitCode;
            case "fail":
                Console.Error.WriteLine(behaviour.StandardError ?? "the fake parser was told to fail");
                return behaviour.ExitCode == 0 ? 1 : behaviour.ExitCode;
            default:
                var writeExit = WriteBatch(behaviour, Answers(behaviour, words, maxWords), words, outPath, analysesPath,
                    sequential, workColumns);
                if (writeExit != 0) return writeExit;
                if (recovered && behaviour.RetryStandardError is { } retryError) Console.Error.Write(retryError);
                if (!recovered && behaviour.FirstPassStandardError is { } firstPassError) Console.Error.Write(firstPassError);
                return behaviour.ExitCode;
        }
    }

    // What each word answers, by position: a word past --max-words is not parsed.
    private static FakeWord?[] Answers(Behaviour behaviour, IReadOnlyList<string> words, int maxWords) =>
        words.Select((word, index) => index >= maxWords
            ? new FakeWord(word, "not-parsed", ElapsedMs: 0)
            : behaviour.Words.FirstOrDefault(item => item.Word == word)).ToArray();

    // Only one thread streams STARTED rows (ParserRunContract).
    private static int WriteBatch(Behaviour behaviour, IReadOnlyList<FakeWord?> answers, IReadOnlyList<string> words,
        string outPath, string? analysesPath, bool sequential, bool workColumns)
    {
        var rows = BatchTsv(answers, words, workColumns).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var morphology = BatchMorphology(answers, words).Split('\n');
        using var stream = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        // PanGloss ends its lines with a line feed on every system.
        using var writer = new StreamWriter(stream) { AutoFlush = true, NewLine = "\n" };
        using var analyses = analysesPath is null ? null
            : new StreamWriter(new FileStream(analysesPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                { AutoFlush = true, NewLine = "\n" };
        for (var index = 0; index < words.Count; index++)
        {
            if (behaviour.FailAfterWords == index)
            {
                Console.Error.WriteLine(behaviour.StandardError);
                return behaviour.ExitCode;
            }
            if (sequential && answers[index]?.Outcome != "not-parsed")
                writer.WriteLine($"{index}\t{words[index]}\tSTARTED");
            if (behaviour.StreamProgress)
            {
                if (behaviour.HoldEachWordUntil is { } wordRelease)
                {
                    var wordExit = WaitForHoldRelease(wordRelease + "." + index, behaviour.HoldTimeoutMs);
                    if (wordExit != 0) return wordExit;
                }
                else Thread.Sleep(behaviour.DelayMilliseconds);
            }
            // Before its row, so a reader that sees the row finds the analysis.
            analyses?.WriteLine(morphology[index]);
            writer.WriteLine(rows[index]);
        }
        if (behaviour.HoldAfterLastWordUntil is { } exitRelease)
            return WaitForHoldRelease(exitRelease, behaviour.HoldTimeoutMs);
        return 0;
    }

    // idx\tword\tms\tstatus\tsignature — the row shape Motif's BatchTsvParser reads.
    private static string BatchTsv(IReadOnlyList<FakeWord?> answers, IReadOnlyList<string> words, bool workColumns)
    {
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < words.Count; i++)
        {
            var known = answers[i];
            var status = known?.Outcome switch
            {
                "capped" => "CAP",
                "memory-capped" => "MEMCAP",
                "timed-out" => "TIMEOUT",
                "not-parsed" => "NOTPARSED",
                "screened" => "SCREENED",
                _ => "ok",
            };
            var signature = known?.Signature ?? (known is { Outcome: "complete" } ? words[i] + "-sig" : "-");
            var elapsed = known?.Outcome == "screened" ? 0 : known?.ElapsedMs ?? 3;
            builder.Append(i).Append('\t').Append(words[i]).Append('\t')
                .Append(elapsed.ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(status).Append('\t').Append(signature);
            if (workColumns) builder.Append('\t').Append(known?.Outcome == "screened" ? known?.ParserWork ?? 0 : known?.ParserWork);
            builder.Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>Writes the <c>pangloss.error</c> document PanGloss prints on stdout.</summary>
    private static void WriteError(string command, string code, string message, string hint) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(new
        {
            schema = "pangloss.error", schemaVersion = 1, code, command, message, hint,
        }));

    private static int RunImport(string[] args)
    {
        var digestOnly = args.Length == 3 && args[2] == "--digest";
        if (!digestOnly && (args.Length != 4 || args[2] != "--out"))
        {
            Console.Error.WriteLine("usage: pangloss import <fwDataPath> (--out <grammarJsonPath> | --digest)");
            WriteError("import", "usage", "import needs a project path and --out.", "See pangloss import --help.");
            return 2;
        }

        var fwDataPath = args[1];
        var grammarJsonPath = digestOnly ? "" : args[3];
        var directory = Path.GetDirectoryName(Path.GetFullPath(fwDataPath));
        RecordArgv(directory, args);
        var behaviour = Behaviour.Read(directory, "import");

        if (behaviour.HeartbeatPath is { } heartbeat) return Tick(heartbeat, behaviour.ProcessIdPath);

        if (behaviour.DelayMilliseconds > 0)
            Thread.Sleep(behaviour.DelayMilliseconds);

        switch (behaviour.Mode)
        {
            case "noReport":
                // Exits cleanly having written nothing: the caller must not read success from the code alone.
                return behaviour.ExitCode;
            case "malformedReport":
                File.WriteAllText(grammarJsonPath, "{ this is not json");
                return behaviour.ExitCode;
            case "fail":
                Console.Error.WriteLine(behaviour.StandardError ?? "the fake parser was told to fail");
                return behaviour.ExitCode == 0 ? 1 : behaviour.ExitCode;
            default:
                if (digestOnly)
                {
                    var rawDigest = Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-grammar-digest-json");
                    if (File.Exists(rawDigest))
                    {
                        Console.WriteLine(File.ReadAllText(rawDigest));
                        return behaviour.ExitCode;
                    }
                    // A test fixes the digest to stand for two saves whose grammar is the same.
                    var fixedDigest = Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-grammar-digest");
                    var digest = File.Exists(fixedDigest) ? File.ReadAllText(fixedDigest).Trim()
                        : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(fwDataPath)));
                    var whenHolding = Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-grammar-digest-when");
                    if (File.Exists(whenHolding) && File.ReadAllText(whenHolding).Split('\t') is [var held, var other] &&
                        File.ReadAllText(fwDataPath).Contains(held, StringComparison.Ordinal))
                        digest = other;
                    // Stands for a grammar that changes with every save that adds one more of the text.
                    var counting = Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-grammar-digest-count");
                    if (File.Exists(counting))
                        digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(File.ReadAllText(fwDataPath)
                                .Split(File.ReadAllText(counting)).Length.ToString(CultureInfo.InvariantCulture))));
                    Console.WriteLine(JsonSerializer.Serialize(new { grammarDigest = "sha256:" + digest,
                        grammarDigestSemantics = "snapshot-grammar-sha256-v2", complete = true }));
                    return behaviour.ExitCode;
                }
                var factsFixturePath = Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-facts.json");
                File.WriteAllText(grammarJsonPath, File.Exists(factsFixturePath)
                    ? FactsSnapshotJson()
                    : GrammarJson(behaviour));
                return behaviour.ExitCode;
        }
    }

    private static int RunFacts(string[] args)
    {
        if (args.Length < 2)
            return FailFacts("invalid_context", "usage: facts <snapshot.json> --out <facts.sqlite> --context <context.json> [--json]");

        var snapshotPath = args[1];
        var directory = Path.GetDirectoryName(Path.GetFullPath(snapshotPath));
        RecordArgv(directory, args);
        var outputPath = default(string);
        var contextPath = default(string);
        var json = false;
        var light = false;
        for (var index = 2; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--light":
                    light = true;
                    break;
                case "--out":
                    if (++index == args.Length) return FailFacts("invalid_context", "--out requires a path");
                    outputPath = args[index];
                    break;
                case "--context":
                    if (++index == args.Length) return FailFacts("invalid_context", "--context requires a path");
                    contextPath = args[index];
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    return FailFacts("invalid_context", $"unknown facts argument {args[index]}");
            }
        }
        if (outputPath is null) return FailFacts("invalid_context", "--out is required");
        if (contextPath is null) return FailFacts("invalid_context", "--context is required");
        if (Path.GetExtension(snapshotPath) != ".json")
            return FailFacts("unsupported_facts_source", "facts accepts only current pg-snapshot JSON input");
        if (SamePath(snapshotPath, outputPath) || SamePath(contextPath, outputPath))
            return FailFacts("input_output_collision", "the output path resolves to an input file");
        if (File.Exists(outputPath)) return FailFacts("output_exists", "the output path already exists");

        var behaviour = Behaviour.Read(directory, "facts");
        if (behaviour.StartupDelayMilliseconds > 0) Thread.Sleep(behaviour.StartupDelayMilliseconds);
        if (behaviour.HeartbeatPath is { } heartbeat) return Tick(heartbeat, behaviour.ProcessIdPath);
        if (behaviour.DelayMilliseconds > 0) Thread.Sleep(behaviour.DelayMilliseconds);
        if (behaviour.Mode == "noReport") return behaviour.ExitCode;
        if (behaviour.Mode == "fail")
            return FailFacts("facts_write_failed", behaviour.StandardError ?? "the fake facts command was told to fail");

        try
        {
            var result = FactsArtifact.Write(snapshotPath, contextPath, outputPath, behaviour.Mode,
                Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-facts.json"), light);
            if (json && behaviour.Mode == "missingApplicationId")
            {
                var document = JsonSerializer.SerializeToNode(result)!.AsObject();
                document.Remove("applicationId");
                Console.WriteLine(document.ToJsonString());
            }
            else if (json) Console.WriteLine(JsonSerializer.Serialize(result));
            else
                Console.WriteLine($"wrote {outputPath} ({result.outputBytes} bytes, {result.outputSha256}, " +
                    $"schema {result.factsSchemaVersion}, compile {result.compileStatus})");
            if (result.compileStatus == "refused")
            {
                Console.Error.WriteLine(
                    "pangloss facts: compile_refused: authored and diagnostic facts were published; effective grammar is unavailable");
                return behaviour.ExitCode == 0 ? 1 : behaviour.ExitCode;
            }
            return behaviour.ExitCode;
        }
        catch (FactsArtifactException exception)
        {
            return FailFacts(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            return FailFacts("facts_write_failed", exception.Message);
        }
    }

    private static bool SamePath(string input, string output) =>
        string.Equals(Path.GetFullPath(input), Path.GetFullPath(output),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static int FailFacts(string code, string message)
    {
        Console.Error.WriteLine($"pangloss facts: {code}: {message}");
        return 1;
    }

    // parse <grammar> <word> --trace --json --trace-details
    private static int RunParse(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: pangloss parse <grammar> <word> --trace --json --trace-details");
            return 64;
        }
        var grammarPath = args[1];
        var word = args[2];
        var directory = Path.GetDirectoryName(Path.GetFullPath(grammarPath));
        RecordArgv(directory, args);
        var behaviour = Behaviour.Read(directory, "parse");

        if (behaviour.HeartbeatPath is { } heartbeat) return Tick(heartbeat, behaviour.ProcessIdPath);

        if (behaviour.DelayMilliseconds > 0)
            Thread.Sleep(behaviour.DelayMilliseconds);

        if (behaviour.Mode == "fail")
        {
            var failure = behaviour.StandardError ?? "the fake parser was told to fail";
            Console.Error.WriteLine(failure);
            var failExit = behaviour.ExitCode == 0 ? 1 : behaviour.ExitCode;
            if (failExit is 2 or 3) WriteError(args[0], failExit == 2 ? "usage" : "missing_prerequisite", failure, "See pangloss --help.");
            return failExit;
        }

        var signature = behaviour.TraceSignature ?? word + "-sig";
        // parse --rule-costs[=N] prints the parse line, then the costs on one `ruleCosts:` line, and no trace document.
        if (args.Any(argument => argument.StartsWith("--rule-costs", StringComparison.Ordinal)))
        {
            Console.Out.Write(word + "\t" + signature + "\n");
            if (behaviour.RuleCostsJson is { } costs) Console.Out.Write("ruleCosts:\t" + costs + "\n");
            return behaviour.ExitCode;
        }
        // Emit the trace envelope as bytes, matching serde_json's unescaped UTF-8 output.
        var envelope = TraceEnvelope(word, signature, behaviour.TraceJson, behaviour.TraceCapped,
            behaviour.TraceTimedOut, behaviour.TraceAnalyses);
        using (var stdout = Console.OpenStandardOutput())
            stdout.Write(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(envelope));
        return behaviour.ExitCode;
    }

    // A copy beside which this sentinel sits declares the traced serve generate op, as PanGloss's --describe does.
    private static object DescribedInterfaces()
    {
        var interfaces = new Dictionary<string, object>
        {
            ["serve"] = new { schema = "pangloss.serve", schemaVersion = 4, form = "jsonl" },
            ["batchTsv"] = new { schema = "pangloss.batch-tsv", schemaVersion = 5, form = "tsv" },
            ["diagnostic"] = new { schema = "pangloss.diagnostic", schemaVersion = 3, modes = new[] { "lineage" } },
        };
        var ops = new Dictionary<string, object>();
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, ServeGenerateSentinel)))
            ops["generate"] = new { version = 1, trace = true, requestSchema = 1 };
        if (Path.Combine(AppContext.BaseDirectory, ServeEffectsSentinel) is var effects && File.Exists(effects))
            ops["effects"] = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(effects));
        if (ops.Count > 0) interfaces["serveOps"] = ops;
        return interfaces;
    }

    // One generate op: the reply configured for the request's root, else the general one; logs the request.
    private static string AnswerGenerate(JsonElement request, string line, Behaviour behaviour)
    {
        var id = request.GetProperty("id").GetString();
        if (behaviour.ServeGenerateLog is { } log) AppendLine(log, line);
        var root = request.TryGetProperty("request", out var body) && body.TryGetProperty("root", out var r) &&
            r.TryGetProperty("entryGuid", out var guid) ? guid.GetString() : null;
        JsonElement? reply = root is not null && behaviour.ServeGenerateByRoot?.TryGetValue(root, out var chosen) == true
            ? chosen : behaviour.ServeGenerate;
        if (reply is not { ValueKind: JsonValueKind.Object } answer)
            return JsonSerializer.Serialize(new { id, type = "error", code = "unknown_entry", message = "the fake has no answer for this entry" });
        if (answer.TryGetProperty("error", out var error))
            return JsonSerializer.Serialize(new { id, type = "error", code = error.GetProperty("code").GetString(),
                message = error.GetProperty("message").GetString() });
        var fields = new Dictionary<string, JsonElement>();
        foreach (var property in answer.EnumerateObject()) fields[property.Name] = property.Value;
        var text = new StringBuilder("{\"id\":" + JsonSerializer.Serialize(id) + ",\"type\":\"result\",\"op\":\"generate\"");
        foreach (var (name, value) in fields.Where(field => field.Key is not ("id" or "type" or "op"))) text.Append(',').Append(JsonSerializer.Serialize(name)).Append(':').Append(value.GetRawText());
        return text.Append('}').ToString();
    }

    // One effects op: the recorded reply, written back under the request's id; logs the request.
    private static string AnswerEffects(JsonElement request, string line, Behaviour behaviour)
    {
        var id = request.GetProperty("id").GetString();
        if (behaviour.ServeEffectsLog is { } log) AppendLine(log, line);
        if (behaviour.ServeEffects is not { ValueKind: JsonValueKind.Object } recorded)
            return JsonSerializer.Serialize(new { id, type = "error", code = "unknown_morpheme", message = "the fake has no answer for this morpheme" });
        var node = System.Text.Json.Nodes.JsonNode.Parse(recorded.GetRawText())!.AsObject();
        node["id"] = id;
        return node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    // serve --project <path>: the resident protocol. One JSON line in, one JSON line out, in order.
    private static int RunServe(string[] args)
    {
        var at = Array.IndexOf(args, "--project");
        if (at < 0 || at + 1 >= args.Length)
        {
            Console.Error.WriteLine("usage: pangloss serve --project <path> [flags]");
            return 64;
        }
        var project = args[at + 1];
        var directory = Path.GetDirectoryName(Path.GetFullPath(project));
        RecordArgv(directory, args);
        var behaviour = Behaviour.Read(directory, "serve");
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true, NewLine = "\n" };
        if (behaviour.ServeStartLog is { } startLog)
            AppendLine(startLog, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        if (behaviour.ServeArgvLog is { } argvLog) AppendLine(argvLog, JsonSerializer.Serialize(args));
        if (behaviour.ServeLoadStderr is { } loadStderr)
        {
            foreach (var stderrLine in loadStderr.Split('\n'))
                Console.Error.WriteLine(stderrLine);
            Console.Error.Flush();
        }
        if (behaviour.ServeLoadHangCount > 0 && ShouldHangLoad(directory, behaviour.ServeLoadHangCount))
            Thread.Sleep(Timeout.Infinite);
        if (behaviour.ServeLoadDelayMs > 0) Thread.Sleep(behaviour.ServeLoadDelayMs);
        if (behaviour.ServeFatalCode is { } fatalCode)
        {
            output.WriteLine(JsonSerializer.Serialize(new { type = "fatal", code = fatalCode, message = "the fake serve was told to fail" }));
            return 1;
        }
        // A grammar that fails to compile is a fatal load_failed, as in real serve; the word then runs cold.
        if (behaviour.Mode == "fail")
        {
            output.WriteLine(JsonSerializer.Serialize(new { type = "fatal", code = "grammar_load_failed",
                message = behaviour.StandardError ?? "the fake parser was told to fail" }));
            return 1;
        }
        if (behaviour.ServeCrashOnLoad) Environment.Exit(77);
        output.WriteLine("{\"type\":\"ready\",\"schema\":\"pangloss.serve\",\"schemaVersion\":" + behaviour.ServeProtocol.ToString(CultureInfo.InvariantCulture) +
            ",\"loadMs\":5,\"diagnostics\":[]}");
        byte[]? hog = null;
        if (behaviour.ServeAllocateBytes > 0)
        {
            hog = new byte[behaviour.ServeAllocateBytes];
            for (var index = 0; index < hog.Length; index += 4096) hog[index] = 1;
        }
        var input = new StreamReader(Console.OpenStandardInput(), utf8);
        while (input.ReadLine() is { } line)
        {
            using var request = JsonDocument.Parse(line);
            var id = request.RootElement.GetProperty("id").GetString();
            var op = request.RootElement.GetProperty("op").GetString();
            if (op == "shutdown")
            {
                output.WriteLine(JsonSerializer.Serialize(new { id, type = "bye" }));
                return 0;
            }
            if (op == "generate")
            {
                output.WriteLine(AnswerGenerate(request.RootElement, line, behaviour));
                continue;
            }
            if (op == "effects")
            {
                output.WriteLine(AnswerEffects(request.RootElement, line, behaviour));
                continue;
            }
            var word = request.RootElement.GetProperty("word").GetString() ?? string.Empty;
            if (behaviour.ServeParseLog is { } parseLog) AppendLine(parseLog, line);
            if (behaviour.ServeRequestLog is { } requestLog) AppendLine(requestLog, word);
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, RecordInvocationsSentinel)))
                File.AppendAllText(Path.Combine(AppContext.BaseDirectory, ServeTraceRequestsFileName), word + "\n");
            if (word == "hang") Thread.Sleep(Timeout.Infinite);
            // "hold" answers once a file named "release" appears beside the project, so a test decides when.
            if (word == "hold")
                while (!File.Exists(Path.Combine(directory!, "release"))) Thread.Sleep(20);
            if (behaviour.ServeRequestDelayMs > 0) Thread.Sleep(behaviour.ServeRequestDelayMs);
            if (word == "partial")
            {
                // As serve does on an abrupt stdin end: half a response line, no newline, then exit.
                output.Write("{\"id\":" + JsonSerializer.Serialize(id) + ",\"type\":\"result\",\"exitCode\":0,\"resu");
                output.Flush();
                return 0;
            }
            if (word == "boom")
            {
                output.WriteLine(JsonSerializer.Serialize(new { id, type = "error", code = "parse-failed", message = "the fake word failed" }));
                continue;
            }
            var envelope = TraceEnvelope(word, behaviour.TraceSignature ?? word + "-sig", behaviour.TraceJson,
                behaviour.TraceCapped, behaviour.TraceTimedOut, behaviour.TraceAnalyses);
            var counts = (behaviour.ServeParserWork is { } work ? ",\"workSteps\":" + work.ToString(CultureInfo.InvariantCulture) : "");
            output.WriteLine("{\"id\":" + JsonSerializer.Serialize(id) + ",\"type\":\"result\",\"exitCode\":" +
                behaviour.ServeExitCode.ToString(CultureInfo.InvariantCulture) + counts + ",\"status\":" + JsonSerializer.Serialize(behaviour.ServeStatus ?? "future-status") + ",\"result\":" + envelope + "}");
        }
        GC.KeepAlive(hog);
        return 0;
    }

    private static readonly JsonSerializerOptions Unescaped =
        new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static int WaitForHoldRelease(string releasePath, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + Math.Max(1, timeoutMs);
        while (!File.Exists(releasePath) && Environment.TickCount64 < deadline) Thread.Sleep(10);
        if (File.Exists(releasePath)) return 0;
        Console.Error.WriteLine("fake parser hold timed out waiting for release");
        return 86;
    }

    // The embedded tree stays verbatim so malformed-tree tests exercise the consumer boundary.
    private static string TraceEnvelope(string word, string signature, string? treeJson, bool capped, bool timedOut,
        IReadOnlyList<JsonElement>? analyses) =>
        "{\"schema\":\"pangloss.trace-details\",\"schemaVersion\":7,\"word\":" + JsonSerializer.Serialize(word, Unescaped) +
        ",\"search\":{\"completed\":" + (capped || timedOut ? "false" : "true") +
        ",\"capped\":" + (capped ? "true" : "false") +
        ",\"timedOut\":" + (timedOut ? "true" : "false") +
        ",\"invalidShape\":false,\"elapsedNs\":1500000}" +
        ",\"result\":{\"signature\":" + JsonSerializer.Serialize(signature) + ",\"guessed\":false,\"analyses\":" +
        JsonSerializer.Serialize(analyses ?? Array.Empty<JsonElement>(), Unescaped) + "}" +
        ",\"categories\":{\"morphRule\":{\"attempts\":3,\"work\":12,\"outputs\":2,\"notApplied\":1,\"noRoot\":0," +
        "\"surfaceMismatch\":0,\"uses\":1,\"timingAvailable\":true,\"selfElapsedNs\":48700}," +
        "\"phonRule\":{\"attempts\":0,\"work\":0,\"outputs\":0,\"notApplied\":0,\"noRoot\":0," +
        "\"surfaceMismatch\":0,\"uses\":0,\"timingAvailable\":false,\"selfElapsedNs\":null}}" +
        ",\"trace\":" + (treeJson ?? "null") + "}";

    // grammar-health <grammar> [--out <out.json>] [--fw-project <project>] [--stored-analyses bounded|all|off]
    private static int RunGrammarHealth(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine(
                "usage: pangloss grammar-health <grammar> [--out <out.json>] [--fw-project <project>] [--stored-analyses bounded|all|off]");
            WriteError("grammar-health", "usage", "grammar-health needs a grammar path.", "See pangloss grammar-health --help.");
            return 2;
        }
        var storedAnalysesIndex = Array.IndexOf(args, "--stored-analyses");
        if (storedAnalysesIndex >= 0 &&
            (storedAnalysesIndex + 1 >= args.Length || args[storedAnalysesIndex + 1] is not ("bounded" or "all" or "off")))
        {
            Console.Error.WriteLine("pangloss grammar-health: --stored-analyses expects bounded, all or off");
            return 64;
        }
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, RecordInvocationsSentinel)))
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, StoredAnalysesFileName),
                (storedAnalysesIndex < 0 ? "bounded" : args[storedAnalysesIndex + 1]) + "\n");
        var grammarPath = args[1];
        var outIndex = Array.IndexOf(args, "--out");
        var outPath = outIndex >= 0 && outIndex + 1 < args.Length ? args[outIndex + 1] : null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(grammarPath));
        RecordArgv(directory, args);
        var behaviour = Behaviour.Read(directory, "grammar-health");

        if (behaviour.StartedPath is { } startedPath) File.WriteAllText(startedPath, string.Empty);
        if (behaviour.HoldUntilPath is { } holdUntilPath)
        {
            var holdExit = WaitForHoldRelease(holdUntilPath, behaviour.HoldTimeoutMs);
            if (holdExit != 0) return holdExit;
        }

        if (behaviour.HeartbeatPath is { } heartbeat) return Tick(heartbeat, behaviour.ProcessIdPath);
        if (behaviour.DelayMilliseconds > 0) Thread.Sleep(behaviour.DelayMilliseconds);

        if (behaviour.Mode == "fail")
        {
            var failure = behaviour.StandardError ?? "the fake parser was told to fail";
            Console.Error.WriteLine(failure);
            var failExit = behaviour.ExitCode == 0 ? 1 : behaviour.ExitCode;
            if (failExit is 2 or 3) WriteError(args[0], failExit == 2 ? "usage" : "missing_prerequisite", failure, "See pangloss --help.");
            return failExit;
        }

        var snapshotIndex = Array.IndexOf(args, "--snapshot-out");
        var factsIndex = Array.IndexOf(args, "--facts-out");
        var contextIndex = Array.IndexOf(args, "--facts-context");
        var writesFacts = factsIndex >= 0 && contextIndex >= 0;
        if (snapshotIndex >= 0 || writesFacts)
        {
            // Facts alone are built from the snapshot in memory; this fake keeps it beside them for as long as it reads it.
            var snapshotPath = snapshotIndex >= 0 ? args[snapshotIndex + 1] : args[factsIndex + 1] + ".snapshot";
            File.WriteAllText(snapshotPath, FactsSnapshotJson());
            if (writesFacts)
            {
                var factsBehaviour = Behaviour.Read(directory, "facts");
                if (factsBehaviour.Mode == "fail") return 1;
                var filled = Path.Combine(directory!, "_fake-pangloss-filled");
                if (factsBehaviour.Mode == "fullOnce" && !File.Exists(filled))
                {
                    File.WriteAllText(filled, args[factsIndex + 1]);
                    Console.Error.WriteLine("pangloss: database or disk is full");
                    return 1;
                }
                if (factsBehaviour.Mode != "noReport")
                    _ = FactsArtifact.Write(snapshotPath, args[contextIndex + 1], args[factsIndex + 1],
                        factsBehaviour.Mode == "fullOnce" ? "succeed" : factsBehaviour.Mode, Path.Combine(AppContext.BaseDirectory, "_fake-pangloss-facts.json"),
                        args.Contains("--facts-light"));
            }
            if (snapshotIndex < 0) File.Delete(snapshotPath);
        }
        var isFwData = Path.GetExtension(grammarPath).Equals(".fwdata", StringComparison.OrdinalIgnoreCase);
        var projectArgumentIndex = Array.IndexOf(args, "--fw-project");
        var explicitProjectName = projectArgumentIndex >= 0 && projectArgumentIndex + 1 < args.Length
            ? args[projectArgumentIndex + 1]
            : null;
        var projectName = explicitProjectName ?? (isFwData ? Path.GetFileNameWithoutExtension(grammarPath) : null);
        var projectSource = explicitProjectName is not null ? "argument" : isFwData ? "fwdata_path" : null;
        var encodedProjectName = projectName is null ? null
            : Uri.EscapeDataString(projectName).Replace("%20", "+", StringComparison.Ordinal);
        var openGuid = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        object fieldworks = encodedProjectName is null
            ? new { status = "unavailable", reason = "missing_project", guid = openGuid }
            : new
            {
                status = "available",
                guid = openGuid,
                tool = "phonemeEdit",
                url = $"silfw://localhost/link?database={encodedProjectName}&tool=phonemeEdit&guid={openGuid}&tag=",
            };
        var json = behaviour.GrammarHealthReportJson ?? JsonSerializer.Serialize(new
        {
            schema = "pangloss.grammar-health", schemaVersion = 6, fst_checked = false, fst_check_error = (string?)null, locale = "en",
            fieldworks_project = new { name = projectName, source = projectSource },
            summary = new[]
            {
                new { code = "fwdata.empty-representation", group_name = "Empty item representation", blocks_fst = false, fst_reason = (string?)null, level = "warning", count = 1 },
                new { code = "fwdata.only-first-used", group_name = "Only first list item is used", blocks_fst = false, fst_reason = (string?)null, level = "info", count = 1 },
                new { code = "hc-duplicate-feature-bundle", group_name = "Duplicate segment features", blocks_fst = false, fst_reason = (string?)null, level = "warning", count = 1 },
            },
            diagnostics = new object[]
            {
                new
                {
                    blocks_fst = false, fst_reason = (string?)null, level = "warning",
                    code = "fwdata.empty-representation",
                    group_name = "Empty item representation",
                    origin = "import",
                    description = "A boundary marker has no representation.",
                    guidance = "Add a representation to the named boundary marker.",
                    title = "Empty item representation", explanation = "A boundary marker has no representation.", help_path = (string?)null, help_body = (string?)null,
                    fieldworks_places = Array.Empty<object>(), scope = "object",
                    subjects = new object[]
                    {
                        new
                        {
                            kind = "PhBdryMarker", status = "object", field = (string?)null, source_class = (string?)null,
                            title = "+",
                            subtitle = (string?)null,
                            guid = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
                            internal_id = (string?)null,
                            opens_in = new { tool = "phonemeEdit", guid = openGuid },
                            fieldworks,
                        },
                    },
                },
                new
                {
                    blocks_fst = false, fst_reason = (string?)null, level = "info",
                    code = "fwdata.only-first-used",
                    group_name = "Only first list item is used",
                    origin = "import",
                    description = "Only the first phoneme set is loaded.",
                    guidance = "Check the project's phoneme sets.",
                    title = "Only first list item is used", explanation = "Only the first phoneme set is loaded.", help_path = (string?)null, help_body = (string?)null,
                    fieldworks_places = Array.Empty<object>(), scope = "project_settings",
                    subjects = Array.Empty<object>(),
                },
                new
                {
                    blocks_fst = false, fst_reason = (string?)null, level = "warning",
                    code = "hc-duplicate-feature-bundle",
                    group_name = "Duplicate segment features",
                    origin = "check",
                    description = "Phonemes /n/ and /s/ share the same feature values.",
                    guidance = "Assign distinct feature values to these phonemes.",
                    title = "Duplicate segment features", explanation = "Phonemes /n/ and /s/ share the same feature values.", help_path = (string?)null, help_body = (string?)null,
                    fieldworks_places = Array.Empty<object>(), scope = "object",
                    subjects = new object[]
                    {
                        new
                        {
                            kind = "PhPhonemeSet", status = "object", field = (string?)null, source_class = (string?)null,
                            title = "Main phoneme set",
                            subtitle = (string?)null,
                            guid = (string?)null,
                            internal_id = "table#0:table1",
                            fieldworks = new { status = "unavailable", reason = "guid_not_recorded", guid = (string?)null },
                        },
                    },
                },
            },
        });
        // Like PanGloss, a run that asked for --shadowed carries the section; this one finds nothing shadowed.
        if (behaviour.GrammarHealthReportJson is null && args.Contains("--shadowed"))
            json = json[..^1] + ",\"shadowed_alternates\":{\"alternates\":[],\"complete\":true," +
                "\"counts\":{\"maybe_shadowed\":0,\"selectable\":0,\"shadowed\":0},\"deadContinuations\":[]," +
                "\"deadCounts\":{\"live\":0,\"maybe\":0,\"proven\":0}}}";
        if (outPath is not null) File.WriteAllText(outPath, json);
        else Console.Out.Write(json);
        Console.Error.WriteLine("grammar-health complete: 2 warning(s), 1 info");
        return behaviour.ExitCode;
    }

    // Publications are folders named by their bundle's 64-hex-digit SHA-256 digest.
    private static bool IsBaselinePublication(string? directory) =>
        directory is not null && Path.GetFileName(directory) is { Length: 64 } name && name.All(char.IsAsciiHexDigit);

    private static void RecordArgv(string? directory, string[] args)
    {
        // Only a copy carrying the sentinel logs, so the shared fake never accumulates a record.
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, RecordInvocationsSentinel)))
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, InvocationsFileName), args[0] + "\n");
        var serialized = JsonSerializer.Serialize(args);
        // A published Baseline's layout allows no extra files, so no command records anything beside one.
        if (directory is null || IsBaselinePublication(directory)) return;
        File.WriteAllText(Path.Combine(directory, ArgvFileName), serialized);
        File.WriteAllText(Path.Combine(directory, EnvironmentFileName), JsonSerializer.Serialize(
            Environment.GetEnvironmentVariables().Keys.Cast<string>().OrderBy(name => name)));
    }

    private static string GrammarJson(Behaviour behaviour) =>
        JsonSerializer.Serialize(new
        {
            semanticDigest = behaviour.SemanticDigest,
            sourceSha256 = behaviour.SourceSha256,
            modelFingerprint = behaviour.ModelFingerprint,
            rules = Array.Empty<object>(),
        }, new JsonSerializerOptions { WriteIndented = true });

    private static string FactsSnapshotJson() => JsonSerializer.Serialize(new
    {
        format = "pangloss-project",
        version = 1,
        project = new { name = "Fake project" },
        conversionProvenance = new { schemaVersion = 1, sourceInventoryStatus = "synthetic" },
    });

    /// Ticks forever so a caller can prove that cancelling it actually stops the process.
    private static int Tick(string heartbeatPath, string? processIdPath)
    {
        if (processIdPath is not null)
            File.WriteAllText(processIdPath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        for (var counter = 1; ; counter++)
        {
            File.WriteAllText(heartbeatPath, counter.ToString(CultureInfo.InvariantCulture));
            Thread.Sleep(50);
        }
    }

    private static string BatchMorphology(IReadOnlyList<FakeWord?> answers, IReadOnlyList<string> words) =>
        string.Join("\n", words.Select((word, index) =>
        {
            var known = answers[index];
            var hasFindings = known?.Signature is { } signature ? signature != "-" : known?.Outcome == "complete";
            if (known?.Outcome == "not-parsed")
                return JsonSerializer.Serialize(new
                {
                    schema = "pangloss.parse-analysis", schemaVersion = 1, index, word, elapsedMs = known?.ElapsedMs ?? 0,
                    capped = false, timedOut = false, invalidShape = false,
                    analyses = Array.Empty<object>(), unavailable = Array.Empty<string>(), notParsed = true,
                });
            if (known?.Outcome == "screened")
                return JsonSerializer.Serialize(new
                {
                    schema = "pangloss.parse-analysis", schemaVersion = 1, index, word, elapsedMs = 0,
                    capped = false, timedOut = false, invalidShape = false,
                    analyses = Array.Empty<object>(), unavailable = Array.Empty<string>(), screened = true,
                });
            return JsonSerializer.Serialize(new
            {
                schema = "pangloss.parse-analysis", schemaVersion = 1, index, word, elapsedMs = known?.ElapsedMs ?? 3,
                attempts = known?.Attempts,
                capped = known?.Outcome is "capped" or "memory-capped", timedOut = known?.Outcome == "timed-out", invalidShape = false,
                analyses = known?.Analyses ?? [],
                unavailable = hasFindings && known?.Analyses is not { Count: > 0 }
                    ? new[] { "Fake result has no authored source identity." } : Array.Empty<string>(),
            });
        }));

    private sealed record FakeWord(string Word, string Outcome, string? Signature = null,
        IReadOnlyList<JsonElement>? Analyses = null, int? Attempts = null, double ElapsedMs = 3,
        int? RecoversAtTimeoutMs = null, long? ParserWork = null,
        int? RecoveredAttempts = null, long? RecoveredParserWork = null,
        string? RecoveredOutcome = null, long? RecoversAtWorkCap = null);

    private sealed record Behaviour
    {
        public string Mode { get; init; } = "succeed";
        public int ExitCode { get; init; }
        public bool KillOnExit { get; init; }
        public int DelayMilliseconds { get; init; }
        // Facts only: a pause before the first heartbeat, standing in for a loaded host's slow process start.
        public int StartupDelayMilliseconds { get; init; }
        public bool StreamProgress { get; init; }
        public string? RetryStandardError { get; init; }
        public string? FirstPassStandardError { get; init; }
        public string? HeartbeatPath { get; init; }
        public bool IgnoreTermination { get; init; }
        public string? StartedPath { get; init; }
        public string? StartOrderPath { get; init; }
        public string? StartOrderAfterPath { get; init; }
        public string? HoldUntilPath { get; init; }
        // A streamed batch stays on word i until a file named this path plus ".i" exists.
        public string? HoldEachWordUntil { get; init; }

        /// <summary>Holds the process, every row written, until this file exists.</summary>
        public string? HoldAfterLastWordUntil { get; init; }
        public int? FailAfterWords { get; init; }
        public string? BatchWordsLogPath { get; init; }
        public string? ProcessIdPath { get; init; }
        public string? StandardError { get; init; }
        public string SemanticDigest { get; init; } = "sha256:" + new string('b', 64);
        public string SourceSha256 { get; init; } = "sha256:" + new string('c', 64);
        public string ModelFingerprint { get; init; } = "fp-1";
        public IReadOnlyList<FakeWord> Words { get; init; } = [new FakeWord("motifa", "complete")];
        public IReadOnlyDictionary<string, string>? ScreenAnswers { get; init; }

        /// <summary>The marked query's answer by word, <c>maybe</c> for a word not named; null leaves it out of the rows.</summary>
        public IReadOnlyDictionary<string, string>? ScreenAffected { get; init; }
        public string? ScreenBuild { get; init; }
        public string? TraceSignature { get; init; }
        public string? TraceJson { get; init; }
        public string? RuleCostsJson { get; init; }
        public IReadOnlyList<JsonElement>? TraceAnalyses { get; init; }
        public bool TraceCapped { get; init; }
        public bool TraceTimedOut { get; init; }
        public int HoldTimeoutMs { get; init; } = 60_000;
        public string? GrammarHealthReportJson { get; init; }
        // serve only: a log of one pid per start, a log of one word per request, and failure modes.
        public string? ServeStartLog { get; init; }
        public string? ServeRequestLog { get; init; }
        public string? ServeParseLog { get; init; }
        public string? ServeFatalCode { get; init; }
        public bool ServeCrashOnLoad { get; init; }
        public int ServeLoadDelayMs { get; init; }
        public int ServeLoadHangCount { get; init; }
        public string? ServeLoadStderr { get; init; }
        public int ServeRequestDelayMs { get; init; }
        public int ServeProtocol { get; init; } = 4;
        public string? ServeArgvLog { get; init; }
        public int ServeExitCode { get; init; }
        public long? ServeParserWork { get; init; }
        public string? ServeStatus { get; init; }
        public int ServeAllocateBytes { get; init; }
        // serve generate: the reply body, or one per root entry guid; an object with "error" answers with it.
        public JsonElement? ServeGenerate { get; init; }
        public Dictionary<string, JsonElement>? ServeGenerateByRoot { get; init; }
        public string? ServeGenerateLog { get; init; }
        // serve effects: the recorded reply, whose id is replaced by the request's.
        public JsonElement? ServeEffects { get; init; }
        public string? ServeEffectsLog { get; init; }

        internal static Behaviour Read(string? directory, string? subcommand = null, bool probe = false)
        {
            if (directory is null) return new Behaviour();
            var besideGrammar = Path.Combine(directory, BehaviourFileName);
            // A copy of the fake can carry its own behaviour, for a candidate exported where no test can reach.
            var path = Environment.GetEnvironmentVariable("FAKE_PANGLOSS_BEHAVIOUR_PATH")
                ?? (File.Exists(besideGrammar) ? besideGrammar : Path.Combine(AppContext.BaseDirectory, BehaviourFileName));
            if (!File.Exists(path)) return new Behaviour();
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (!probe)
                foreach (var property in root.EnumerateObject())
                    if (property.Name is not ("subcommands" or "phases")) values[property.Name] = property.Value;
            if (subcommand is not null && root.TryGetProperty("subcommands", out var bySubcommand) &&
                bySubcommand.ValueKind == JsonValueKind.Object &&
                bySubcommand.EnumerateObject().FirstOrDefault(property =>
                    string.Equals(property.Name, subcommand, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.Object } selected)
            {
                foreach (var property in selected.Value.EnumerateObject()) values[property.Name] = property.Value;
            }
            if (subcommand is not null && root.TryGetProperty("phases", out var byPhase) &&
                byPhase.ValueKind == JsonValueKind.Object &&
                byPhase.EnumerateObject().FirstOrDefault(property =>
                    string.Equals(property.Name, subcommand, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.Array } sequence)
            {
                if (sequence.Value.GetArrayLength() == 0)
                    throw new InvalidDataException($"Fake parser phase sequence for '{subcommand}' is empty.");
                var countPath = Path.Combine(AppContext.BaseDirectory, $"_{subcommand}-phase-count");
                var index = int.TryParse(File.Exists(countPath) ? File.ReadAllText(countPath) : null,
                    NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : 0;
                File.WriteAllText(countPath, (index + 1).ToString(CultureInfo.InvariantCulture));
                var phase = sequence.Value[Math.Min(index, sequence.Value.GetArrayLength() - 1)];
                if (phase.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException($"Fake parser phase for '{subcommand}' must be an object.");
                foreach (var property in phase.EnumerateObject()) values[property.Name] = property.Value;
            }
            var behaviour = JsonSerializer.Deserialize<Behaviour>(JsonSerializer.Serialize(values),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new Behaviour();
            _killAfterCommand |= behaviour.KillOnExit;
            if (behaviour.Mode == "killed")
            {
                System.Diagnostics.Process.GetCurrentProcess().Kill();
                throw new InvalidOperationException("The fake parser could not kill itself.");
            }
            return behaviour;
        }
    }
}
