using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using SIL.LCModel;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.LiveHost.Issues;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.LiveHost.Baselines;

/// <summary>Hashes the generated model-coverage projection of an already-loaded live model.</summary>
public static class BaselineSemanticDigest
{
    /// <summary>The shape version shared with the generated semantic snapshot projection.</summary>
    public const string ProjectionVersion = SnapshotFields.ProjectionVersion;

    private sealed record SnapshotInvoker(Type TargetType, Func<LcmCache, ICmObject, ObjectSnapshot> Invoke);

    private static readonly SnapshotInvoker[] SnapshotInvokers = BuildSnapshotInvokers();
    private static readonly ConcurrentDictionary<Type, SnapshotInvoker[]> InvokersByType = new();

    private static SnapshotInvoker[] BuildSnapshotInvokers()
    {
        var cacheParam = Expression.Parameter(typeof(LcmCache), "cache");
        var objectParam = Expression.Parameter(typeof(ICmObject), "value");
        return typeof(LexEntrySnapshotter).Assembly
            .GetTypes()
            .Where(type => type.IsClass && type.IsAbstract && type.IsSealed &&
                type.Namespace == typeof(LexEntrySnapshotter).Namespace)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(method => method.Name == "Snapshot" && method.ReturnType == typeof(ObjectSnapshot))
            .Select(method => (Method: method, Parameters: method.GetParameters()))
            .Where(item => item.Parameters.Length == 2 && item.Parameters[0].ParameterType == typeof(LcmCache))
            .OrderBy(item => item.Method.DeclaringType!.FullName, StringComparer.Ordinal)
            .Select(item =>
            {
                var targetType = item.Parameters[1].ParameterType;
                var call = Expression.Call(item.Method, cacheParam, Expression.Convert(objectParam, targetType));
                var compiled = Expression.Lambda<Func<LcmCache, ICmObject, ObjectSnapshot>>(call, cacheParam, objectParam).Compile();
                return new SnapshotInvoker(targetType, compiled);
            })
            .ToArray();
    }

    private static SnapshotInvoker[] InvokersFor(Type runtimeType) =>
        InvokersByType.GetOrAdd(runtimeType, static type =>
        {
            List<SnapshotInvoker>? matched = null;
            foreach (var invoker in SnapshotInvokers)
            {
                if (!invoker.TargetType.IsAssignableFrom(type)) continue;
                (matched ??= []).Add(invoker);
            }
            return matched is null ? [] : matched.ToArray();
        });

    /// <summary>Computes canonical SHA-256 over all populated fields exposed by generated snapshotters.</summary>
    public static string Compute(LcmCache cache, CancellationToken cancellationToken = default) =>
        Compute(cache, cancellationToken, null);

    internal static string Compute(
        LcmCache cache,
        CancellationToken cancellationToken,
        Action<ObjectSnapshot>? objectProjected)
    {
        if (cache is null) throw new ArgumentNullException(nameof(cache));
        cancellationToken.ThrowIfCancellationRequested();

        using var sha = SHA256.Create();
        using var pass = SnapshotPass.Begin(cache);
        using (var crypto = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write))
        {
            crypto.WriteByte((byte)'{');
            var issueNumberField = MotifIssueSchema.TryResolveNumberField(cache);
            var notebookRecTypes = cache.LangProject.ResearchNotebookOA?.RecTypesOA;
            var emptyIssueRecTypesList = notebookRecTypes is not null &&
                notebookRecTypes.Abbreviation.StringCount == 0 &&
                notebookRecTypes.PossibilitiesOS.All(item => item.Guid == MotifIssueSchema.RecordTypeGuid);
            var guideLists = GdrSectionSupport.AllGuideLists(cache).Select(list => list.Guid).ToHashSet();
            var issueRecords = issueNumberField is null
                ? null
                : new Dictionary<ICmObject, bool>(ReferenceEqualityComparer.Instance);
            var guideProse = guideLists.Count == 0
                ? null
                : new Dictionary<ICmObject, bool>(ReferenceEqualityComparer.Instance);

            var projected = new List<(CanonicalId Id, ICmObject Value, SnapshotInvoker[] Invokers)>();
            foreach (var value in cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var invokers = InvokersFor(value.GetType());
                if (invokers.Length == 0) continue;
                if (IsIssueData(cache, value, issueNumberField, notebookRecTypes, emptyIssueRecTypesList, issueRecords)) continue;
                if (guideProse is not null && IsGuideProse(value, guideLists, guideProse)) continue;
                projected.Add((CanonicalId.FromGuid(value.Guid), value, invokers));
            }
            projected.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Id.Value, right.Id.Value));

            var buffer = new ArrayBufferWriter<byte>(512);
            using var writer = new Utf8JsonWriter(buffer);
            for (var index = 0; index < projected.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (canonicalId, value, invokers) = projected[index];
                var snapshot = ProjectObject(cache, canonicalId, value, invokers, cancellationToken);
                objectProjected?.Invoke(snapshot);
                cancellationToken.ThrowIfCancellationRequested();
                if (index > 0) crypto.WriteByte((byte)',');
                buffer.Clear();
                writer.Reset(buffer);
                WriteSingleSnapshotJson(writer, snapshot);
                writer.Flush();
                var fragment = CanonicalJson.CanonicalizeToUtf8(Encoding.UTF8.GetString(buffer.WrittenSpan));
                crypto.Write(fragment, 1, fragment.Length - 2);
            }
            crypto.WriteByte((byte)'}');
        }

        var modelDigest = FormatDigest(sha.Hash!);
        var judgmentSnapshot = HumanJudgmentReader.Read(cache);
        if (judgmentSnapshot.Judgments.Count == 0 && judgmentSnapshot.Unavailable.Count == 0)
            return modelDigest;

        var judgmentDigest = JudgmentLineageResolver.Resolve(judgmentSnapshot).Digest;
        var combined = Encoding.UTF8.GetBytes("motif-baseline-semantic-v2\0" + modelDigest + "\0" + judgmentDigest);
        return FormatDigest(SHA256.HashData(combined));
    }

    private static void WriteSingleSnapshotJson(Utf8JsonWriter writer, ObjectSnapshot snapshot)
    {
        writer.WriteStartObject();
        writer.WritePropertyName(snapshot.CanonicalId.Value);
        writer.WriteStartObject();
        foreach (var field in snapshot.AlternativesFields)
        {
            writer.WriteStartObject(field.Key);
            foreach (var alternative in field.Value)
                writer.WriteString(alternative.Key, alternative.Value);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    // Issues live in the Notebook but are work tracking, so they must not move stored Trials and Assessments.
    private static bool IsIssueData(LcmCache cache, ICmObject value, int? numberField,
        ICmPossibilityList? notebookRecTypes, bool emptyIssueRecTypesList, Dictionary<ICmObject, bool>? issueRecords)
    {
        if (value.Guid == MotifIssueSchema.RecordTypeGuid) return true;
        if (emptyIssueRecTypesList && ReferenceEquals(value, notebookRecTypes)) return true;
        if (issueRecords is null) return false;
        for (var current = value; current is not null; current = current.Owner)
        {
            if (current is not IRnGenericRec record) continue;
            if (!issueRecords.TryGetValue(record, out var isIssue))
            {
                isIssue = MotifIssueSchema.IsIssueRecord(cache, record, numberField);
                issueRecords[record] = isIssue;
            }
            if (isIssue) return true;
        }
        return false;
    }

    // Guide prose does not affect parsing; Ambiguity Patterns stay hashed so waivers invalidate on edits.
    private static bool IsGuideProse(ICmObject value, HashSet<Guid> guideLists, Dictionary<ICmObject, bool> memo)
    {
        if (memo.TryGetValue(value, out var cached)) return cached;
        if (value is ICmPossibility possibility && GdrSectionSupport.IsGuideData(possibility))
            return memo[value] = false;
        if (value is ICmPossibilityList list && guideLists.Contains(list.Guid))
            return memo[value] = true;
        var owner = value.Owner;
        return memo[value] = owner is not null && IsGuideProse(owner, guideLists, memo);
    }

    private static ObjectSnapshot ProjectObject(
        LcmCache cache,
        CanonicalId canonicalId,
        ICmObject value,
        SnapshotInvoker[] invokers,
        CancellationToken cancellationToken)
    {
        if (invokers.Length == 1)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var single = invokers[0].Invoke(cache, value);
            if (single.CanonicalId != canonicalId)
                throw new InvalidOperationException("A generated snapshotter changed the object's canonical identity.");
            if (!single.AlternativesFields.ContainsKey(SnapshotFields.LexEntryBibliography))
                return single;
            var filtered = new Dictionary<string, IReadOnlyDictionary<string, string>>(
                single.AlternativesFields.Count - 1, StringComparer.Ordinal);
            foreach (var field in single.AlternativesFields)
                if (field.Key != SnapshotFields.LexEntryBibliography)
                    filtered.Add(field.Key, field.Value);
            return new ObjectSnapshot(canonicalId, filtered);
        }

        var fields = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var invoker in invokers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var part = invoker.Invoke(cache, value);
            if (part.CanonicalId != canonicalId)
                throw new InvalidOperationException("A generated snapshotter changed the object's canonical identity.");

            foreach (var field in part.AlternativesFields)
            {
                if (field.Key == SnapshotFields.LexEntryBibliography) continue;
                if (fields.ContainsKey(field.Key))
                    throw new InvalidOperationException($"Semantic field '{field.Key}' was projected more than once.");
                fields.Add(field.Key, field.Value);
            }
        }

        return new ObjectSnapshot(canonicalId, fields);
    }

    internal static string FormatDigest(byte[] hash)
    {
        var builder = new StringBuilder("sha256:", 71);
        foreach (var value in hash) builder.Append(value.ToString("x2"));
        return builder.ToString();
    }
}
