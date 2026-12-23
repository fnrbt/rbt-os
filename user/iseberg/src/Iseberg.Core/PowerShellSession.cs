using System.Management.Automation;
using System.Management.Automation.Runspaces;
using RbtOs.PowerShell;

namespace Iseberg.Core;

/// <summary>Owns a persistent PowerShell runspace with serialized execution, completion, and debugging.</summary>
public sealed partial class PowerShellSession : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private readonly AutoResetEvent debuggerWake = new(false);
    private Runspace? localRunspace;
    private readonly WorkbenchHost host;
    private Runspace runspace => pushedRunspace ?? localRunspace ?? throw new InvalidOperationException("This PowerShell tab has not been initialized yet.");
    private PowerShell? active;
    private InputRequest? pendingInput;
    private ShowCommandRequest? pendingShowCommand;
    private CommandErrorRequest? pendingCommandError;
    private DebuggerResumeAction resumeAction;
    private bool disposed;
    private Task? disposalTask;
    private bool stopRequested;
    private object? iseObjectModel;
    public IseSnippetService Snippets { get; }

    /// <summary>Formatted stream entries, including script errors; callbacks may occur on pipeline threads.</summary>
    public event Action<OutputEntry>? Output;
    /// <summary>Execution-state transitions; marshal callbacks before updating a UI.</summary>
    public event Action<SessionState>? StateChanged;
    /// <summary>Interactive input requiring a host response; do not block or re-enter the engine in the handler.</summary>
    public event Action<InputRequest>? InputRequested;
    public event Action<ShowCommandRequest>? ShowCommandRequested;
    public event Action<CommandErrorRequest>? CommandErrorRequested;
    public event Action<ProgressUpdate>? ProgressChanged;
    public event Action<DebugLocation?>? DebuggerStopped;
    public event Action? ConsoleCleared;
    public SessionState State { get; private set; } = SessionState.Starting;
    public string Prompt { get; private set; } = "PS> ";
    public string Version => PSVersionInfo.PSVersion.ToString();
    public Guid LocalRunspaceId => localRunspace?.InstanceId ?? Guid.Empty;

    /// <summary>Creates an unopened local runspace with optional custom snippet storage.</summary>
    public PowerShellSession(string? snippetDirectory = null)
    {
        Snippets = new(snippetDirectory);
        host = new WorkbenchHost(entry => Output?.Invoke(entry), ReadInput,
            update => ProgressChanged?.Invoke(update), () => ConsoleCleared?.Invoke(), ReadShowCommand,
            () => runspace, () => IsRunspacePushed, remote => PushRunspace(remote, false), PopRunspace,
            EnterNestedPrompt, ExitNestedPrompt, ReadCommandError, Snippets);
    }

    private Runspace CreateLocalRunspace()
    {
        var initialState = InitialSessionState.CreateDefault2();
        // The default Unix function clears a terminal instead of this graphical host.
        initialState.Commands.Remove("Clear-Host", typeof(SessionStateFunctionEntry));
        initialState.Commands.Add(new SessionStateFunctionEntry("Clear-Host", """
            $rawUI = $Host.UI.RawUI
            $rawUI.SetBufferContents(
                [System.Management.Automation.Host.Rectangle]::new(-1, -1, -1, -1),
                [System.Management.Automation.Host.BufferCell]::new(
                    ' ',
                    $rawUI.ForegroundColor,
                    $rawUI.BackgroundColor,
                    [System.Management.Automation.Host.BufferCellType]::Complete))
            """));
        initialState.Commands.Remove("clear", typeof(SessionStateAliasEntry));
        initialState.Commands.Add(new SessionStateAliasEntry("clear", "Clear-Host"));
        // These binary cmdlets must be available even when Restricted prevents loading module type data
        // or when running on rbt-os /pkg without Modules/*.psd1 manifests.
        void AddCmdletIfMissing(string name, Type type)
        {
            if (initialState.Commands[name].Count == 0)
                initialState.Commands.Add(new SessionStateCmdletEntry(name, type, null));
        }
        void AddAliasIfMissing(string name, string definition)
        {
            if (initialState.Commands[name].Count == 0)
                initialState.Commands.Add(new SessionStateAliasEntry(name, definition));
        }
        initialState.Commands.Add(new SessionStateCmdletEntry("Set-ExecutionPolicy", typeof(Microsoft.PowerShell.Commands.SetExecutionPolicyCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Get-ExecutionPolicy", typeof(Microsoft.PowerShell.Commands.GetExecutionPolicyCommand), null));
        AddCmdletIfMissing("Get-PSDrive", typeof(Microsoft.PowerShell.Commands.GetPSDriveCommand));
        AddCmdletIfMissing("New-PSDrive", typeof(Microsoft.PowerShell.Commands.NewPSDriveCommand));
        AddCmdletIfMissing("Remove-PSDrive", typeof(Microsoft.PowerShell.Commands.RemovePSDriveCommand));
        AddCmdletIfMissing("Get-PSProvider", typeof(Microsoft.PowerShell.Commands.GetPSProviderCommand));
        AddCmdletIfMissing("Get-ChildItem", typeof(Microsoft.PowerShell.Commands.GetChildItemCommand));
        AddCmdletIfMissing("Get-Item", typeof(Microsoft.PowerShell.Commands.GetItemCommand));
        AddCmdletIfMissing("Set-Location", typeof(Microsoft.PowerShell.Commands.SetLocationCommand));
        AddCmdletIfMissing("Get-Location", typeof(Microsoft.PowerShell.Commands.GetLocationCommand));
        AddCmdletIfMissing("Test-Path", typeof(Microsoft.PowerShell.Commands.TestPathCommand));
        AddCmdletIfMissing("New-Item", typeof(Microsoft.PowerShell.Commands.NewItemCommand));
        AddCmdletIfMissing("Remove-Item", typeof(Microsoft.PowerShell.Commands.RemoveItemCommand));
        AddCmdletIfMissing("Rename-Item", typeof(Microsoft.PowerShell.Commands.RenameItemCommand));
        AddCmdletIfMissing("Get-Content", typeof(Microsoft.PowerShell.Commands.GetContentCommand));
        AddCmdletIfMissing("Set-Content", typeof(Microsoft.PowerShell.Commands.SetContentCommand));
        AddCmdletIfMissing("Add-Content", typeof(Microsoft.PowerShell.Commands.AddContentCommand));
        AddCmdletIfMissing("Clear-Content", typeof(Microsoft.PowerShell.Commands.ClearContentCommand));
        AddCmdletIfMissing("Select-Object", typeof(Microsoft.PowerShell.Commands.SelectObjectCommand));
        AddCmdletIfMissing("Format-Table", typeof(Microsoft.PowerShell.Commands.FormatTableCommand));
        AddCmdletIfMissing("Format-List", typeof(Microsoft.PowerShell.Commands.FormatListCommand));
        AddCmdletIfMissing("Out-String", typeof(Microsoft.PowerShell.Commands.OutStringCommand));
        AddCmdletIfMissing("Write-Output", typeof(Microsoft.PowerShell.Commands.WriteOutputCommand));
        AddCmdletIfMissing("Measure-Object", typeof(Microsoft.PowerShell.Commands.MeasureObjectCommand));
        AddCmdletIfMissing("Where-Object", typeof(Microsoft.PowerShell.Commands.WhereObjectCommand));
        AddCmdletIfMissing("ForEach-Object", typeof(Microsoft.PowerShell.Commands.ForEachObjectCommand));
        AddAliasIfMissing("ls", "Get-ChildItem");
        AddAliasIfMissing("dir", "Get-ChildItem");
        AddAliasIfMissing("gci", "Get-ChildItem");
        AddAliasIfMissing("gi", "Get-Item");
        AddAliasIfMissing("cat", "Get-Content");
        AddAliasIfMissing("gc", "Get-Content");
        AddAliasIfMissing("sc", "Set-Content");
        AddAliasIfMissing("select", "Select-Object");
        AddAliasIfMissing("ft", "Format-Table");
        AddAliasIfMissing("fl", "Format-List");
        AddAliasIfMissing("cd", "Set-Location");
        AddAliasIfMissing("sl", "Set-Location");
        AddAliasIfMissing("pwd", "Get-Location");
        AddAliasIfMissing("gl", "Get-Location");
        AddAliasIfMissing("echo", "Write-Output");
        AddAliasIfMissing("write", "Write-Output");
        AddAliasIfMissing("rm", "Remove-Item");
        AddAliasIfMissing("del", "Remove-Item");
        AddAliasIfMissing("mv", "Rename-Item");
        AddAliasIfMissing("ren", "Rename-Item");
        AddAliasIfMissing("gdr", "Get-PSDrive");
        AddAliasIfMissing("ndr", "New-PSDrive");
        AddAliasIfMissing("where", "Where-Object");
        AddAliasIfMissing("foreach", "ForEach-Object");
        initialState.Commands.Add(new SessionStateCmdletEntry("Show-IsebergCommand", typeof(ShowCommandCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Start-IsebergTerminal", typeof(StartTerminalCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("New-IseSnippet", typeof(NewIseSnippetCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Get-IseSnippet", typeof(GetIseSnippetCommand), null));
        initialState.Commands.Add(new SessionStateCmdletEntry("Import-IseSnippet", typeof(ImportIseSnippetCommand), null));
        // Register rbt-os capability VFS (vfs:\, pkg:\) and CapRpc (cap:\) providers.
        initialState.Providers.Add(new SessionStateProviderEntry("CapVfs", typeof(CapVfsProvider), null));
        initialState.Providers.Add(new SessionStateProviderEntry("CapRpc", typeof(CapRpcProvider), null));
        EnsureRbtDrivesRegistered();
        // A function keeps precedence when Utility is auto-imported by commands such as Get-Help.
        initialState.Commands.Remove("Show-Command", typeof(SessionStateFunctionEntry));
        initialState.Commands.Add(new SessionStateFunctionEntry("Show-Command", """
            [CmdletBinding()]
            param(
                [Parameter(Position=0)] [ValidateNotNullOrEmpty()] [string] $Name,
                [switch] $PassThru,
                [switch] $NoCommonParameter,
                [switch] $ErrorPopup,
                [ValidateRange(300, [int]::MaxValue)] [int] $Width = 360,
                [ValidateRange(300, [int]::MaxValue)] [int] $Height = 410
            )
            Show-IsebergCommand @PSBoundParameters
            """));
        var rs = RunspaceFactory.CreateRunspace(host, initialState);
        rs.ThreadOptions = PSThreadOptions.ReuseThread;
        if (OperatingSystem.IsWindows())
            rs.ApartmentState = ApartmentState.STA;
        return rs;
    }

    public void ConfigureIseObjectModel(object model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!gate.Wait(0)) throw new InvalidOperationException("Configure the ISE object model before executing commands.");
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (State is not (SessionState.Starting or SessionState.Ready))
                throw new InvalidOperationException("Configure the ISE object model before executing commands.");
            iseObjectModel = model;
            if (localRunspace?.RunspaceStateInfo.State == RunspaceState.Opened)
                localRunspace.SessionStateProxy.SetVariable("psISE", model);
        }
        finally { gate.Release(); }
    }

    /// <summary>Opens the local runspace and prepares its host. Profiles are not loaded automatically.</summary>
    public async Task InitializeAsync()
    {
        await gate.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (State != SessionState.Starting || (localRunspace is not null && localRunspace.RunspaceStateInfo.State != RunspaceState.BeforeOpen))
                throw new InvalidOperationException("This PowerShell tab has already been initialized.");
            await Task.Run(() =>
            {
                try
                {
                    localRunspace ??= CreateLocalRunspace();
                    localRunspace.Open();
                    MountRbtDrivesAndVariables(localRunspace);
                    localRunspace.Debugger.SetDebugMode(DebugModes.LocalScript);
                    localRunspace.Debugger.DebuggerStop += OnDebuggerStop;
                    var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (string.IsNullOrWhiteSpace(homeDir)) homeDir = "/tmp";
                    var config = OperatingSystem.IsWindows()
                        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PowerShell")
                        : Path.Combine(homeDir, ".config", "powershell");
                    var profile = PSObject.AsPSObject(Path.Combine(config, "Iseberg_profile.ps1"));
                    profile.Properties.Add(new PSNoteProperty("CurrentUserCurrentHost", profile.BaseObject));
                    profile.Properties.Add(new PSNoteProperty("CurrentUserAllHosts", Path.Combine(config, "profile.ps1")));
                    var psLoc = typeof(PSObject).Assembly.Location;
                    var engineHome = string.IsNullOrEmpty(psLoc) ? "/pkg" : (Path.GetDirectoryName(psLoc) ?? "/pkg");
                    profile.Properties.Add(new PSNoteProperty("AllUsersCurrentHost", Path.Combine(engineHome, "Iseberg_profile.ps1")));
                    profile.Properties.Add(new PSNoteProperty("AllUsersAllHosts", Path.Combine(engineHome, "profile.ps1")));
                    localRunspace.SessionStateProxy.SetVariable("PROFILE", profile);
                    if (iseObjectModel is not null) localRunspace.SessionStateProxy.SetVariable("psISE", iseObjectModel);
                    RefreshPrompt();
                    Console.Error.WriteLine("[ISEBERG] ready prompt=" + Prompt);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[ISEBERG] init error: " + ex);
                    throw;
                }
            });
            SetState(SessionState.Ready);
        }
        finally { gate.Release(); }
    }

    private static readonly object RbtInitLock = new();
    private static bool rbtDrivesRegistered;
    private static ICapRpcClient? rbtRpcClient;
    private static ulong rbtRpcRootHandle;

    private static void EnsureRbtDrivesRegistered()
    {
        lock (RbtInitLock)
        {
            if (rbtDrivesRegistered) return;
            var vfs = NativePalCapVfs.CreateOrFallback();
            CapVfsDriveRegistry.Register("vfs", vfs);

            if (Directory.Exists(ReadOnlyDirCapVfs.DefaultPkgRoot))
            {
                CapVfsDriveRegistry.Register("pkg", new ReadOnlyDirCapVfs(ReadOnlyDirCapVfs.DefaultPkgRoot));
            }
            else
            {
                var memPkg = new MemCapVfs();
                memPkg.Write("README.txt", System.Text.Encoding.UTF8.GetBytes("pkg:\\ read-only bundle fallback (host mode)\n"));
                CapVfsDriveRegistry.Register("pkg", memPkg);
            }

            if (NativeMemPipeCapRpcClient.TryProbe())
            {
                rbtRpcClient = new NativeMemPipeCapRpcClient();
                rbtRpcRootHandle = 0UL;
            }
            else
            {
                var fallback = NativeMemPipeCapRpcClient.CreateFallbackEnvironment();
                rbtRpcClient = fallback;
                // Root Environment/1 is the last registered handle in CreateFallbackEnvironment.
                rbtRpcRootHandle = 5UL;
            }
            CapRpcDriveRegistry.Register("cap", rbtRpcClient, rbtRpcRootHandle);
            rbtDrivesRegistered = true;
        }
    }

    private static void MountRbtDrivesAndVariables(Runspace targetRunspace)
    {
        EnsureRbtDrivesRegistered();
        using (var ps = PowerShell.Create())
        {
            ps.Runspace = targetRunspace;
            ps.AddScript("""
                if (-not (Get-PSDrive -Name vfs -ErrorAction SilentlyContinue)) {
                    New-PSDrive -Name vfs -PSProvider CapVfs -Root 'vfs:\' -Scope Global -ErrorAction SilentlyContinue | Out-Null
                }
                if (-not (Get-PSDrive -Name pkg -ErrorAction SilentlyContinue)) {
                    New-PSDrive -Name pkg -PSProvider CapVfs -Root 'pkg:\' -Scope Global -ErrorAction SilentlyContinue | Out-Null
                }
                if (-not (Get-PSDrive -Name cap -ErrorAction SilentlyContinue)) {
                    New-PSDrive -Name cap -PSProvider CapRpc -Root 'cap:\' -Scope Global -ErrorAction SilentlyContinue | Out-Null
                }
                """);
            ps.Invoke();
        }

        if (rbtRpcClient is not null)
        {
            var capProxy = new CapRpcObject(rbtRpcClient, rbtRpcRootHandle);
            targetRunspace.SessionStateProxy.SetVariable("cap", capProxy);
            targetRunspace.SessionStateProxy.SetVariable("rbt", capProxy);
        }
    }

    /// <summary>Executes text or a named script in the persistent session. Script errors are delivered through Output.</summary>
    public Task ExecuteAsync(string script, string? filePath = null) => ExecuteAsync(script, filePath, null);

    public Task ExecuteMenuActionAsync(ScriptBlock action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (IsRunspacePushed) throw new PSNotSupportedException("ISE Add-ons menu actions require their original local runspace. Exit the remote session first.");
        return ExecuteAsync("ISE Add-ons menu action", null, action);
    }

    private async Task ExecuteAsync(string script, string? filePath, ScriptBlock? action)
    {
        if (!await gate.WaitAsync(0))
            throw new InvalidOperationException("This PowerShell tab is busy.");
        var started = false;
        try
        {
            EnsureReady();
            lock (sync) stopRequested = false;
            started = true;
            SetState(SessionState.Running);
            Output?.Invoke(new(Prompt + (filePath ?? script) + Environment.NewLine, OutputKind.Command, Prompt.Length));
            await Task.Run(() =>
            {
                if (IsRunspacePushed && filePath is null && IsExitSessionCommand(script))
                {
                    PopRunspace();
                    RefreshPrompt();
                    return;
                }
                using var shell = CreateShell();
                try
                {
                    if (action is not null)
                        // Keep the original block, including module/session state and GetNewClosure().
                        shell.AddScript(". $args[0]", useLocalScope: false).AddArgument(action);
                    else if (filePath is null)
                        shell.AddScript(script, useLocalScope: false);
                    else
                        shell.AddScript(". '" + filePath.Replace("'", "''") + "'", useLocalScope: false);
                    shell.AddCommand("Out-Default");
                    using var output = new PSDataCollection<PSObject>();
                    IAsyncResult invocation;
                    lock (sync)
                    {
                        if (stopRequested) throw new PipelineStoppedException();
                        invocation = shell.BeginInvoke<PSObject, PSObject>(null, output);
                        active = shell;
                    }
                    shell.EndInvoke(invocation);
                }
                catch (PipelineStoppedException)
                {
                    Output?.Invoke(new("Execution stopped." + Environment.NewLine, OutputKind.Warning));
                }
                catch (RuntimeException exception)
                {
                    Output?.Invoke(new(exception.ErrorRecord.ToString() + Environment.NewLine, OutputKind.Error));
                }
                finally
                {
                    lock (sync) active = null;
                    DebuggerStopped?.Invoke(null);
                    RefreshPrompt();
                }
            });
        }
        finally
        {
            if (started && !disposed) SetState(SessionState.Ready);
            gate.Release();
        }
    }

    /// <summary>Requests cancellation of execution, debugger evaluation, and pending interactive host requests.</summary>
    public Task StopAsync()
    {
        lock (sync)
        {
            stopRequested = true;
            pendingInput?.Response.TrySetCanceled();
            pendingShowCommand?.Response.TrySetCanceled();
            pendingCommandError?.Response.TrySetCanceled();
            foreach (var frame in nestedFrames) frame.Exit = true;
            resumeAction = DebuggerResumeAction.Stop;
            resumeRequested = true;
            debuggerWake.Set();
            connectingRunspace?.CloseAsync();
            if (runspace.RunspaceStateInfo.State == RunspaceState.Opened)
                runspace.Debugger?.StopProcessCommand();
            if (active is { } shell)
                return shell.StopAsync(null, null);
        }
        return Task.CompletedTask;
    }

    public void Resume(DebuggerResumeAction action)
    {
        lock (sync)
        {
            if (State != SessionState.Debugging)
                throw new InvalidOperationException("The debugger is not paused.");
            resumeAction = action;
            resumeRequested = true;
            debuggerWake.Set();
        }
    }

    public Task SetBreakpointsAsync(string path, IEnumerable<int> lines) =>
        SetLineBreakpointsAsync(path, lines.Select(line => new BreakpointSpec(BreakpointKind.Line, path, Line: line)));

    /// <summary>Completes text at a zero-based cursor offset in the current runspace or paused debugger context.</summary>
    public Task<CompletionSet> CompleteAsync(string text, int cursor, CancellationToken cancellationToken = default) =>
        State == SessionState.NestedPrompt ? NestedQueryAsync(shell =>
        {
            var result = CommandCompletion.CompleteInput(text, cursor, null, shell);
            return new CompletionSet(result.ReplacementIndex, result.ReplacementLength, result.CompletionMatches.ToArray());
        }, cancellationToken) : State == SessionState.Debugging ? CompletePausedAsync(text, cursor, cancellationToken) : QueryAsync(shell =>
        {
            var result = CommandCompletion.CompleteInput(text, cursor, null, shell);
            return new CompletionSet(result.ReplacementIndex, result.ReplacementLength, result.CompletionMatches.ToArray());
        }, cancellationToken);

    public Task<IReadOnlyList<CommandDescription>> GetCommandsAsync(CancellationToken cancellationToken = default) =>
        QueryAsync<IReadOnlyList<CommandDescription>>(shell =>
        {
            shell.AddCommand("Get-Command");
            if (IsRemote)
                shell.AddCommand("Microsoft.PowerShell.Utility\\Select-Object")
                    .AddParameter("Property", new[] { "Name", "ModuleName", "CommandType", "Definition" });
            var commands = shell.Invoke();
            ThrowQueryErrors(shell);
            return commands.Select(command => new CommandDescription(
                command.Properties["Name"].Value.ToString()!, command.Properties["ModuleName"].Value?.ToString() ?? "",
                command.Properties["CommandType"].Value.ToString()!, command.Properties["Definition"].Value?.ToString() ?? ""))
                .OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase).DistinctBy(command => command.Name).ToArray();
        }, cancellationToken);

    internal static IReadOnlyList<CommandDescription> DescribeCommands(IEnumerable<CommandInfo> commands) =>
        commands.OrderBy(command => command.Name, StringComparer.OrdinalIgnoreCase)
            .Select(command => new CommandDescription(command.Name, command.ModuleName,
                command.CommandType.ToString(), command.Definition))
            .DistinctBy(command => command.Name).ToArray();

    public Task<string> GetHelpAsync(string name) => QueryAsync(shell =>
    {
        var output = shell.AddCommand("Get-Help").AddParameter("Name", name).AddParameter("Full")
            .AddCommand("Out-String").AddParameter("Width", 100).Invoke<string>();
        ThrowQueryErrors(shell);
        return string.Join(Environment.NewLine, output);
    });

    public Task<CommandHelpDocument> GetHelpDocumentAsync(string name) => QueryAsync(shell =>
    {
        var help = shell.AddCommand("Get-Help").AddParameter("Name", name).AddParameter("Full").Invoke();
        ThrowQueryErrors(shell);
        return CommandHelpDocument.FromHelp(name, help);
    });

    public Task<CommandFormDescription> GetCommandFormAsync(string name, string? module = null,
        CancellationToken cancellationToken = default) => QueryAsync(shell =>
    {
        if (IsRemote) return GetRemoteCommandForm(shell, name, module);
        shell.AddCommand("Get-Command").AddParameter("Name", WildcardPattern.Escape(name));
        if (!string.IsNullOrEmpty(module)) shell.AddParameter("Module", module);
        var commands = shell.Invoke<CommandInfo>();
        ThrowQueryErrors(shell);
        var command = commands.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Command '{name}' was not found in this PowerShell tab.");
        return CommandForm.Describe(command);
    }, cancellationToken, waitForGate: true);

    public Task<Uri?> GetHelpUriAsync(string name) => QueryAsync(shell =>
    {
        var help = shell.AddCommand("Get-Help").AddParameter("Name", name).Invoke();
        ThrowQueryErrors(shell);
        return FindHelpUri(help);
    });

    internal static Uri? FindHelpUri(IEnumerable<PSObject> help)
    {
        foreach (var entry in help)
        {
            if (entry.Properties["RelatedLinks"]?.Value is not PSObject links) continue;
            if (links.Properties["navigationLink"]?.Value is not System.Collections.IEnumerable navigation) continue;
            foreach (var link in navigation)
            {
                var value = PSObject.AsPSObject(link).Properties["uri"]?.Value?.ToString();
                if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http") return uri;
            }
        }
        return null;
    }

    private async Task<T> QueryAsync<T>(Func<PowerShell, T> query, CancellationToken cancellationToken = default,
        bool waitForGate = false)
    {
        if (waitForGate) await gate.WaitAsync(cancellationToken);
        else if (!await gate.WaitAsync(0))
            throw new InvalidOperationException("Wait for the running command to finish.");
        try
        {
            EnsureReady();
            return await Task.Run(() =>
            {
                using var shell = CreateShell();
                using var registration = cancellationToken.Register(() => shell.Stop());
                cancellationToken.ThrowIfCancellationRequested();
                var debugger = shell.Runspace.Debugger;
                var debugMode = debugger.DebugMode;
                debugger.SetDebugMode(DebugModes.None);
                try
                {
                    var result = query(shell);
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }
                catch (PipelineStoppedException) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                finally { debugger.SetDebugMode(debugMode); }
            });
        }
        finally { gate.Release(); }
    }

    private PowerShell CreateShell()
    {
        var shell = PowerShell.Create();
        shell.Runspace = runspace;
        shell.Streams.Error.DataAdded += (_, e) => Output?.Invoke(new(shell.Streams.Error[e.Index].ToString() + Environment.NewLine, OutputKind.Error));
        return shell;
    }

    private static void ThrowQueryErrors(PowerShell shell)
    {
        if (shell.HadErrors)
            throw new InvalidOperationException(string.Join(Environment.NewLine, shell.Streams.Error.Select(e => e.ToString())));
    }

    private void EnsureReady()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (State != SessionState.Ready)
            throw new InvalidOperationException("The PowerShell tab is not ready.");
    }

    private string ReadInput(InputRequest request)
    {
        lock (sync)
        {
            if (stopRequested) throw new PipelineStoppedException();
            pendingInput = request;
        }
        try
        {
            if (InputRequested is null)
                throw new PSNotSupportedException("No input handler is attached to this host.");
            InputRequested.Invoke(request);
            return request.Response.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new PipelineStoppedException(); }
        finally { lock (sync) pendingInput = null; }
    }

    private string? ReadShowCommand(ShowCommandRequest request)
    {
        lock (sync)
        {
            if (stopRequested) throw new PipelineStoppedException();
            pendingShowCommand = request;
        }
        try
        {
            if (ShowCommandRequested is null)
                throw new PSNotSupportedException("No Show-Command handler is attached to this host.");
            ShowCommandRequested.Invoke(request);
            return request.Response.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new PipelineStoppedException(); }
        finally { lock (sync) pendingShowCommand = null; }
    }

    private void OnDebuggerStop(object? sender, DebuggerStopEventArgs e)
    {
        var previousState = State;
        lock (sync)
        {
            resumeRequested = stopRequested;
            resumeAction = stopRequested ? DebuggerResumeAction.Stop : DebuggerResumeAction.Continue;
            SetState(SessionState.Debugging);
        }

        var invocation = e.InvocationInfo;
        DebuggerStopped?.Invoke(new(invocation?.ScriptName, invocation?.ScriptLineNumber ?? 0,
            invocation?.OffsetInLine ?? 0, invocation?.PositionMessage ?? "Execution paused without a script location."));
        try
        {
            while (true)
            {
                DebugWork? work;
                lock (sync)
                {
                    if (resumeRequested) break;
                    work = debugWork.Count > 0 ? debugWork.Dequeue() : null;
                }
                if (work is null) debuggerWake.WaitOne();
                else work.Execute();
            }
        }
        finally
        {
            lock (sync)
            {
                e.ResumeAction = resumeAction;
                debugValues.Clear();
                while (debugWork.TryDequeue(out var work))
                    work.Fail(new InvalidOperationException("The debugger has resumed."));
            }
        }
        SetState(previousState);
        DebuggerStopped?.Invoke(null);
    }

    private void ReadCommandError(string message)
    {
        var request = new CommandErrorRequest(message);
        lock (sync)
        {
            if (stopRequested) throw new PipelineStoppedException();
            pendingCommandError = request;
        }
        try
        {
            if (CommandErrorRequested is null)
                throw new PSNotSupportedException("No command error popup handler is attached to this host." + Environment.NewLine + message);
            CommandErrorRequested.Invoke(request);
            request.Response.Task.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new PipelineStoppedException(); }
        finally { lock (sync) pendingCommandError = null; }
    }

    private void RefreshPrompt()
    {
        using var shell = PowerShell.Create();
        shell.Runspace = runspace;
        shell.AddScript("prompt", useLocalScope: true);
        var debugger = shell.Runspace.Debugger;
        var debugMode = debugger.DebugMode;
        debugger.SetDebugMode(DebugModes.None);
        try
        {
            IAsyncResult invocation;
            lock (sync)
            {
                if (stopRequested)
                {
                    Prompt = IsRemote ? $"[{RemoteComputerName}]: PS> " : "PS> ";
                    return;
                }
                invocation = shell.BeginInvoke();
                active = shell;
            }
            var values = shell.EndInvoke(invocation);
            if (shell.HadErrors)
            {
                Output?.Invoke(new("The prompt function failed: " + string.Join("; ", shell.Streams.Error) + Environment.NewLine, OutputKind.Error));
                Prompt = "PS> ";
            }
            else
                Prompt = string.Concat(values.Select(v => v.ToString()));
        }
        catch (PipelineStoppedException)
        {
            Prompt = "PS> ";
            Output?.Invoke(new("Prompt evaluation stopped." + Environment.NewLine, OutputKind.Warning));
        }
        catch (RuntimeException exception)
        {
            Prompt = "PS> ";
            Output?.Invoke(new("The prompt function failed: " + exception.Message + Environment.NewLine, OutputKind.Error));
        }
        finally
        {
            lock (sync) active = null;
            debugger.SetDebugMode(debugMode);
        }
        if (IsRemote) Prompt = $"[{RemoteComputerName}]: " + Prompt;
    }

    private void SetState(SessionState state)
    {
        State = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>Stops execution and releases the runspace. Repeated and concurrent calls await the same disposal.</summary>
    public ValueTask DisposeAsync()
    {
        lock (sync) return new ValueTask(disposalTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await StopAsync();
        await gate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            if (pushedRunspace is not null) PopRunspace();
            if (localRunspace is not null)
            {
                if (localRunspace.Debugger is { } debugger) debugger.DebuggerStop -= OnDebuggerStop;
                await Task.Run(localRunspace.Dispose);
            }
            iseObjectModel = null;
            debuggerWake.Dispose();
            SetState(SessionState.Disposed);
        }
        finally { gate.Release(); }
    }
}
