using System.Text;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace SIL.Motif.App.Services;

/// <summary>
/// Wraps one window's <see cref="TopLevel"/> and its storage provider behind <see cref="IProjectPicker"/>,
/// <see cref="IDiagnosticFilePicker"/>, <see cref="IReportFilePicker"/>, and <see cref="IRecordFilePicker"/>, so no
/// view model needs to name <see cref="TopLevel"/>, <see cref="IStorageProvider"/>, or <see cref="IStorageFile"/>. As
/// <see cref="IDiagnosticWindowDialogs"/> it gives another window dialogs of its own.
/// </summary>
public sealed class AvaloniaStoragePickers :
    IProjectPicker, IDiagnosticFilePicker, IDiagnosticWindowDialogs, IReportFilePicker, IRecordFilePicker
{
    private static readonly FilePickerFileType FwDataFileType =
        new("FieldWorks project or backup") { Patterns = ["*.fwdata", "*.fwbackup"] };

    private static readonly FilePickerFileType DiagnosticFileType =
        new("Motif diagnostic JSON") { Patterns = ["*.json"] };

    private static readonly FilePickerFileType ReportFileType =
        new("Text report") { Patterns = ["*.txt"] };

    private readonly TopLevel _topLevel;

    public AvaloniaStoragePickers(TopLevel topLevel)
    {
        ArgumentNullException.ThrowIfNull(topLevel);
        _topLevel = topLevel;
    }

    public async Task<string?> PickProjectFileAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = await _topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select a FieldWorks project or backup",
            AllowMultiple = false,
            FileTypeFilter = [FwDataFileType],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickRecordFileAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = await _topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = MotifAppStrings.ImportRecordPickerTitle,
            AllowMultiple = false,
            FileTypeFilter = [FilePickerFileTypes.All],
        });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public IDiagnosticFilePicker For(TopLevel window)
    {
        ArgumentNullException.ThrowIfNull(window);
        return ReferenceEquals(window, _topLevel) ? this : new AvaloniaStoragePickers(window);
    }

    public async Task<string?> OpenDiagnosticAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = await _topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open diagnostic JSON",
            AllowMultiple = false,
            FileTypeFilter = [DiagnosticFileType],
        });
        if (files.Count == 0) return null;

        await using var stream = await files[0].OpenReadAsync();
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    public Task<bool> SaveDiagnosticAsync(
        string suggestedFileName, string json, CancellationToken cancellationToken = default) =>
        SaveTextAsync("Save diagnostic JSON", DiagnosticFileType, suggestedFileName, json, cancellationToken);

    public Task<bool> SaveReportAsync(
        string suggestedFileName, string text, CancellationToken cancellationToken = default) =>
        SaveTextAsync("Save error report", ReportFileType, suggestedFileName, text, cancellationToken);

    private async Task<bool> SaveTextAsync(string title, FilePickerFileType fileType, string suggestedFileName,
        string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        var file = await _topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            FileTypeChoices = [fileType],
        });
        if (file is null) return false;

        await using var stream = await file.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream, Encoding.UTF8);
        await writer.WriteAsync(text.AsMemory(), cancellationToken);
        await writer.FlushAsync(cancellationToken);
        return true;
    }
}
