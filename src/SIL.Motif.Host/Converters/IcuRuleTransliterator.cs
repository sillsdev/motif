using System.Runtime.InteropServices;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Host.Converters;

/// <summary>The converter rules do not compile; names ICU's own line and offset.</summary>
public sealed class ConverterRulesException : Exception
{
    /// <summary>Names the position ICU stopped at.</summary>
    public ConverterRulesException(string message, int line, int offset)
        : base(message)
    {
        Line = line;
        Offset = offset;
    }

    /// <summary>ICU's line number of the error in the rules text, as ICU counts it (1 is the first line).</summary>
    public int Line { get; }

    /// <summary>ICU's character offset of the error within that line.</summary>
    public int Offset { get; }
}

/// <summary>
/// An ICU transliterator compiled from rule text with <c>utrans_openU</c>, which icu.net 4.0 does not wrap. It is the
/// FieldWorks EncConverters "ICU Transliterator" with custom rules. One instance is not thread safe.
/// </summary>
internal sealed unsafe class IcuRuleTransliterator : IDisposable
{
    private const int BufferOverflow = 15;
    private const int ForwardDirection = 0;

    private static readonly object LoadGate = new();
    private static OpenFunction? _open;
    private static TransFunction? _trans;
    private static CloseFunction? _close;

    private IntPtr _handle;

    private IcuRuleTransliterator(IntPtr handle) => _handle = handle;

    [StructLayout(LayoutKind.Sequential)]
    private struct ParseError
    {
        public int Line;
        public int Offset;
        public fixed ushort PreContext[16];
        public fixed ushort PostContext[16];
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr OpenFunction(char* id, int idLength, int direction, char* rules, int rulesLength,
        ParseError* parseError, int* status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void TransFunction(IntPtr transliterator, char* text, int* textLength, int textCapacity, int start,
        int* limit, int* status);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void CloseFunction(IntPtr transliterator);

    /// <summary>Compiles <paramref name="rules"/> forward.</summary>
    /// <exception cref="ConverterRulesException">The rules do not compile.</exception>
    public static IcuRuleTransliterator Open(string rules)
    {
        Bind();
        var parse = new ParseError();
        var status = 0;
        const string id = "Motif-Rules";
        IntPtr handle;
        fixed (char* idChars = id)
        fixed (char* ruleChars = rules)
            handle = _open!(idChars, id.Length, ForwardDirection, ruleChars, rules.Length, &parse, &status);
        if (status > 0 || handle == IntPtr.Zero)
        {
            var pre = Context(parse.PreContext);
            var post = Context(parse.PostContext);
            // ICU leaves the position at -1 for an error that is not a syntax error, such as an unknown transform id.
            var where = parse.Line > 0 || parse.Offset > 0
                ? $"at line {parse.Line}, offset {parse.Offset}, near ...{pre}<here>{post}..."
                : "(no position: not a syntax error, such as an unknown transform id)";
            throw new ConverterRulesException(
                $"ICU refused the converter rules {where} (ICU error {StatusName(status)}).", parse.Line, parse.Offset);
        }
        return new IcuRuleTransliterator(handle);
    }

    /// <summary>Runs the rules over <paramref name="text"/>.</summary>
    public string Transliterate(string text)
    {
        var capacity = Math.Max(64, text.Length * 4 + 16);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = new char[capacity];
            text.CopyTo(0, buffer, 0, text.Length);
            var length = text.Length;
            var limit = text.Length;
            var status = 0;
            fixed (char* chars = buffer)
                _trans!(_handle, chars, &length, capacity, 0, &limit, &status);
            if (status == BufferOverflow) { capacity = Math.Max(capacity * 2, length + 16); continue; }
            if (status > 0) throw new InvalidOperationException($"ICU transliteration failed with error {status}.");
            return new string(buffer, 0, length);
        }
        throw new InvalidOperationException("ICU transliteration output did not fit its buffer.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        _close!(_handle);
        _handle = IntPtr.Zero;
    }

    private static string StatusName(int status) => status switch
    {
        1 => "U_ILLEGAL_ARGUMENT_ERROR",
        2 => "U_MISSING_RESOURCE_ERROR",
        3 => "U_INVALID_FORMAT_ERROR",
        7 => "U_MEMORY_ALLOCATION_ERROR",
        15 => "U_BUFFER_OVERFLOW_ERROR",
        0x10000 => "U_PARSE_ERROR_START",
        0x10002 => "U_MALFORMED_SET",
        _ when status >= 0x10000 && status < 0x10100 => $"U_PARSE_ERROR (code {status})",
        _ => $"code {status}",
    };

    private static string Context(ushort* context)
    {
        var chars = new char[16];
        var count = 0;
        while (count < 16 && context[count] != 0) { chars[count] = (char)context[count]; count++; }
        return new string(chars, 0, count);
    }

    private static void Bind()
    {
        lock (LoadGate)
        {
            if (_open is not null) return;
            FwDataProjectLoader.Init();
            var library = FwDataProjectLoader.IcuI18nHandle();
            // ICU exports are suffixed with the major version of the bundled library, which the loader names once.
            _open = Export<OpenFunction>(library, "utrans_openU_" + FwDataProjectLoader.IcuMajorVersion);
            _trans = Export<TransFunction>(library, "utrans_transUChars_" + FwDataProjectLoader.IcuMajorVersion);
            _close = Export<CloseFunction>(library, "utrans_close_" + FwDataProjectLoader.IcuMajorVersion);
        }
    }

    private static T Export<T>(IntPtr library, string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
}
