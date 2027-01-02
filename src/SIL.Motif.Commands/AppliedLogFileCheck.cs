using System.Buffers;
using System.Security;
using System.Text;
using System.Xml;
using SIL.Motif.Model.AppliedLog;

namespace SIL.Motif.Commands;

/// <summary>
/// Checks whether a saved <c>.fwdata</c> file contains a Motif applied-change-log entry
/// (<c>CmResource</c> with matching <c>Version</c> GUID and <c>Motif|</c> <c>Name</c>) without loading LibLCM.
/// </summary>
internal static class AppliedLogFileCheck
{
    private const int ChunkSize = 256 * 1024;
    private const int GuidTextLength = 36;
    private const int MaxResourceWindowBytes = 16 * 1024;
    private static readonly string MotifPrefix = AppliedLogFormat.Prefix + "|";
    private static readonly byte[] RtCloseTag = "</rt>"u8.ToArray();

    private static readonly XmlReaderSettings FragmentXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="fwDataPath"/> holds an applied-log entry for
    /// <paramref name="proposalId"/>, <see langword="false"/> when it was read cleanly and holds none,
    /// or <see langword="null"/> when the file does not exist or cannot be read.
    /// </summary>
    internal static bool? TryContainsProposal(string fwDataPath, Guid proposalId)
    {
        if (string.IsNullOrWhiteSpace(fwDataPath) || proposalId == Guid.Empty) return null;
        try
        {
            if (!File.Exists(fwDataPath)) return null;
            using var stream = new FileStream(fwDataPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024);
            var lowerGuid = Encoding.ASCII.GetBytes(proposalId.ToString("D"));
            var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize + GuidTextLength);
            try
            {
                var carried = 0;
                while (true)
                {
                    var chunkFileStart = stream.Position - carried;
                    var read = stream.Read(buffer, carried, ChunkSize);
                    if (read == 0) return false;
                    var total = carried + read;
                    var savedPosition = stream.Position;
                    var searchFrom = 0;
                    while (TryFindGuid(buffer.AsSpan(0, total), lowerGuid, searchFrom, out var matchOffset))
                    {
                        var absOffset = chunkFileStart + matchOffset;
                        var matched = IsMatchingResourceAt(stream, absOffset, proposalId);
                        stream.Position = savedPosition;
                        if (matched) return true;
                        searchFrom = matchOffset + 1;
                    }

                    carried = Math.Min(total, GuidTextLength - 1);
                    Buffer.BlockCopy(buffer, total - carried, buffer, 0, carried);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return null;
        }
    }

    private static bool TryFindGuid(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> lowerGuid, int startIndex, out int offset)
    {
        var searchPos = Math.Max(startIndex, 0) + 8;
        while (searchPos + 28 <= haystack.Length)
        {
            var rel = haystack[searchPos..].IndexOf((byte)'-');
            if (rel < 0) break;
            var hyphenPos = searchPos + rel;
            var candidate = hyphenPos - 8;
            if (candidate + GuidTextLength > haystack.Length) break;
            if (MatchesGuidAscii(haystack.Slice(candidate, GuidTextLength), lowerGuid))
            {
                offset = candidate;
                return true;
            }

            searchPos = hyphenPos + 1;
        }

        offset = -1;
        return false;
    }

    private static bool MatchesGuidAscii(ReadOnlySpan<byte> candidate, ReadOnlySpan<byte> lowerGuid)
    {
        if (candidate[13] != '-' || candidate[18] != '-' || candidate[23] != '-') return false;
        for (var i = 0; i < GuidTextLength; i++)
        {
            if (i is 8 or 13 or 18 or 23) continue;
            var expected = lowerGuid[i];
            var actual = candidate[i];
            if (actual == expected) continue;
            if (expected is >= (byte)'a' and <= (byte)'f' && actual == expected - 32) continue;
            return false;
        }

        return true;
    }

    private static bool IsMatchingResourceAt(FileStream stream, long absOffset, Guid proposalId)
    {
        var windowStart = Math.Max(0, absOffset - MaxResourceWindowBytes);
        var windowEnd = Math.Min(stream.Length, absOffset + GuidTextLength + MaxResourceWindowBytes);
        var windowLength = (int)(windowEnd - windowStart);
        var window = ArrayPool<byte>.Shared.Rent(windowLength);
        try
        {
            stream.Position = windowStart;
            var filled = 0;
            while (filled < windowLength)
            {
                var read = stream.Read(window, filled, windowLength - filled);
                if (read == 0) break;
                filled += read;
            }

            var span = window.AsSpan(0, filled);
            var localMatch = (int)(absOffset - windowStart);
            if (localMatch < 0 || localMatch + GuidTextLength > filled) return false;

            var rtStart = FindEnclosingRtStart(span, localMatch);
            if (rtStart < 0) return false;
            var rtCloseRel = span[localMatch..].IndexOf(RtCloseTag);
            if (rtCloseRel < 0) return false;
            var rtEnd = localMatch + rtCloseRel + RtCloseTag.Length;
            // Ensure no other </rt> closed the element before our GUID match.
            if (span.Slice(rtStart, localMatch - rtStart).IndexOf(RtCloseTag) >= 0) return false;

            var fragment = Encoding.UTF8.GetString(span[rtStart..rtEnd]);
            return IsMatchingCmResourceXml(fragment, proposalId);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(window);
        }
    }

    private static int FindEnclosingRtStart(ReadOnlySpan<byte> window, int beforeIndex)
    {
        var searchEnd = beforeIndex;
        while (searchEnd >= 4)
        {
            var rel = window[..searchEnd].LastIndexOf("<rt"u8);
            if (rel < 0) return -1;
            if (rel + 3 < window.Length && window[rel + 3] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                return rel;
            searchEnd = rel;
        }

        return -1;
    }

    private static bool IsMatchingCmResourceXml(string fragment, Guid proposalId)
    {
        try
        {
            using var stringReader = new StringReader(fragment);
            using var reader = XmlReader.Create(stringReader, FragmentXmlSettings);
            if (reader.MoveToContent() != XmlNodeType.Element ||
                !string.Equals(reader.Name, "rt", StringComparison.Ordinal) ||
                !string.Equals(reader.GetAttribute("class"), "CmResource", StringComparison.Ordinal))
                return false;

            var hasVersion = false;
            var hasMotifName = false;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1) continue;
                if (!hasVersion && string.Equals(reader.Name, "Version", StringComparison.Ordinal))
                {
                    var val = reader.GetAttribute("val");
                    if (Guid.TryParse(val, out var parsed) && parsed == proposalId)
                        hasVersion = true;
                }
                else if (!hasMotifName && string.Equals(reader.Name, "Name", StringComparison.Ordinal))
                {
                    using var nameReader = reader.ReadSubtree();
                    var text = new StringBuilder();
                    while (nameReader.Read())
                    {
                        if (nameReader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
                            text.Append(nameReader.Value);
                    }

                    if (text.ToString().StartsWith(MotifPrefix, StringComparison.Ordinal))
                        hasMotifName = true;
                }

                if (hasVersion && hasMotifName) return true;
            }

            return hasVersion && hasMotifName;
        }
        catch (XmlException)
        {
            return false;
        }
    }
}
