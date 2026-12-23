using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using SIL.LCModel;
using SIL.Machine.Corpora;
using SIL.Motif.Host;
using SIL.Motif.Host.Sources;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;
using SIL.Scripture;
using SIL.WritingSystems;

namespace SIL.Motif.Worker.Sources;

/// <summary>
/// Digests what a Source index is built from, without loading the project. The saved project is hashed whole except
/// the objects the index never reads, so anything unforeseen counts as a change.
/// </summary>
/// <remarks>
/// Left out are lexicon, morphology, phonology and feature objects, parts of speech, semantic domains, and every
/// <c>DateModified</c>: index rows hold only the ids of the grammar objects a bundle names, and removing one of those
/// rewrites the bundle that named it. An edit made outside LibLCM, such as a Send/Receive merge, may not, so the digest
/// also takes every id a bundle names and no left-out object holds. A null digest means "do not know", and the caller
/// rebuilds.
/// </remarks>
internal static class SourceIndexInputs
{
    private const int TailBytes = 64;
    private static readonly byte[][] UnreadClassPrefixes = ["Lex"u8.ToArray(), "Mo"u8.ToArray(), "Ph"u8.ToArray(), "Fs"u8.ToArray()];
    private static readonly byte[][] UnreadClasses = ["PartOfSpeech"u8.ToArray(), "CmSemanticDomain"u8.ToArray()];

    /// <summary>The saved project, its writing systems and the code that reads them.</summary>
    public static string? Project(string fwDataPath, string? sidecarDigest)
    {
        if (sidecarDigest is null) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Another build of any reader may make other rows from the same file.
        foreach (var type in new[]
        {
            typeof(SourceIndexInputs), typeof(SourceIndexRepository), typeof(SourceList), typeof(ScriptureApprovalFields),
            typeof(LcmCache), typeof(WritingSystemDefinition), typeof(ParatextTextCorpus), typeof(ScrVers),
        })
            Append(hash, type.Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        Append(hash, sidecarDigest);
        using var stream = new FileStream(fwDataPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            1, FileOptions.SequentialScan);
        return TryAppendProject(hash, stream) ? Convert.ToHexStringLower(hash.GetHashAndReset()) : null;
    }

    /// <summary>One Source's inputs: the project's and, for a Source with a folder, the folder's content.</summary>
    public static string? Source(string? projectDigest, string? folder, CancellationToken cancellationToken = default)
    {
        if (projectDigest is null) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, projectDigest);
        if (folder is null) return Convert.ToHexStringLower(hash.GetHashAndReset());
        try
        {
            folder = MachineScope.FullPath(folder);
            Append(hash, folder);
            if (!Directory.Exists(folder)) Append(hash, "missing");
            else
                foreach (var path in Directory.EnumerateFiles(folder).OrderBy(Path.GetFileName, StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    Append(hash, Path.GetFileName(path));
                    Append(hash, Convert.ToHexStringLower(SHA256.HashData(file)));
                }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void Append(IncrementalHash hash, string value)
    {
        hash.AppendData(Encoding.UTF8.GetBytes(value));
        hash.AppendData([0]);
    }

    // LibLCM escapes '<', so "<rt " is only ever a tag; a comment or CDATA could break that.
    private static bool TryAppendProject(IncrementalHash hash, Stream stream)
    {
        var buffer = new byte[1 << 20];
        int start = 0, length = 0, objects = 0;
        // A list, not a set: a large lexicon holds far more objects than the bundles name.
        List<Guid> unread = [];
        HashSet<Guid> named = [];
        bool Fill()
        {
            if (start > 0)
            {
                Buffer.BlockCopy(buffer, start, buffer, 0, length - start);
                length -= start;
                start = 0;
            }
            if (length == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
            var read = stream.Read(buffer, length, buffer.Length - length);
            length += read;
            return read > 0;
        }
        while (true)
        {
            var open = buffer.AsSpan(start, length - start).IndexOf("<rt "u8);
            if (open < 0)
            {
                // Keeps a tail long enough to hold a tag cut in two, and the closing tag of the file.
                var safe = Math.Max(0, length - start - TailBytes);
                if (!Plain(buffer.AsSpan(start, length - start))) return false;
                hash.AppendData(buffer, start, safe);
                start += safe;
                if (Fill()) continue;
                var tail = buffer.AsSpan(start, length - start);
                hash.AppendData(tail);
                foreach (var id in unread) named.Remove(id);
                foreach (var missing in named.Order()) hash.AppendData(missing.ToByteArray());
                return Plain(tail) && objects > 0 && tail.TrimEnd("\r\n \t"u8).EndsWith("</languageproject>"u8);
            }
            var gap = buffer.AsSpan(start, open);
            if (!Plain(gap)) return false;
            // The line breaks between objects would otherwise count the objects left out.
            if (gap.IndexOfAnyExcept("\r\n \t"u8) >= 0) hash.AppendData(gap);
            start += open;
            int end;
            while (true)
            {
                var rest = buffer.AsSpan(start, length - start);
                var tag = rest.IndexOf((byte)'>');
                if (tag > 0 && rest[tag - 1] == (byte)'/') { end = tag + 1; break; }
                var close = tag < 0 ? -1 : rest.IndexOf("</rt>"u8);
                if (close >= 0) { end = close + "</rt>".Length; break; }
                if (!Fill()) return false;
            }
            var element = buffer.AsSpan(start, end);
            if (!Plain(element) || element[4..].IndexOf("<rt "u8) >= 0 || ClassOf(element) is not { Length: > 0 } name)
                return false;
            objects++;
            var className = element.Slice(name.Start, name.Length);
            if (Unread(className))
            {
                if (!TryReadGuid(element[..(element.IndexOf((byte)'>') + 1)], " guid=\""u8, out var id)) return false;
                unread.Add(id);
            }
            else
            {
                if (className.SequenceEqual("WfiMorphBundle"u8) && !TryAddReferences(element, named)) return false;
                AppendWithoutDates(hash, element);
            }
            start += end;
        }
    }

    private static bool Plain(ReadOnlySpan<byte> bytes) => bytes.IndexOf("<!"u8) < 0;

    private static (int Start, int Length)? ClassOf(ReadOnlySpan<byte> element)
    {
        var tag = element[..(element.IndexOf((byte)'>') + 1)];
        var at = tag.IndexOf(" class=\""u8);
        if (at < 0) return null;
        var from = at + " class=\"".Length;
        var length = tag[from..].IndexOf((byte)'"');
        return length < 0 ? null : (from, length);
    }

    private static bool TryReadGuid(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> attribute, out Guid id)
    {
        id = default;
        var at = bytes.IndexOf(attribute);
        return at >= 0 && Utf8Parser.TryParse(bytes[(at + attribute.Length)..], out id, out _, 'D');
    }

    private static bool TryAddReferences(ReadOnlySpan<byte> element, HashSet<Guid> named)
    {
        while (element.IndexOf("<objsur "u8) is var at and >= 0)
        {
            element = element[at..];
            var end = element.IndexOf((byte)'>');
            if (end < 0 || !TryReadGuid(element[..end], " guid=\""u8, out var id)) return false;
            named.Add(id);
            element = element[end..];
        }
        return true;
    }

    private static bool Unread(ReadOnlySpan<byte> name)
    {
        foreach (var prefix in UnreadClassPrefixes)
            if (name.StartsWith(prefix)) return true;
        foreach (var unread in UnreadClasses)
            if (name.SequenceEqual(unread)) return true;
        return false;
    }

    private static void AppendWithoutDates(IncrementalHash hash, ReadOnlySpan<byte> element)
    {
        while (element.IndexOf("<DateModified "u8) is var at and >= 0)
        {
            var length = element[at..].IndexOf((byte)'>');
            if (length < 0) break;
            hash.AppendData(element[..at]);
            element = element[(at + length + 1)..];
        }
        hash.AppendData(element);
    }
}
