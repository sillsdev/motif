using System;
using System.Collections.Generic;
using System.Linq;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Query.Subjects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Projection;
using SIL.Motif.Worker.Store;
using SIL.Motif.Host.Parsimony;

namespace SIL.Motif.Commands;

/// <summary>The <c>report</c> verb: computing, storing and rendering one report kind from typed evidence.</summary>
/// <remarks>
/// <para>
/// <see cref="Catalog"/> is the whole registry: adding a kind means registering another
/// <see cref="IReportProducer"/> there, never adding a case here or a new verb (ADR 0020's Reports
/// amendment). The report registry requires no <see cref="SIL.Motif.Host.Parser.PanGlossParser"/>-backed
/// Assessor — every kind registered so far renders from an Assessment's own stored rows, and needs none.
/// </para>
/// <para>
/// <c>report</c> is a Read verb: it opens the project store read-only and stores nothing, so a repeat call changes
/// no byte of either store. The rendering is a function of the stored Assessment, which is retained.
/// </para>
/// </remarks>
public static class ReportCommands
{
    /// <summary>Every registered report kind. Extend by adding an <see cref="IReportProducer"/> here.</summary>
    public static readonly ReportCatalog Catalog = new(new IReportProducer[]
    {
        new CoverageReportProducer(),
        new CorrectnessReportProducer(),
        new ParsimonyReportProducer(),
    });

    /// <summary>Every report kind that may be asked for, as <c>report --list-kinds</c> prints it.</summary>
    public static CommandOutcome<ReportKindListResponse> ListKinds(ListReportKindsRequest request) =>
        CommandOutcome<ReportKindListResponse>.Success(new ReportKindListResponse(
            Catalog.All.Select(producer => new ReportKindResponse(producer.Kind, producer.Description)).ToArray()));

    /// <summary>
    /// Computes one report kind from its declared input family and returns the rendering; nothing is stored. Refuses, naming
    /// the reason, when the kind is unregistered (pinned by `AskingForAKindOutsideTheRegistry_Refuses`) or
    /// the Assessment was not collected in a way the kind can report from (pinned by
    /// `ACorrectnessReportOverACoverageAssessment_RefusesNamingTheReason`).
    /// </summary>
    public static CommandOutcome<ReportResponse> Produce(ProduceReportRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ReadWhole.Within(ProduceStored(request), request.Out, request.Force, request.FwDataPath, actor, all => all.Text.Split('\n').Length,
            (all, receipt) => all with { Text = "", SelectionWords = [], Out = receipt },
            RefusalCodes.ReportOverBudget, "report", "Write it to a file with --out <file>.",
            all => OutFileGuard.WriteText(request.Out!, request.Force, all.Text, all.Text.Split('\n').Length, request.FwDataPath, actor));
    }

    private static CommandOutcome<ReportResponse> ProduceStored(ProduceReportRequest request)
    {
        // No store is read when no Assessment is named.
        if (request.AssessmentId is null)
        {
            try
            {
                Catalog.Resolve(request.Kind).Produce(ReportInput.MissingCapability("Assessment"),
                    new ReportQuery(request.Word, request.Text), AssessorCatalog.Empty);
            }
            catch (ReportRefusalException exception)
            {
                return CommandOutcome<ReportResponse>.Refused(new Refusal(
                    "report.refused", FailureReason.Refused, exception.Message,
                    Fact(("assessmentId", request.AssessmentId), ("kind", request.Kind))));
            }
            catch (KeyNotFoundException)
            {
                // An unregistered kind is refused below with the same message every other path gives.
            }
        }
        var absent = CommandOutcome<ReportResponse>.Refused(AbsentRefusal(request));
        return ProjectStoreCommand.ReadExisting(request.FwDataPath, absent, (database, project) =>
        {
            var queryWord = request.Word;
            if (!string.IsNullOrWhiteSpace(queryWord))
            {
                var resolved = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWord(database, project, queryWord);
                if (!resolved.Succeeded) return CommandOutcome<ReportResponse>.Refused(resolved.Refusal!);
                queryWord = resolved.Value;
            }
            IReportProducer producer;
            try
            {
                producer = Catalog.Resolve(request.Kind);
            }
            catch (KeyNotFoundException exception)
            {
                return CommandOutcome<ReportResponse>.Refused(new Refusal(
                    "report.invalid-kind", FailureReason.InvalidArgument, exception.Message,
                    Fact(("kind", request.Kind))));
            }

            AssessmentRecord? record = null;
            if (request.AssessmentId is not null)
            {
                try
                {
                    var repository = new AssessmentRepository(database);
                    if (producer.Kind == CorrectnessReportProducer.KindName && !string.IsNullOrWhiteSpace(queryWord))
                    {
                        var wanted = queryWord.Trim().Normalize(System.Text.NormalizationForm.FormC);
                        record = repository.GetMatchingWords(request.AssessmentId,
                            word => word.Normalize(System.Text.NormalizationForm.FormC) == wanted,
                            AssessmentRepository.WordProjection.CorrectnessOnly);
                    }
                    else
                    {
                        record = repository.Get(request.AssessmentId);
                    }
                }
                catch (KeyNotFoundException exception)
                {
                    return CommandOutcome<ReportResponse>.Refused(new Refusal(
                        "report.assessment-not-found", FailureReason.NotFound, exception.Message,
                        Fact(("assessmentId", request.AssessmentId))));
                }
                catch (ArgumentException exception)
                {
                    return CommandOutcome<ReportResponse>.Refused(new Refusal(
                        "report.assessment-not-found", FailureReason.InvalidArgument, exception.Message,
                        Fact(("assessmentId", request.AssessmentId))));
                }
            }

            RenderedReport rendered;
            try
            {
                rendered = producer.Produce(
                    record is null
                        ? ReportInput.MissingCapability("Assessment")
                        : ReportInput.FromAssessment(record.ToReportable() with
                        {
                            LowercaseOf = ProjectCasing(producer.Kind, project.FullFwDataPath),
                        }),
                    new ReportQuery(queryWord, request.Text), AssessorCatalog.Empty);
            }
            catch (ReportRefusalException exception)
            {
                return CommandOutcome<ReportResponse>.Refused(new Refusal(
                    "report.refused", FailureReason.Refused, exception.Message,
                    Fact(("assessmentId", request.AssessmentId), ("kind", request.Kind))));
            }

            if (record is null)
                throw new InvalidOperationException("A Report producer returned without stored Assessment material.");

            return CommandOutcome<ReportResponse>.Success(
                new ReportResponse(request.AssessmentId, rendered.Kind, rendered.Text)
                {
                    GrammarExportFormat = record.Invocation?.GrammarExportFormat,
                    TotalSearches = rendered.TotalSearches,
                    CompletedSearches = rendered.CompletedSearches,
                    SelectionWords = (rendered.CountedWords ?? record.Words?.Select(word => word.Word))?
                        .Where(word => string.IsNullOrWhiteSpace(queryWord) ||
                            word.Normalize(System.Text.NormalizationForm.FormC) == queryWord.Trim().Normalize(System.Text.NormalizationForm.FormC))
                        .ToArray() ?? Array.Empty<string>(),
                });
        });
    }

    // Without the casing the figure would read low and look sound.
    private static Func<string, string?> ProjectCasing(string kind, string fwDataPath)
    {
        var lowercaseOf = SIL.Motif.Host.Parser.LowercasePass.LowercaseByProject(fwDataPath);
        return word =>
        {
            try
            {
                return lowercaseOf(word);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // LibLCM's later lines tell a person which FieldWorks dialog button to click.
                var explained = exception is SIL.Motif.Host.LcmUtils.ProjectModelOlderException
                    or ProjectWritingSystemsUnavailableException;
                var cause = explained ? exception.Message : exception.Message.Split('\n')[0];
                throw new ReportRefusalException(kind,
                    "This figure needs the project's casing rules for a word that did not parse as written, and the " +
                    $"project could not be opened: {cause.TrimEnd('.', ' ', '\r')}." + exception switch
                    {
                        SIL.Motif.Host.LcmUtils.ProjectModelOlderException => "",
                        ProjectWritingSystemsUnavailableException => " Then run this report again.",
                        _ => " Check that FieldWorks opens this project, then run this report again.",
                    });
            }
        };
    }

    // A missing store holds no Assessment; an unregistered kind is refused first, as it is everywhere else.
    private static Refusal AbsentRefusal(ProduceReportRequest request)
    {
        try
        {
            Catalog.Resolve(request.Kind);
        }
        catch (KeyNotFoundException exception)
        {
            return new Refusal("report.invalid-kind", FailureReason.InvalidArgument, exception.Message,
                Fact(("kind", request.Kind)));
        }
        return new Refusal("report.assessment-not-found", FailureReason.NotFound,
            "The Assessment to report on was not found in this project.",
            Fact(("assessmentId", request.AssessmentId)));
    }

    private static Dictionary<string, string> Fact(params (string Key, string? Value)[] entries)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (value is not null) facts[key] = value;
        }
        return facts;
    }
}
