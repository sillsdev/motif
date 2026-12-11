using System;
using System.Collections.Generic;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Queries;

internal static class BaselineMissingRefusal
{
    internal static Refusal ForProject(string projectPath) =>
        ForProject(projectPath, "A Baseline is required to check or read grammar findings.");

    internal static Refusal ForProject(string projectPath, string reason) => new(
        "baseline.missing",
        FailureReason.NotFound,
        BaselineAdvice.Missing(reason, projectPath) + ", then try again.",
        new Dictionary<string, string>(StringComparer.Ordinal) { ["fwDataPath"] = projectPath });
}
