using SIL.Motif.Commands.Catalog;
using SIL.Motif.Host.Parsimony;

namespace SIL.Motif.Cli;

/// <summary>Maps a verb with its flags and positionals to the catalog command name the surface gate checks.</summary>
internal static class CliCommandNames
{
    /// <summary>
    /// The words of <c>query corpus forms ...</c> and <c>query values ...</c>, the names the usage lines print, reduced to the
    /// <c>query --corpus ... forms ...</c> and <c>query --values ...</c> the dispatch reads; every other invocation is returned as is.
    /// </summary>
    internal static List<string> NormalizeQueryWords(string verb, IReadOnlyDictionary<string, string> flags,
        List<string> positionals)
    {
        if (verb != "query") return positionals;
        var words = positionals.ToList();
        if (words is ["corpus", "forms", ..] && flags.ContainsKey("corpus")) words.RemoveAt(0);
        if (words is ["forms", "forms", ..]) words.RemoveAt(0);
        if (words is ["values", ..] && flags.ContainsKey("values")) words.RemoveAt(0);
        return words;
    }

    internal static string Resolve(string verb, IReadOnlyDictionary<string, string> flags,
        IReadOnlyList<string> positionals)
    {
        if (verb == "proposal" && positionals.Count >= 2 && positionals[0] == "picture" &&
            positionals[1] is "add" or "remove" or "show")
            return "proposal picture " + positionals[1];
        if (verb == "proposal" && positionals.Count >= 2 && positionals[0] == "comment" &&
            positionals[1] is "add" or "edit" or "delete")
            return "proposal comment " + positionals[1];
        if (verb == "record" && positionals is ["export"])
            return "record export";
        if (verb == "proposal" && positionals is ["compare", ..])
            return "proposal compare";
        if (verb == "proposal" && positionals is ["trial", "delta", ..]) return "proposal trial delta";
        if (verb == "proposal" && positionals is ["trial", "export", ..])
            return "proposal trial export";
        if (verb == "proposal" && positionals.FirstOrDefault() is "trial" or "review" or "looked-at" or "rationale" or "note" or "why-lost" or "regression")
            return "proposal " + positionals[0];
        if (verb == "selection" && positionals is ["regression", "show" or "add" or "set-aside" or "restore" or "remove" or "limit", ..])
            return "selection regression " + positionals[1];
        if (verb == "query" && flags.ContainsKey("values")) return "query values";
        if (verb == "query" && positionals.FirstOrDefault() == "timing") return "query timing";
        if (verb == "query" && positionals is ["corpus", "screen"]) return "query corpus screen";
        if (verb == "query" && positionals is ["corpus", "forms", ..]) return "query corpus forms";
        if (verb == "query" && (flags.ContainsKey("corpus") || positionals.FirstOrDefault() == "pairs"))
            return positionals.FirstOrDefault() == "forms" ? "query corpus forms" : "query pairs";
        if (verb == "lexicon" && positionals.FirstOrDefault() == "find") return "lexicon find";
        if (verb == "forms" && positionals.FirstOrDefault() == "explain") return "forms explain";
        if (verb == "forms" && positionals.FirstOrDefault() == "transduce") return "forms transduce";
        if (verb == "query" && (positionals.FirstOrDefault() is "forms" or "stems" or "uses" or "objects" or "wordforms" or "saved" or "evidence" ||
                                flags.ContainsKey("schema") || flags.ContainsKey("query-json"))) return "query forms";
        if (verb == "parsimony")
        {
            if (positionals.SequenceEqual(new[] { "expectations" })) return "parsimony expectations";
            if (positionals.Count == 2 && positionals[0] == "negative" && positionals[1] == "confirm")
                return "parsimony negative confirm";
            if (positionals.Count == 2 && positionals[0] == "negative" && positionals[1] == "retract")
                return "parsimony negative retract";
            if (positionals.Count == 2 && positionals[0] == "revise") return "parsimony revise";
            if (positionals.Count == 2 && positionals[0] == "retract") return "parsimony retract";
            if (positionals.FirstOrDefault() == "status") return "parsimony status";
            if (positionals.FirstOrDefault() == "show") return "parsimony show";
            if (positionals.FirstOrDefault() == "latest") return "parsimony latest";
            if (positionals.FirstOrDefault() == "retirement-review") return "parsimony retirement-review";
            if (positionals.FirstOrDefault() == "measures") return "parsimony measures";
            if (positionals.FirstOrDefault() == "view") return "parsimony view";
            if (positionals.FirstOrDefault() == "record-types") return "parsimony record-types";
            if (positionals.FirstOrDefault() == "dispose") return "parsimony dispose";
            if (flags.ContainsKey("rule-attempts")) return "parsimony --rule-attempts";
            if (flags.ContainsKey("group") && !flags.ContainsKey("dry-run")) return "parsimony --group";
            if (flags.ContainsKey("wait"))
                return flags.GetValueOrDefault("measure") == ParsimonyAdmission.AllMeasures && !flags.ContainsKey("dry-run")
                    ? "parsimony --measure all --wait" : "parsimony --wait";
            return "parsimony";
        }
        if (verb == "apply" && flags.ContainsKey("all-pending"))
            return "apply --all-pending";
        if (verb == "delete") return "delete --proposal";
        if (verb == "list" && positionals.SequenceEqual(new[] { "requests" })) return "list requests";
        if (verb == "list" && positionals.SequenceEqual(new[] { "hypotheses" })) return "list hypotheses";
        if (verb == "workset" && positionals.Count > 0) return "workset " + positionals[0];
        if (verb == "hypothesis" && positionals.Count > 0) return "hypothesis " + positionals[0];
        if (verb == "wordform" && positionals.FirstOrDefault() == "dispose" && flags.ContainsKey("from-file"))
            return "wordform dispose --from-file";
        if (verb is "wordform" or "disposition" && positionals.Count > 0)
        {
            var candidate = verb + " " + positionals[0];
            if (CommandCatalog.All.Any(command => command.Name == candidate)) return candidate;
        }
        if (verb == "request" && positionals.Count > 0) return "request " + positionals[0];
        if (verb is "reject" or "reopen") return verb + " --proposal";
        if (verb == "apply" && flags.ContainsKey("proposal"))
            return "apply --proposal";
        if (verb == "trial" && flags.ContainsKey("pending"))
            return "trial --pending";
        if (verb == "phonology-examples" && positionals.FirstOrDefault() is "save" or "list" or "show" or "check" or "results")
            return verb + " " + positionals[0];
        if (verb == "project" && positionals.SequenceEqual(new[] { "tag" }) && flags.ContainsKey("set"))
            return "project tag --set";
        if (verb == "current" && positionals.SequenceEqual(new[] { "set" }) && flags.ContainsKey("clear"))
            return "current set --clear";
        if (verb is "hand-analysis" or "config" or "baseline" or "guide" or "source" or "current" or "grammar" or "jobs" or "project" or "selection" or "texts" or "setup" or "store" or "word" or "difference" or "evidence" or "worker" or "id")
        {
            var candidate = positionals.Count > 0 ? verb + " " + positionals[0] : verb;
            if (CommandCatalog.All.Any(command => command.Name == candidate)) return candidate;
            return verb;
        }

        if (verb == "report" && flags.ContainsKey("list-kinds"))
            return "report --list-kinds";
        if (verb == "trace" && flags.ContainsKey("load"))
            return "trace --load";
        if (verb == "generate" && flags.ContainsKey("batch"))
            return "generate --batch";
        if (verb is "dry-run" or "trial" && flags.ContainsKey("wait"))
            return verb + " --wait";
        return verb;
    }
}
