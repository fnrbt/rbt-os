using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Iseberg.Core;

public static class TerminalApplication
{
    public static async Task<int> RunAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new FileNotFoundException("The terminal application must resolve to an existing executable.", executable);
        if (!Directory.Exists(workingDirectory)) throw new DirectoryNotFoundException(workingDirectory);
        if (arguments.Any(argument => argument is null || argument.Contains('\0')))
            throw new ArgumentException("Terminal arguments cannot be null or contain NUL.", nameof(arguments));
        cancellationToken.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows())
        {
            using var process = StartWindows(executable, arguments, workingDirectory);
            try { await process.WaitForExitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            return process.ExitCode;
        }
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("System terminal integration supports Windows, Linux (xterm) and macOS (Terminal.app).");
        return await RunUnixAsync(executable, arguments, workingDirectory, cancellationToken);
    }

    public static string QuoteWindowsArgument(string argument)
    {
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\') { slashes++; continue; }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
            result.Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    public static string QuoteUnixArgument(string argument) => "'" + argument.Replace("'", "'\"'\"'") + "'";

    private static Process StartWindows(string executable, IReadOnlyList<string> arguments, string directory)
    {
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        var commandLine = new StringBuilder(string.Join(" ", new[] { executable }.Concat(arguments).Select(QuoteWindowsArgument)));
        if (!CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false, 0x00000010,
            IntPtr.Zero, directory, ref startup, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the application in a new Windows console.");
        try
        {
            var process = Process.GetProcessById(info.ProcessId);
            _ = process.SafeHandle;
            return process;
        }
        finally { CloseHandle(info.Thread); CloseHandle(info.Process); }
    }

    private static async Task<int> RunUnixAsync(string executable, IReadOnlyList<string> arguments, string directory,
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var folder = Directory.CreateTempSubdirectory("iseberg-terminal-");
        var script = Path.Combine(folder.FullName, "run.command");
        var pidPath = Path.Combine(folder.FullName, "pid");
        var exitPath = Path.Combine(folder.FullName, "exit");
        var goPath = Path.Combine(folder.FullName, "go");
        Process? child = null;
        Process? terminal = null;
        FileStream? gate = null;
        try
        {
            // Hold both ends until the wrapper has opened its reader and published its PID.
            // Closing without sending the acknowledgement makes read fail on cancellation.
            if (MakeFifo(goPath, UnixFileMode.UserRead | UnixFileMode.UserWrite) != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the terminal startup pipe.");
            gate = new FileStream(goPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 1);
            var command = string.Join(" ", new[] { executable }.Concat(arguments).Select(QuoteUnixArgument));
            await File.WriteAllTextAsync(script, $$"""
                #!/bin/sh
                exec 3< {{QuoteUnixArgument(goPath)}} || exit 130
                child=''
                finish() {
                    code=$?
                    trap - EXIT HUP INT TERM
                    if [ -n "$child" ]; then kill -TERM "$child" 2>/dev/null; fi
                    printf '%s' "$code" > {{QuoteUnixArgument(exitPath + ".tmp")}}
                    mv {{QuoteUnixArgument(exitPath + ".tmp")}} {{QuoteUnixArgument(exitPath)}}
                }
                trap finish EXIT
                trap 'exit 130' HUP INT TERM
                printf '%s' "$$" > {{QuoteUnixArgument(pidPath + ".tmp")}} || exit 125
                mv {{QuoteUnixArgument(pidPath + ".tmp")}} {{QuoteUnixArgument(pidPath)}} || exit 125
                IFS= read -r acknowledgement <&3 || { trap - EXIT; exit 130; }
                exec 3<&-
                [ "$acknowledgement" = go ] || exit 130
                cd {{QuoteUnixArgument(directory)}} || exit 125
                {{command}} < /dev/tty > /dev/tty 2>&1 &
                child=$!
                wait "$child"
                code=$?
                child=''
                exit "$code"
                """ + "\n", cancellationToken);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var start = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsMacOS() ? "/usr/bin/open" : "xterm",
                UseShellExecute = false
            };
            if (OperatingSystem.IsMacOS())
            {
                start.ArgumentList.Add("-a");
                start.ArgumentList.Add("Terminal");
                start.ArgumentList.Add(script);
            }
            else
            {
                start.ArgumentList.Add("-e");
                start.ArgumentList.Add("/bin/sh");
                start.ArgumentList.Add(script);
            }
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new FileSystemWatcher(folder.FullName) { NotifyFilter = NotifyFilters.FileName };
            void Published(object sender, FileSystemEventArgs args)
            {
                if (args.Name == "pid") ready.TrySetResult();
                if (args.Name == "exit") exited.TrySetResult();
            }
            watcher.Created += Published;
            watcher.Renamed += Published;
            watcher.Error += (_, args) =>
            {
                ready.TrySetException(args.GetException());
                exited.TrySetException(args.GetException());
            };
            watcher.EnableRaisingEvents = true;
            try { terminal = Process.Start(start) ?? throw new InvalidOperationException("The system terminal did not start."); }
            catch (Win32Exception exception)
            { throw new InvalidOperationException("Could not open a system terminal. Linux requires xterm and a graphical display; macOS requires Terminal.app.", exception); }
            const string startupFailure = "The terminal could not start the application. Check the graphical display and terminal installation.";
            // macOS open exits after handing the script to Terminal.app, not when the wrapper exits.
            var terminalExit = terminal.WaitForExitAsync();
            var startup = OperatingSystem.IsLinux()
                ? Task.WhenAny(ready.Task, exited.Task, terminalExit)
                : Task.WhenAny(ready.Task, exited.Task);
            Task first;
            try { first = await startup.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken); }
            catch (TimeoutException exception) { throw new InvalidOperationException(startupFailure, exception); }
            await first;
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(exitPath))
            {
                if (first != ready.Task) throw new InvalidOperationException(startupFailure);
                var pid = await File.ReadAllTextAsync(pidPath, cancellationToken);
                if (!int.TryParse(pid, out var id) || id <= 0) throw new InvalidOperationException(startupFailure);
                try { child = Process.GetProcessById(id); }
                catch (ArgumentException) when (File.Exists(exitPath)) { }
                catch (ArgumentException exception) { throw new InvalidOperationException(startupFailure, exception); }
                if (child is not null)
                {
                    // On Linux the direct child is xterm; tracking an unrelated
                    // PID via Process.WaitForExitAsync uses a polling fallback.
                    var closed = OperatingSystem.IsLinux() ? terminalExit : child.WaitForExitAsync();
                    cancellationToken.ThrowIfCancellationRequested();
                    gate.Write("go\n"u8);
                    // Process exit can arrive before the notification for the preceding atomic rename.
                    var completed = await Task.WhenAny(exited.Task, closed).WaitAsync(cancellationToken);
                    await completed;
                    if (!File.Exists(exitPath))
                        throw new InvalidOperationException("The terminal was closed before its application reported an exit status.");
                }
            }
            var status = await File.ReadAllTextAsync(exitPath, cancellationToken);
            if (!int.TryParse(status, out var exitCode))
                throw new InvalidOperationException("The terminal returned an invalid exit status.");
            return exitCode;
        }
        finally
        {
            File.Delete(goPath);
            gate?.Dispose();
            if (child is not null)
            {
                if (!child.HasExited) child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
                child.Dispose();
            }
            if (terminal is not null)
            {
                if (OperatingSystem.IsLinux() && !terminal.HasExited) terminal.Kill(entireProcessTree: true);
                if (OperatingSystem.IsLinux()) await terminal.WaitForExitAsync(CancellationToken.None);
                terminal.Dispose();
            }
            foreach (var path in new[] { script, pidPath, exitPath, pidPath + ".tmp", exitPath + ".tmp" }) File.Delete(path);
            folder.Delete();
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true)]
    private static extern int MakeFifo(string path, UnixFileMode mode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public IntPtr ReservedPointer, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string applicationName, StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags,
        IntPtr environment, string currentDirectory, ref StartupInfo startupInfo, out ProcessInfo processInformation);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
