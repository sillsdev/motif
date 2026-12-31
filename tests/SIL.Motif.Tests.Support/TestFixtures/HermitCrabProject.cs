using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Sets a test project to HermitCrab with a phoneme for every character its forms use, then respells the second
/// seeded entry with a 'Q' no phoneme spells.
/// </summary>
public static class HermitCrabProject
{
    public const string Unreadable = "Qo";

    public static void Use(string fwDataPath, Guid respelledEntry, string parser = "HC", bool acceptUnspecified = false,
        string? alsoSpelled = null)
    {
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadPrivateCache(fwDataPath);
        var services = cache.ServiceLocator;
        var vern = cache.DefaultVernWs;
        var letters = services.GetInstance<IMoFormRepository>().AllInstances()
            .SelectMany(form => form.Form.VernacularDefaultWritingSystem.Text ?? string.Empty)
            .Concat("abcdefghijklmnopqrstuvwxyz" + alsoSpelled).Where(letter => !char.IsWhiteSpace(letter) && letter != 'Q')
            .Distinct().ToArray();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            cache.LangProject.MorphologicalDataOA.ParserParameters =
                $"<ParserParameters><ActiveParser>{parser}</ActiveParser><HC><AcceptUnspecifiedGraphemes>" +
                $"{(acceptUnspecified ? "true" : "false")}</AcceptUnspecifiedGraphemes></HC></ParserParameters>";
            var data = cache.LangProject.PhonologicalDataOA;
            var set = data.PhonemeSetsOS.FirstOrDefault();
            if (set is null)
            {
                set = services.GetInstance<IPhPhonemeSetFactory>().Create();
                data.PhonemeSetsOS.Add(set);
            }
            foreach (var letter in letters)
            {
                var phoneme = services.GetInstance<IPhPhonemeFactory>().Create();
                set.PhonemesOC.Add(phoneme);
                var code = services.GetInstance<IPhCodeFactory>().Create();
                phoneme.CodesOS.Add(code);
                code.Representation.set_String(vern, letter.ToString());
            }
            services.GetInstance<ILexEntryRepository>().GetObject(respelledEntry).LexemeFormOA.Form
                .set_String(vern, TsStringUtils.MakeString(Unreadable, vern));
        });
        loader.SavePrivate(cache);
    }
}
