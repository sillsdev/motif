using System;
using System.Collections.Generic;
using System.Linq;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// PanGloss <c>CatalogSourceId</c> and standard Leipzig tag tables used by advisory translation-readiness
/// checks. Mirrors <c>pg-grammar/src/compile/sem_ops/fw_features.rs</c>, <c>std_tags.rs</c>, and
/// <c>pg-translate/src/lexicon.rs</c>.
/// </summary>
internal static class PanGlossCatalogTable
{
    private static readonly HashSet<string> StandardPartsOfSpeech = new(StringComparer.Ordinal)
    {
        "Verb", "Noun", "ProperNoun", "Adjective", "Adverb", "Numeral",
    };

    private static readonly HashSet<string> RoleAgreementContainers = new(StringComparer.Ordinal)
    {
        "cSubjAgr", "tSubjAgr",
        "cObjAgr", "tObjAgr",
        "cPossessorAgr", "tPossessorAgr",
        "cErgAgr", "tErgAgr",
        "cAbsAgr", "tAbsAgr",
    };

    private static readonly HashSet<string> ConcordAgreementContainers = new(StringComparer.Ordinal)
    {
        "cAdjAgr", "tAdjAgr",
        "cNounAgr", "tNounAgr",
        "cArtAgr", "tArtAgr",
        "cProAgr", "tProAgr",
    };

    private static readonly HashSet<string> BantuClassFeatures = new(StringComparer.Ordinal)
    {
        "fClass", "fBantuClass", "fBantuSg", "fBantuPl", "fBantuMany",
    };

    private static readonly HashSet<string> ConcordClosedFeatures = new(StringComparer.Ordinal)
    {
        "fCase", "fNum", "fGender", "fClass", "fBantuClass", "fBantuSg", "fBantuPl", "fBantuMany",
        "fDefiniteness", "fPers",
    };

    private static readonly HashSet<string> PersonValueIds = new(StringComparer.Ordinal)
    {
        "v1", "v1Ex", "v1Incl", "v2", "v3", "v3Prox", "v3Obv",
    };

    private static readonly HashSet<string> NumberValueIds = new(StringComparer.Ordinal)
    {
        "vSg", "vPl", "vDual", "vTrial", "vPaucal",
    };

    private static readonly HashSet<(string Feature, string Value)> FeatureValuePairs = new()
    {
        // Person.
        ("fPers", "v1"), ("fPers", "v1Ex"), ("fPers", "v1Incl"), ("fPers", "v2"), ("fPers", "v3"),
        ("fPers", "v3Prox"), ("fPers", "v3Obv"),
        // Number.
        ("fNum", "vSg"), ("fNum", "vPl"), ("fNum", "vDual"), ("fNum", "vTrial"), ("fNum", "vPaucal"),
        // Gender and animacy class.
        ("fGender", "vMasc"), ("fGender", "vFem"), ("fGender", "vNeut"),
        ("fClass", "vAnim"), ("fClass", "vInanim"), ("fClass", "vHum"),
        // Definiteness.
        ("fDefiniteness", "vDefIdent"), ("fDefiniteness", "vDef"), ("fDefiniteness", "vIndef"),
        ("fDefiniteness", "vSpec"), ("fDefiniteness", "vNonSpec"),
        // Tense.
        ("fTense", "vPst"), ("fTense", "vPret"), ("fTense", "vPres"), ("fTense", "vFut"),
        ("fTense", "vNonPst"), ("fTense", "vNonFut"), ("fTense", "vRemPst"), ("fTense", "vRecPst"),
        ("fTense", "vHodPst"), ("fTense", "vImmPst"), ("fTense", "vCloseFut"), ("fTense", "vRemFut"),
        ("fTense", "vFutPerf"), ("fTense", "vPstPerf"), ("fTense", "vRelPst"), ("fTense", "vRelPres"),
        ("fTense", "vRelFut"),
        // Aspect.
        ("fAspect", "vPerfv"), ("fAspect", "vImpfv"), ("fAspect", "vProg"), ("fAspect", "vCont"),
        ("fAspect", "vHab"), ("fAspect", "vResultative"), ("fAspect", "vIter"), ("fAspect", "vFreq"),
        ("fAspect", "vInchoa"), ("fAspect", "vCess"), ("fAspect", "vDist"),
        // Mood, modality, and evidentiality.
        ("fMood", "vIndic"), ("fMood", "vDecl"), ("fMood", "vImpv"), ("fMood", "vImmImpv"),
        ("fMood", "vSubjnct"), ("fMood", "vCond"), ("fMood", "vOpt"), ("fMood", "vJuss"),
        ("fMood", "vInterog"), ("fMood", "vReal"), ("fMood", "vIrrealis"), ("fMood", "vPossbl"),
        ("fMood", "vOblig"), ("fMood", "vNec"), ("fMood", "vPermis"), ("fMood", "vProhib"),
        ("fMood", "vVolit"), ("fMood", "vDubit"), ("fMood", "vSpecu"), ("fMood", "vEvi"),
        ("fMood", "vQuot"), ("fMood", "vDeduct"), ("fMood", "vAssump"), ("fMood", "vAudit"),
        ("fMood", "vVis"), ("fMood", "vNonvis"), ("fMood", "vSensor"),
        // Polarity.
        ("fPolarity", "vMinus"), ("fPolarity", "vPlus"),
        // Voice and focus.
        ("fVoice", "vAct"), ("fVoice", "vPass"), ("fVoice", "vPersPass"), ("fVoice", "vSynthPass"),
        ("fVoice", "vImpersPass"), ("fVoice", "vAntiPass"), ("fVoice", "vMid"), ("fVoice", "vMedPass"),
        ("fFocus", "vAF"), ("fFocus", "vPF"), ("fFocus", "vGF"), ("fFocus", "vIF"),
        // Switch reference.
        ("fSwitchRef", "vSameSubjMrkr"), ("fSwitchRef", "vDiffSubjMrkr"),
        // Degree.
        ("fDeg", "vPositive"), ("fDeg", "vComp"), ("fDeg", "vSup"),
        // Case.
        ("fCase", "vNom"), ("fCase", "vAcc"), ("fCase", "vErg"), ("fCase", "vAbs"), ("fCase", "vGen"),
        ("fCase", "vDat"), ("fCase", "vLoc"), ("fCase", "vAbl"), ("fCase", "vAll"), ("fCase", "vInst"),
        ("fCase", "vComit"), ("fCase", "vIll"), ("fCase", "vEss"), ("fCase", "vVoc"), ("fCase", "vBen"),
        ("fCase", "vParti"), ("fCase", "vIness"), ("fCase", "vElat"), ("fCase", "vTranslat"),
        ("fCase", "vEqua"), ("fCase", "vAbess"), ("fCase", "vObl"),
    };

    private static readonly HashSet<string> ValueOnlyIds = new(
        FeatureValuePairs.Select(pair => pair.Value), StringComparer.Ordinal);

    private static readonly HashSet<string> EnglishWordCollisions = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "pass", "ins", "com", "abs", "cont", "comp", "perf",
    };

    // Standard Leipzig / UniMorph / GOLD tokens recognized by PanGloss std_tags.rs.
    private static readonly HashSet<string> StandardTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "1", "2", "3", "3PROX", "3OBV",
        "SG", "PL", "DU", "TRIAL", "PAUCAL",
        "M", "F", "N", "ANIM", "INAN", "INANIM", "HUM", "INCL", "EXCL",
        "1SG", "SG1", "2SG", "SG2", "3SG", "SG3", "1PL", "PL1", "2PL", "PL2", "3PL", "PL3",
        "1DU", "DU1", "2DU", "DU2", "3DU", "DU3", "1INCL", "1EXCL",
        "P1SG", "PXSG1", "P2SG", "PXSG2", "P3SG", "PXSG3",
        "P1PL", "PXPL1", "P2PL", "PXPL2", "P3PL", "PXPL3",
        "PXDU1", "PXDU2", "PXDU3",
        "IMP2SG", "IMP2PL", "IMP3SG", "IMP3PL",
        "OPT1SG", "OPT1PL", "OPT2SG", "OPT2PL",
        "INDPRS", "INDPRT", "INDPRTCONNEG", "CONDPRS", "POTPRS",
        "ACTIOLOC", "ACTIOGEN", "ACTIONOM", "ACTIOESS",
        "PST", "PAST", "PRET", "PRS", "PRES", "NPST", "NFUT", "FUT",
        "PRF", "PERF", "PROG", "IPFV", "CONT", "HAB", "PFV", "AOR", "DUR", "PUNC", "PUNCT",
        "STV", "STAT", "RES", "ITER", "FREQ", "DISTR",
        "IND", "DECL", "IMP", "IMPV", "IMPRT", "SBJV", "SJV", "SUBJ", "COND", "OPT", "JUSS",
        "REAL", "IRR", "ABIL", "POT", "POSS", "POSSBL", "OBLIG", "NEC", "NECES", "PERM", "PERMIS",
        "PROH", "PROHIB", "VOLIT", "DUB", "DUBIT", "SPEC", "SPECU", "EVI", "EVID", "QUOT", "REP",
        "DEDUCT", "DEDUC", "ASSUMP", "ASSUM", "AUDIT", "VIS", "NVIS", "NONVIS", "SENSOR", "CONNEG",
        "NEG", "AFF", "Q", "INTEROG", "INV",
        "ACT", "AF", "PF", "GF", "IF", "LF", "PASS", "IMPERSPASS", "REFL", "RECP", "RECIP",
        "ANTIP", "MID",
        "DEF", "DEFID", "INDF", "INDEF",
        "LOC", "NOM", "ACC", "ERG", "ABS", "GEN", "DAT", "ABL", "ALL", "INS", "INST", "COM",
        "ILL", "ESS", "VOC", "BEN", "PARTI", "INESS", "ELAT", "TRANSLAT", "EQUA", "ABESS", "OBL",
        "ATTR",
        "CMPR", "CMPV", "COMP", "SUPL", "SPRL", "SUPERL",
        "REL", "CONV", "GER", "SS", "DS", "SEQ", "SIM",
        "CAUS", "APPL", "INF", "PTCP", "PRSPRC", "PRFPRC", "NMLZ", "NOMAG", "NOMACT", "ACTIO",
        "VBLZ", "COP", "RED", "REDUP", "PLUR", "DIM", "AUG", "ORD", "DEIC", "HON",
    };

    private static readonly HashSet<string> RoleMarkerTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "SBJ", "SUBJ", "OBJ",
    };

    private static readonly HashSet<string> SingleLetterRoleTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "S", "A", "O", "P",
    };

    private static readonly HashSet<string> PersonTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "1", "2", "3", "3PROX", "3OBV",
        "1SG", "SG1", "2SG", "SG2", "3SG", "SG3",
        "1PL", "PL1", "2PL", "PL2", "3PL", "PL3",
        "1DU", "DU1", "2DU", "DU2", "3DU", "DU3",
        "1INCL", "1EXCL",
    };

    private static readonly HashSet<string> ExplicitRoleBundleTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "P1SG", "PXSG1", "P2SG", "PXSG2", "P3SG", "PXSG3",
        "P1PL", "PXPL1", "P2PL", "PXPL2", "P3PL", "PXPL3",
        "PXDU1", "PXDU2", "PXDU3",
        "IMP2SG", "IMP2PL", "IMP3SG", "IMP3PL",
        "OPT1SG", "OPT1PL", "OPT2SG", "OPT2PL",
    };

    private static readonly HashSet<string> NumberTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "SG", "PL", "DU", "TRIAL", "PAUCAL",
        "1SG", "SG1", "2SG", "SG2", "3SG", "SG3",
        "1PL", "PL1", "2PL", "PL2", "3PL", "PL3",
        "1DU", "DU1", "2DU", "DU2", "3DU", "DU3",
        "1INCL", "1EXCL",
    };

    private static readonly char[] LabelSeparators = ['.', '-', '_', ':', ' ', '+', '/'];

    internal static bool IsStandardPartOfSpeech(string? catalogSourceId) =>
        !string.IsNullOrWhiteSpace(catalogSourceId) && StandardPartsOfSpeech.Contains(catalogSourceId.Trim());

    internal static bool IsAgreementContainer(string? catalogSourceId) =>
        !string.IsNullOrWhiteSpace(catalogSourceId) &&
        (RoleAgreementContainers.Contains(catalogSourceId.Trim()) ||
         ConcordAgreementContainers.Contains(catalogSourceId.Trim()));

    internal static bool IsConcordContainer(string? catalogSourceId) =>
        !string.IsNullOrWhiteSpace(catalogSourceId) && ConcordAgreementContainers.Contains(catalogSourceId.Trim());

    internal static bool IsConcordClosedFeature(string? featureCatalogSourceId) =>
        !string.IsNullOrWhiteSpace(featureCatalogSourceId) &&
        ConcordClosedFeatures.Contains(featureCatalogSourceId.Trim());

    /// <summary>
    /// Checks whether a feature value resolves by PanGloss catalog precedence:
    /// <c>(featureId, valueId)</c> pair, Bantu class feature ID with a non-empty <c>valueId</c>,
    /// then standalone <c>valueId</c>.
    /// </summary>
    internal static bool IsMappedByCatalogSourceId(string? featureCatalogSourceId, string? valueCatalogSourceId)
    {
        var feat = NullIfBlank(featureCatalogSourceId);
        var val = NullIfBlank(valueCatalogSourceId);
        if (val is null) return false;
        if (feat is not null && FeatureValuePairs.Contains((feat, val)))
            return true;
        if (feat is not null && BantuClassFeatures.Contains(feat))
            return true;
        return ValueOnlyIds.Contains(val);
    }

    internal static bool IsStandardLeipzigTag(string? glossAbbreviation, bool isVerb = false)
    {
        if (string.IsNullOrWhiteSpace(glossAbbreviation)) return false;
        var trimmed = glossAbbreviation.Trim().TrimEnd('.');
        if (trimmed.Length == 0) return false;
        if (trimmed.Contains('/'))
        {
            var branches = trimmed.Split('/');
            return branches.Length > 0 && branches.All(branch => IsSingleStandardLabel(branch, isVerb));
        }
        return IsSingleStandardLabel(trimmed, isVerb);
    }

    internal static bool IsPersonFeatureOrValue(
        string? featureCatalogSourceId, string? valueCatalogSourceId, string? glossAbbreviation)
    {
        var feat = NullIfBlank(featureCatalogSourceId);
        if (string.Equals(feat, "fPers", StringComparison.Ordinal)) return true;
        var val = NullIfBlank(valueCatalogSourceId);
        if (val is not null && PersonValueIds.Contains(val)) return true;
        return ContainsAnyToken(glossAbbreviation, PersonTokens);
    }

    internal static bool IsNumberFeatureOrValue(
        string? featureCatalogSourceId, string? valueCatalogSourceId, string? glossAbbreviation)
    {
        var feat = NullIfBlank(featureCatalogSourceId);
        if (string.Equals(feat, "fNum", StringComparison.Ordinal)) return true;
        var val = NullIfBlank(valueCatalogSourceId);
        if (val is not null && NumberValueIds.Contains(val)) return true;
        return ContainsAnyToken(glossAbbreviation, NumberTokens);
    }

    internal static bool HasExplicitRoleTag(string? glossAbbreviation, bool isVerb)
    {
        if (string.IsNullOrWhiteSpace(glossAbbreviation)) return false;
        var trimmed = glossAbbreviation.Trim().TrimEnd('.');
        if (trimmed.Length == 0) return false;
        if (trimmed.Contains('/'))
        {
            var branches = trimmed.Split('/');
            return branches.Length > 0 && branches.All(branch => HasSingleExplicitRoleTag(branch, isVerb));
        }
        return HasSingleExplicitRoleTag(trimmed, isVerb);
    }

    private static bool HasSingleExplicitRoleTag(string label, bool isVerb)
    {
        var parts = SplitTokens(label);
        if (parts.Length == 0) return false;
        if (parts.Any(ExplicitRoleBundleTokens.Contains)) return true;
        if (parts.Length == 1) return false;
        if (parts.Any(RoleMarkerTokens.Contains)) return true;
        if (!isVerb && parts.Any(part => part.Equals("POSS", StringComparison.OrdinalIgnoreCase))) return true;
        var hasPerson = parts.Any(PersonTokens.Contains);
        if (!hasPerson) return false;
        return parts.Any(part =>
            SingleLetterRoleTokens.Contains(part) ||
            part.Equals("ERG", StringComparison.OrdinalIgnoreCase) ||
            part.Equals("ABS", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSingleStandardLabel(string label, bool isVerb)
    {
        var parts = SplitTokens(label);
        if (parts.Length == 0) return false;
        var alone = parts.Length == 1;
        var hasPerson = false;
        var hasNumber = false;
        var hasLoneClassLetter = false;
        var lastWasThird = false;
        string? pendingRole = null;

        for (var i = 0; i < parts.Length; i++)
        {
            var raw = parts[i];
            var upper = raw.ToUpperInvariant();
            if (raw != upper && (raw.Length == 1 || (EnglishWordCollisions.Contains(raw) && (alone || raw == raw.ToLowerInvariant()))))
                return false;

            var isRoleToken = parts.Length > 1 && (RoleMarkerTokens.Contains(upper) ||
                SingleLetterRoleTokens.Contains(upper) ||
                (upper == "POSS" && !isVerb));
            if (isRoleToken)
            {
                pendingRole = upper;
                continue;
            }
            if ((upper is "ERG" or "ABS") && parts.Length > 1 && hasPerson)
            {
                pendingRole = null;
                continue;
            }
            if (lastWasThird && upper.All(char.IsAsciiDigit))
            {
                lastWasThird = false;
                continue;
            }
            if (!StandardTokens.Contains(upper))
            {
                if (raw.Length == 1 && char.IsAsciiLetter(raw[0]))
                {
                    hasLoneClassLetter = true;
                    continue;
                }
                return false;
            }
            if (PersonTokens.Contains(upper))
            {
                hasPerson = true;
                lastWasThird = upper is "3" or "3PROX" or "3OBV";
                pendingRole = null;
            }
            else
            {
                lastWasThird = false;
            }
            if (NumberTokens.Contains(upper))
            {
                hasNumber = true;
                pendingRole = null;
            }
        }

        if (pendingRole is not null && !hasPerson && !SingleLetterRoleTokens.Contains(pendingRole))
            return false;
        return !hasLoneClassLetter || (!hasPerson && hasNumber);
    }

    private static bool ContainsAnyToken(string? label, HashSet<string> tokens)
    {
        var parts = SplitTokens(label);
        return parts.Length > 0 && parts.Any(tokens.Contains);
    }

    private static string[] SplitTokens(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return [];
        return label.Trim().TrimEnd('.').Split(LabelSeparators, StringSplitOptions.RemoveEmptyEntries);
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
