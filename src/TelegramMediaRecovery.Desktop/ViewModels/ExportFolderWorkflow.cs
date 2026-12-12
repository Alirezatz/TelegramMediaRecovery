using System.IO;
using TelegramMediaRecovery.Core.Browsing;
using TelegramMediaRecovery.Core.Extraction;
using TelegramMediaRecovery.Core.Localization;

namespace TelegramMediaRecovery.Desktop.ViewModels;

/// <summary>Chooses and remembers the export destination on the desktop dispatcher.</summary>
internal sealed class ExportFolderWorkflow(ExportFolderPreference? preference)
{
    public readonly record struct ExportResult(RecoveryExport Export, string? FolderToRemember);

    public string PreferredFolder { get; private set; } = preference?.Load() ?? string.Empty;
    public string? ValidationWarning { get; private set; }
    public bool SaveFailed { get; private set; }
    public Func<string?, string?>? PickFolder { get; set; }
    public event Action<Exception?>? FolderChanged;
    public event Action? ValidationWarningChanged;

    public async Task UpdatePreferenceAsync(RecoverySession? session, bool selectFolder, CancellationToken token)
    {
        try
        {
            var folder = string.Empty;
            if (selectFolder)
            {
                var saved = PreferredFolder;
                var initialDirectory = saved.Length > 0 && await Task.Run(() => Directory.Exists(saved), token) ? saved : null;
                var selected = ChooseFolder(initialDirectory, token);
                if (selected is null) { return; }
                folder = selected;
                if (session is not null)
                {
                    await Task.Run(() => session.ValidateExportDestination(selected, token), token);
                }
            }
            await SaveAsync(folder, token);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            SetValidationWarning(error);
        }
    }

    public async Task<ExportResult?> ExportAsync(RecoverySession session, (RecoveryItem[] Items, bool SkipPartialFiles) selection,
        string? explicitDestination, IProgress<RecoveryProgress> progress, UiLanguage language, CancellationToken token)
    {
        var saved = PreferredFolder;
        if (explicitDestination is null && saved.Length > 0)
        {
            var attempt = await Task.Run(() =>
            {
                var export = session.TryExportToExistingFolder(selection.Items, saved, progress, token, language,
                    selection.SkipPartialFiles, out var validationError);
                return (Export: export, ValidationError: validationError);
            }, token);
            if (attempt.Export is { } exported) { return new(exported, null); }

            token.ThrowIfCancellationRequested();
            if (attempt.ValidationError is { } error) { SetValidationWarning(error); }
        }

        var destination = explicitDestination ?? ChooseFolder(null, token);
        if (destination is null) { return null; }
        var result = await Task.Run(() => session.Export(selection.Items, destination, progress, token, language,
            selection.SkipPartialFiles), token);
        return new(result, explicitDestination is null ? destination : null);
    }

    public Task CompleteExportAsync(string? folderToRemember)
    {
        SetValidationWarning(null);
        return folderToRemember is null ? Task.CompletedTask : SaveAsync(folderToRemember, CancellationToken.None);
    }

    private string? ChooseFolder(string? initialDirectory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folder = PickFolder?.Invoke(initialDirectory);
        token.ThrowIfCancellationRequested();
        return string.IsNullOrEmpty(folder) ? null : folder;
    }

    private async Task SaveAsync(string folder, CancellationToken token)
    {
        var error = await Task.Run<Exception?>(() =>
        {
            token.ThrowIfCancellationRequested();
            try
            {
                preference?.Save(folder);
                return null;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return failure; }
        }, token);
        ValidationWarning = null;
        SaveFailed = error is not null;
        PreferredFolder = folder;
        FolderChanged?.Invoke(error);
    }

    private void SetValidationWarning(Exception? error)
    {
        var warning = error switch
        {
            null => null,
            SourceLayoutUnverifiedException => SourceLayoutUnverifiedException.MessageKey,
            ArgumentException { ParamName: "destination" } => "OutputOverlapsSource",
            _ => "ExportFolderUnavailable",
        };
        if (ValidationWarning == warning) { return; }
        ValidationWarning = warning;
        ValidationWarningChanged?.Invoke();
    }
}
