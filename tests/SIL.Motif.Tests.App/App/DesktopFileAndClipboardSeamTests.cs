using Avalonia.Input;
using SIL.Motif.App.Services;
using SIL.Motif.App.ViewModels;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using Xunit;

namespace SIL.Motif.Tests.App;

/// <summary>
/// Pins what the shared trace tools hand the clipboard and the diagnostic file
/// dialogs, through scripted doubles rather than the window's own clipboard and storage provider.
/// </summary>
public sealed class DesktopFileAndClipboardSeamTests
{
    private const string ValidDiagnosticJson = """
        {"schemaVersion":"pangloss.trace-details.v5","word":"word",
         "search":{"completed":false,"capped":false,"timedOut":false,"invalidShape":false,"elapsedNs":2},
         "result":{"signature":"-","guessed":false,"analyses":[]},"categories":{},"trace":null}
        """;

    private const string InvalidShapeDiagnosticJson = """
        {"schemaVersion":"pangloss.trace-details.v5","word":"word",
         "search":{"completed":false,"capped":false,"timedOut":false,"invalidShape":true,"elapsedNs":0},
         "result":{"signature":"-","guessed":false,"analyses":[]},"categories":{},"trace":null}
        """;

    private readonly RecordingClipboard _clipboard = new();
    private readonly ScriptedDiagnosticFiles _files = new();

    private DiagnosticToolsViewModel ToolsFor(string? json = null) =>
        new(json is null ? new TraceWordViewModel() : TraceWordViewModel.FromDiagnosticJson(json), _clipboard, _files,
            _files);

    [UiThreadFact]
    public async Task CopyingTheDiagnosticPutsItsExactJsonOnTheClipboard()
    {
        var tools = ToolsFor(ValidDiagnosticJson);

        await tools.CopyJsonAsync();

        Assert.Equal(ValidDiagnosticJson, Assert.Single(_clipboard.Copied));
        Assert.Null(tools.Error);
    }

    [UiThreadFact]
    public async Task AClipboardThatFailsIsShownAsADiagnosticNotWritten()
    {
        var tools = ToolsFor(ValidDiagnosticJson);
        _clipboard.Failure = new InvalidOperationException("clipboard is busy");

        await tools.CopyJsonAsync();

        Assert.Equal(WindowRefusal.DiagnosticNotWrittenCode, tools.Error?.Code);
        Assert.Equal("Motif could not copy the diagnostic.", tools.Error?.Sentence);
        // An exception's own text is for the problem report, not the window.
        Assert.Null(tools.Error?.Details);
        Assert.Contains("clipboard is busy",
            ProblemReport.FromRefusal(tools.Error!).ToText(includeLocalDetails: true), StringComparison.Ordinal);
    }

    [UiThreadFact]
    public async Task SavingWritesTheExactJsonUnderTheWordsSuggestedName()
    {
        var tools = ToolsFor(ValidDiagnosticJson);

        await tools.SaveAsync();

        var saved = Assert.Single(_files.Saved);
        Assert.Equal("word.trace.json", saved.SuggestedFileName);
        Assert.Equal(ValidDiagnosticJson, saved.Json);
        Assert.Null(tools.Error);
    }

    [UiThreadFact]
    public async Task ACancelledSaveWritesNothingAndShowsNoError()
    {
        var tools = ToolsFor(ValidDiagnosticJson);
        _files.CancelSaves = true;

        await tools.SaveAsync();

        Assert.Equal(1, _files.SavePrompts);
        Assert.Empty(_files.Saved);
        Assert.Null(tools.Error);
    }

    [UiThreadFact]
    public async Task ASaveThatFailsIsShownAsADiagnosticNotWritten()
    {
        var tools = ToolsFor(ValidDiagnosticJson);
        _files.SaveFailure = new IOException("disk full");

        await tools.SaveAsync();

        Assert.Equal(WindowRefusal.DiagnosticNotWrittenCode, tools.Error?.Code);
        Assert.Equal("Motif could not save the diagnostic file.", tools.Error?.Sentence);
    }

    [UiThreadFact]
    public async Task ANewActionClearsTheLastActionsError()
    {
        var tools = ToolsFor(ValidDiagnosticJson);
        _files.SaveFailure = new IOException("disk full");
        await tools.SaveAsync();
        Assert.NotNull(tools.Error);

        await tools.CopyJsonAsync();

        Assert.Null(tools.Error);
    }

    [UiThreadFact]
    public async Task OpeningAValidFileHandsItOnForAWindowWithItsOwnDialogs()
    {
        var tools = ToolsFor();
        OpenedDiagnostic? opened = null;
        tools.DiagnosticOpened += diagnostic => opened = diagnostic;
        _files.NextOpenReads(ValidDiagnosticJson);

        await tools.OpenAsync();

        Assert.NotNull(opened);
        Assert.Equal(ValidDiagnosticJson, opened!.Trace.DiagnosticJson);
        Assert.Null(opened.Refusal);
        Assert.Null(tools.Error);

        var windowsDialogs = new ScriptedDiagnosticFiles();
        var windowTools = tools.ForOpened(opened, windowsDialogs);
        await windowTools.SaveAsync();
        await windowTools.CopyJsonAsync();
        Assert.Equal(("word.trace.json", ValidDiagnosticJson), Assert.Single(windowsDialogs.Saved));
        Assert.Empty(_files.Saved);
        Assert.Equal(ValidDiagnosticJson, Assert.Single(_clipboard.Copied));
    }

    [UiThreadFact]
    public async Task ACancelledReadIsACancelledOpenNotAnUnreadableFile()
    {
        var tools = ToolsFor();
        var openedCount = 0;
        tools.DiagnosticOpened += _ => openedCount++;
        _files.NextOpenFails(new OperationCanceledException());

        await tools.OpenAsync();

        Assert.Equal(1, _files.OpenPrompts);
        Assert.Equal(0, openedCount);
        Assert.Null(tools.Error);
    }

    [UiThreadFact]
    public async Task TheOpenerTreatsACancelledReadAsACancelledOpen()
    {
        var shown = 0;
        var refused = 0;

        await SavedDiagnosticOpener.OpenAsync(
            () => Task.FromCanceled<string?>(new CancellationToken(canceled: true)), _ => shown++, _ => refused++);

        Assert.Equal(0, shown);
        Assert.Equal(0, refused);
    }

    [UiThreadFact]
    public async Task ACancelledOpenShowsNothing()
    {
        var tools = ToolsFor();
        var openedCount = 0;
        tools.DiagnosticOpened += _ => openedCount++;
        _files.NextOpenCancels();

        await tools.OpenAsync();

        Assert.Equal(1, _files.OpenPrompts);
        Assert.Equal(0, openedCount);
        Assert.Null(tools.Error);
    }

    [UiThreadFact]
    public async Task AMalformedFileIsRefusedWhereItWasOpened()
    {
        var tools = ToolsFor();
        var openedCount = 0;
        tools.DiagnosticOpened += _ => openedCount++;
        _files.NextOpenReads("{");

        await tools.OpenAsync();

        Assert.Equal(0, openedCount);
        Assert.Equal(RefusalCodes.WordTraceMalformedDiagnostic, tools.Error?.Code);
    }

    [UiThreadFact]
    public async Task AFileThatCannotBeReadIsRefusedWhereItWasOpened()
    {
        var tools = ToolsFor();
        _files.NextOpenFails(new IOException("locked"));

        await tools.OpenAsync();

        Assert.Equal(WindowRefusal.DiagnosticUnreadableCode, tools.Error?.Code);
        Assert.Equal("Motif could not read that diagnostic file.", tools.Error?.Sentence);
    }

    [UiThreadFact]
    public async Task SharedTraceOpensAValidSavedDiagnosticForAWindowOfItsOwn()
    {
        var page = NewContext().WordTraceSession;
        OpenedDiagnostic? opened = null;
        page.SavedDiagnosticOpened += diagnostic => opened = diagnostic;
        _files.NextOpenReads(ValidDiagnosticJson);

        await page.OpenSavedDiagnosticAsync();

        Assert.Equal(ValidDiagnosticJson, opened?.Trace.DiagnosticJson);
        Assert.Null(opened?.Refusal);
        Assert.Null(page.Diagnostics.Error);
        Assert.False(page.Trace.HasResult);
    }

    [UiThreadFact]
    public async Task SharedTraceShowsARefusedSavedDiagnosticInAWindowOfItsOwn()
    {
        var page = NewContext().WordTraceSession;
        OpenedDiagnostic? opened = null;
        page.SavedDiagnosticOpened += diagnostic => opened = diagnostic;
        _files.NextOpenReads("{");

        await page.OpenSavedDiagnosticAsync();

        Assert.NotNull(opened);
        Assert.Equal(RefusalCodes.WordTraceMalformedDiagnostic, opened!.Refusal?.Code);
        Assert.False(opened.Trace.HasResult);
        Assert.Null(page.Diagnostics.Error);
        Assert.Equal(opened.Refusal, page.Diagnostics.ForOpened(opened, _files).Error);
    }

    [UiThreadFact]
    public async Task SharedTraceIgnoresACancelledOpen()
    {
        var page = NewContext().WordTraceSession;
        var openedCount = 0;
        page.SavedDiagnosticOpened += _ => openedCount++;
        _files.NextOpenCancels();

        await page.OpenSavedDiagnosticAsync();

        Assert.Equal(1, _files.OpenPrompts);
        Assert.Equal(0, openedCount);
    }

    [UiThreadFact]
    public void DiagnosticToolsActOnTheSharedTrace()
    {
        var context = NewContext();
        var page = context.WordTraceSession;

        Assert.Same(page.Trace, page.Diagnostics.Trace);
    }

    private WorkspaceContext NewContext()
    {
        var fake = new FakeCommandClient();
        fake.CurrentBaselineCompletesWith(new CurrentBaselineResponse(null, null, false));
        var selection = new SelectionViewModel(fake);
        return new WorkspaceContext(selection, new AssessViewModel(fake, selection), new ChangesViewModel(fake), fake,
            new BaselineViewModel(fake), clipboard: _clipboard,
            diagnosticFiles: _files, diagnosticDialogs: _files);
    }
}
