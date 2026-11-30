using SIL.Motif.App;
using SIL.Motif.App.ViewModels;
using Xunit;

namespace SIL.Motif.Tests.App;

public sealed class WindowCopyTests
{
    [Fact]
    public void SharedWindowSentencesKeepTheirApprovedWording()
    {
        Assert.Equal("Nothing parsed since the last Refresh.", WindowCopy.NothingParsedSinceRefresh);
        Assert.Equal("Parsing… see the top row.", WindowCopy.ParsingSeeTopRow);
        Assert.Equal("Choose a word list first.", WindowCopy.ChooseAWordListFirst);
        Assert.Equal("This word list has no words to tick.", WindowCopy.NoWordsInListToTick);
        Assert.Equal("Tick words first.", WindowCopy.TickWordsFirst);
        Assert.Equal("FieldWorks saved since", WindowCopy.FieldWorksSavedSince);
    }
}
