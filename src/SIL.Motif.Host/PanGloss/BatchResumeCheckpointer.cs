using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Host.PanGloss;

/// <summary>
/// Periodically checkpoints newly finished rows from a live <c>pangloss batch</c> run into
/// <see cref="ParseResumeStore"/> so a hard Worker crash keeps completed words without rewriting the whole
/// resume file on every word.
/// </summary>
internal sealed class BatchResumeCheckpointer
{
    internal const int DefaultMinNewRows = 1000;
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DefaultCheckEvery = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _clock;
    private readonly string _folder;
    private readonly string _key;
    private readonly string _tsvPath;
    private readonly string _analysesPath;
    private readonly IReadOnlyList<string> _words;
    private readonly string? _executableVersion;
    private readonly string? _executablePath;
    private readonly int _minNewRows;
    private readonly TimeSpan _interval;

    private readonly Dictionary<int, (string Word, WordOutcome Outcome, int ElapsedMs, long? ParserWork)> _pendingTsv = new();
    private readonly Dictionary<int, string> _pendingAnalyses = new();
    private readonly List<KeptParse> _ready = [];
    private readonly byte[] _readBuffer = new byte[16 * 1024];
    private BatchTsvParser.HeaderAwareParser _tsvParser = new();

    private long _tsvOffset;
    private long _analysesOffset;
    private long _lastFlush;
    private bool _initialized;
    private bool _aborted;

    /// <summary>Whether this checkpointer has written at least one chunk to the resume store.</summary>
    internal bool HasFlushed => _initialized;

    internal BatchResumeCheckpointer(
        TimeProvider clock,
        string folder,
        string key,
        string runDirectory,
        IReadOnlyList<string> words,
        string? executableVersion = null,
        string? executablePath = null,
        int minNewRows = DefaultMinNewRows,
        TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _folder = folder;
        _key = key;
        _tsvPath = Path.Combine(runDirectory, "out.tsv");
        _analysesPath = Path.Combine(runDirectory, "analyses.jsonl");
        _words = words;
        _executableVersion = executableVersion;
        _executablePath = executablePath;
        _minNewRows = Math.Max(1, minNewRows);
        _interval = interval ?? DefaultInterval;
        _lastFlush = clock.GetTimestamp();
    }

    /// <summary>Reads newly terminated output lines and flushes a checkpoint when thresholds are met.</summary>
    internal bool Check()
    {
        if (_aborted) return false;
        DrainTsv();
        if (_aborted) return false;
        DrainAnalyses();
        if (_aborted) return false;

        var now = _clock.GetTimestamp();
        if (_ready.Count == 0) return true;
        if (_ready.Count < _minNewRows && _clock.GetElapsedTime(_lastFlush, now) < _interval)
            return true;

        if (ParseResumeStore.AppendCheckpoint(
            _folder, _key, _ready, ref _initialized, _executableVersion, _executablePath))
        {
            _ready.Clear();
            _lastFlush = now;
        }
        return true;
    }

    private void DrainTsv()
    {
        foreach (var raw in ReadNewTerminatedLines(_tsvPath, ref _tsvOffset))
        {
            var line = raw.TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            var columns = line.Split('\t');
            if (columns.Length >= 5 &&
                double.TryParse(columns[2], NumberStyles.Float, CultureInfo.InvariantCulture, out _) &&
                string.Equals(columns[3], "NOTPARSED", StringComparison.Ordinal))
            {
                Abort();
                return;
            }
            try
            {
                if (_tsvParser.ParseLine(line) is { } row)
                {
                    if (row.Index < 0 || row.Index >= _words.Count ||
                        !string.Equals(row.Word, _words[row.Index], StringComparison.Ordinal))
                        continue;
                    if (_pendingAnalyses.Remove(row.Index, out var rawAnalysis))
                        TryPair(row.Index, row.Word, row.Outcome, row.ElapsedMs, row.ParserWork, rawAnalysis);
                    else
                        _pendingTsv[row.Index] = (row.Word, row.Outcome, row.ElapsedMs, row.ParserWork);
                }
            }
            catch (InvalidOperationException) { }
        }
    }

    private void DrainAnalyses()
    {
        foreach (var raw in ReadNewTerminatedLines(_analysesPath, ref _analysesOffset))
        {
            var trimmed = raw.TrimStart('\uFEFF');
            if (trimmed.Length == 0) continue;
            if (BatchNotParsed.TryReadNotParsedLine(trimmed, out _))
            {
                Abort();
                return;
            }
            int index;
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                index = root.GetProperty("index").GetInt32();
                if (index < 0 || index >= _words.Count) continue;
                if (_pendingTsv.Remove(index, out var tsv))
                    TryPair(index, tsv.Word, tsv.Outcome, tsv.ElapsedMs, tsv.ParserWork, root);
                else
                    _pendingAnalyses[index] = trimmed;
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException
                or InvalidOperationException or FormatException)
            {
            }
        }
    }

    private void TryPair(int index, string word, WordOutcome outcome, int elapsedMs, long? parserWork,
        string rawAnalysis)
    {
        try
        {
            using var document = JsonDocument.Parse(rawAnalysis);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return;
            TryPair(index, word, outcome, elapsedMs, parserWork, document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException
            or InvalidOperationException or FormatException)
        {
        }
    }

    private void TryPair(int index, string word, WordOutcome outcome, int elapsedMs, long? parserWork,
        JsonElement root)
    {
        if (index < 0 || index >= _words.Count ||
            !string.Equals(word, _words[index], StringComparison.Ordinal))
            return;
        if (!string.Equals(root.GetProperty("word").GetString(), word, StringComparison.Ordinal))
            return;
        _ready.Add(new KeptParse(word, ParseResumeStore.StoppedBy(outcome, root), elapsedMs, root.Clone(),
            parserWork));
    }

    private void Abort()
    {
        _aborted = true;
        _pendingTsv.Clear();
        _pendingAnalyses.Clear();
        _ready.Clear();
        ParseResumeStore.Remove(_folder, _key);
    }

    // Only advance the offset past complete newline-terminated lines so half-written lines stay buffered.
    private List<string> ReadNewTerminatedLines(string path, ref long offset)
    {
        var lines = new List<string>();
        if (!File.Exists(path)) return lines;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < offset)
            {
                offset = 0;
                if (ReferenceEquals(path, _tsvPath)) _tsvParser = new();
            }
            if (stream.Length == offset) return lines;
            stream.Position = offset;
            using var buffer = new MemoryStream();
            long consumed = 0;
            long pending = 0;
            int read;
            while ((read = stream.Read(_readBuffer, 0, _readBuffer.Length)) > 0)
            {
                var start = 0;
                while (start < read)
                {
                    var slice = _readBuffer.AsSpan(start, read - start);
                    var newline = slice.IndexOf((byte)'\n');
                    if (newline < 0)
                    {
                        buffer.Write(slice);
                        pending += slice.Length;
                        break;
                    }
                    buffer.Write(slice[..newline]);
                    var len = (int)buffer.Length;
                    if (len > 0 && buffer.GetBuffer()[len - 1] == (byte)'\r') len--;
                    if (len > 0) lines.Add(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, len));
                    buffer.SetLength(0);
                    consumed += pending + newline + 1;
                    pending = 0;
                    start += newline + 1;
                }
            }
            offset += consumed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        return lines;
    }
}
