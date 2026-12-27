using System.Collections.Concurrent;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using Iseberg.Core;

namespace Iseberg;

public sealed partial class WorkbenchControl
{
    private readonly Dictionary<Guid, string?> notifiedFileVersions = [];
    private bool checkingExternalFiles;
    private static readonly StringComparer LocalPaths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly Dictionary<string, FileSystemWatcher> fileWatchers = new(LocalPaths);
    private readonly ConcurrentDictionary<string, byte> changedPaths = new(LocalPaths);
    private readonly HashSet<ScriptTab> pendingExternalChecks = [];
    private readonly DispatcherTimer externalChangeTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    private void UpdateFileWatchers()
    {
        if (!initialized || windowClosed || hostWindow is null || restoringWorkbench) return;
        var files = trackedDocuments.Values.Select(item => item.File)
            .Where(file => !file.IsRemote && file.Path is not null)
            .ToLookup(file => Path.GetDirectoryName(file.Path!)!, file => Path.GetFileName(file.Path!), LocalPaths);
        foreach (var (directory, watcher) in fileWatchers)
        {
            if (files.Contains(directory) && watcher.EnableRaisingEvents) continue;
            watcher.Dispose();
            fileWatchers.Remove(directory);
        }
        foreach (var group in files)
        {
            if (fileWatchers.TryGetValue(group.Key, out var current))
            {
                foreach (var name in group)
                    if (!current.Filters.Contains(name)) current.Filters.Add(name);
                for (var i = current.Filters.Count - 1; i >= 0; i--)
                    if (!group.Contains(current.Filters[i], LocalPaths)) current.Filters.RemoveAt(i);
                continue;
            }
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(group.Key);
                foreach (var name in group.Distinct(LocalPaths)) watcher.Filters.Add(name);
                watcher.Changed += OnWatchedFileChanged;
                watcher.Created += OnWatchedFileChanged;
                watcher.Deleted += OnWatchedFileChanged;
                watcher.Renamed += OnWatchedFileChanged;
                watcher.Error += OnWatcherError;
                watcher.EnableRaisingEvents = true;
                fileWatchers.Add(group.Key, watcher);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
                or System.ComponentModel.Win32Exception)
            {
                watcher?.Dispose();
                // Hosts without filesystem notifications still check on activation and before saving.
                System.Diagnostics.Trace.TraceWarning("Cannot watch {0}: {1}", group.Key, ex.Message);
            }
        }
    }

    private void StopFileWatchers()
    {
        externalChangeTimer.Stop();
        foreach (var watcher in fileWatchers.Values) watcher.Dispose();
        fileWatchers.Clear();
        changedPaths.Clear();
        pendingExternalChecks.Clear();
    }

    private void OnWatchedFileChanged(object sender, FileSystemEventArgs e)
    {
        changedPaths.TryAdd(e.FullPath, 0);
        if (e is RenamedEventArgs renamed) changedPaths.TryAdd(renamed.OldFullPath, 0);
        RequestUiRefresh(ExternalChanged);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        // An overflow loses filenames. Check all open local documents once.
        changedPaths.TryAdd(string.Empty, 0);
        RequestUiRefresh(ExternalChanged);
    }

    private void ScheduleExternalCheck()
    {
        var all = changedPaths.TryRemove(string.Empty, out _);
        foreach (var path in changedPaths.Keys)
        {
            if (path.Length == 0 || !changedPaths.TryRemove(path, out _)) continue;
            foreach (var (tab, tracked) in trackedDocuments)
                if (!tracked.File.IsRemote && LocalPaths.Equals(tracked.File.Path, path)) pendingExternalChecks.Add(tab);
        }
        if (all)
            foreach (var (tab, tracked) in trackedDocuments)
                if (!tracked.File.IsRemote && tracked.File.Path is not null) pendingExternalChecks.Add(tab);
        ResumeExternalChecks();
    }

    private static bool CanCheckExternalFile(SessionModel session, ScriptTab tab) =>
        tab.File.IsRemote ? session.Engine.State == SessionState.Ready && FileInCurrentRunspace(session, tab) :
            session.Engine.State is SessionState.Ready or SessionState.Starting;

    private void ResumeExternalChecks()
    {
        if (windowClosed || closingInProgress || restoringWorkbench || checkingExternalFiles || hostWindow?.IsActive != true ||
            externalChangeTimer.IsEnabled) return;
        foreach (var tab in pendingExternalChecks)
            if (CanCheckExternalFile(trackedDocuments[tab].Owner, tab))
            {
                externalChangeTimer.Start();
                break;
            }
    }

    private async void OnExternalChangeDeadline(object? sender, EventArgs e)
    {
        externalChangeTimer.Stop();
        if (!windowClosed && hostWindow?.IsActive == true) await GuardAsync(CheckPendingFilesAsync);
    }

    private async Task<ScriptFile?> ReadFileAsync(SessionModel owner, string path, bool remote, ScriptEncoding? encoding = null)
    {
        try
        {
            return remote ? await owner.Engine.OpenRemoteFileAsync(path, encoding) : await ScriptFile.OpenAsync(path, encoding);
        }
        catch (DecoderFallbackException) when (encoding is null)
        {
            if (Dialogs.IsSingleWindowPlatform) return null;
            var selection = await new EncodingWindow(new(65001, false), canReload: false, openingFile: true).ShowDialog<EncodingSelection?>(HostWindow);
            if (selection is null) return null;
            return remote ? await owner.Engine.OpenRemoteFileAsync(path, selection.Encoding) :
                await ScriptFile.OpenAsync(path, selection.Encoding);
        }
    }

    /// <summary>Reloads an owned document with optional encoding and dirty-edit confirmation. Returns false on cancellation.</summary>
    public async Task<bool> ReloadFileAsync(ScriptTab tab, ScriptEncoding? encoding = null, bool confirm = true)
    {
        VerifyAvailable();
        var owner = DocumentOwner(tab);
        if (owner.Engine.State is SessionState.Running or SessionState.Debugging)
            throw new InvalidOperationException("Stop execution before reloading a script.");
        if (tab.File.Path is not { } path) throw new InvalidOperationException("Save the script before reloading it.");
        if (tab.File.IsRemote && !FileInCurrentRunspace(owner, tab))
            throw new InvalidOperationException("Reopen the remote document in its owning connection.");
        if (confirm && tab.File.IsDirty &&
            await Dialogs.ChooseAsync(HostWindow, UiText.Get("ReloadFile"), string.Format(UiText.Get("ReloadConfirm"), tab.File.Name),
                UiText.Get("ReloadFile"), UiText.Get("Cancel")) != UiText.Get("ReloadFile"))
            return false;
        var text = tab.Document.Text;
        var previousEncoding = tab.File.EncodingChoice;
        var replacement = await ReadFileAsync(owner, path, tab.File.IsRemote, encoding ?? tab.File.EncodingChoice);
        if (replacement is null) return false;
        if (tab.Document.Text != text || tab.File.EncodingChoice != previousEncoding)
            throw new InvalidOperationException("The document was edited while reading the file. Reload was canceled.");
        if (displayedFile == tab) tab.File.CaretOffset = ScriptEditor.CaretOffset;
        tab.Reload(replacement);
        notifiedFileVersions.Remove(tab.RecoveryId);
        await autoSaveTask;
        RemoveRecovery(tab.RecoveryId);
        if (displayedFile == tab)
        {
            ScriptEditor.CaretOffset = tab.File.CaretOffset;
            AnalyzeScript();
            RefreshCaret();
        }
        return true;
    }

    private async Task ChooseEncodingAsync()
    {
        if (displayedFile is not { } tab || Dialogs.IsSingleWindowPlatform) return;
        var selection = await new EncodingWindow(tab.File.EncodingChoice, tab.File.Path is not null).ShowDialog<EncodingSelection?>(HostWindow);
        if (selection is null) return;
        if (selection.Reload) await ReloadFileAsync(tab, selection.Encoding);
        else tab.File.SetEncoding(selection.Encoding);
        RefreshCaret();
    }

    /// <summary>Checks open files for external content changes and offers reload/keep-edits prompts.</summary>
    public async Task CheckExternalFilesAsync()
    {
        if (windowClosed || closingInProgress || restoringWorkbench) return;
        foreach (var tab in trackedDocuments.Keys)
            if (tab.File.Path is not null) pendingExternalChecks.Add(tab);
        await CheckPendingFilesAsync();
    }

    private async Task CheckPendingFilesAsync()
    {
        if (checkingExternalFiles || closingInProgress || restoringWorkbench) return;
        checkingExternalFiles = true;
        try
        {
            foreach (var tab in pendingExternalChecks.ToArray())
            {
                if (windowClosed || closingInProgress) return;
                if (!trackedDocuments.TryGetValue(tab, out var tracked) || !CanCheckExternalFile(tracked.Owner, tab)) continue;
                pendingExternalChecks.Remove(tab);
                if (tab.File.Path is not { } path) continue;
                var version = tab.File.IsRemote ? await tracked.Owner.Engine.GetRemoteFileVersionAsync(path) :
                    await ScriptFile.ReadVersionAsync(path);
                if (windowClosed || closingInProgress || !trackedDocuments.ContainsKey(tab) ||
                    tab.File != tracked.File || tab.File.Path != path) continue;
                if (version == tab.File.SavedVersion || notifiedFileVersions.TryGetValue(tab.RecoveryId, out var notified) && notified == version)
                    continue;
                notifiedFileVersions[tab.RecoveryId] = version;
                var choice = await Dialogs.ChooseAsync(HostWindow, UiText.Get("ExternalChange"),
                    string.Format(UiText.Get("ExternalChangeHint"), path), UiText.Get("ReloadFile"), UiText.Get("KeepEdits"));
                if (!windowClosed && !closingInProgress && choice == UiText.Get("ReloadFile") &&
                    trackedDocuments.ContainsKey(tab) && tab.File == tracked.File && tab.File.Path == path)
                    await ReloadFileAsync(tab, confirm: false);
            }
        }
        finally
        {
            checkingExternalFiles = false;
            ResumeExternalChecks();
        }
    }

    private async Task<bool> SaveWithConflictCheckAsync(SessionModel owner, ScriptTab tab, string path, bool remote)
    {
        if (remote && tab.File.IsRemote && !FileInCurrentRunspace(owner, tab))
            throw new InvalidOperationException("Reopen the remote document in its owning connection before saving.");
        var version = remote ? await owner.Engine.GetRemoteFileVersionAsync(path) : await ScriptFile.ReadVersionAsync(path);
        var original = remote ? tab.File.IsRemote && string.Equals(tab.File.Path, path, StringComparison.Ordinal) :
            !tab.File.IsRemote && SameScript(tab.File.Path, path);
        if (original ? version != tab.File.SavedVersion : version is not null)
        {
            var choice = await Dialogs.ChooseAsync(HostWindow, UiText.Get("ExternalChange"),
                string.Format(UiText.Get("SaveConflictHint"), path),
                original && version is not null ?
                    [UiText.Get("ReloadFile"), UiText.Get("OverwriteFile"), UiText.Get("Cancel")] :
                    [UiText.Get("OverwriteFile"), UiText.Get("Cancel")]);
            if (choice == UiText.Get("ReloadFile"))
            {
                await ReloadFileAsync(tab, confirm: false);
                return false;
            }
            if (choice != UiText.Get("OverwriteFile")) return false;
        }
        if (remote) await owner.Engine.SaveRemoteFileAsync(tab.File, path, version);
        else await tab.File.SaveAsync(path, version);
        notifiedFileVersions.Remove(tab.RecoveryId);
        return true;
    }
}
