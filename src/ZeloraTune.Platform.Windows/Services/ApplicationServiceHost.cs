// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;

namespace ZeloraTune.Platform.Windows.Services;

/// <summary>
/// Runs a normal program as a Windows service, the way NSSM does: the service's command line is the installed
/// <c>ZeloraTune.exe --service-host=&lt;name&gt;</c>, and this host reads the program to run from the service's own
/// <c>Parameters</c> key (writable by administrators only). The program runs hidden in a job object, so it and
/// everything it starts end with the service; when it exits on its own it is started again with a growing pause
/// (or, without "restart", the service stops). Its console output goes to <c>%ProgramData%\ZeloraTune\ServiceLogs</c>.
/// </summary>
public sealed partial class ApplicationServiceHost : ServiceBase
{
    public const string ArgumentPrefix = "--service-host=";
    internal const string ParametersKey = "Parameters";
    internal const string ApplicationValue = "Application";
    internal const string ArgumentsValue = "AppParameters";
    internal const string DirectoryValue = "AppDirectory";
    internal const string RestartValue = "AppRestart";

    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaximumPause = TimeSpan.FromSeconds(60);

    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _logGate = new();
    private Thread? _supervisor;
    private Process? _child;
    private nint _job;
    private StreamWriter? _log;

    private ApplicationServiceHost(string name)
    {
        ServiceName = name;
        CanStop = true;
        CanShutdown = true;
        CanPauseAndContinue = false;
        AutoLog = true;
    }

    /// <summary>Entry point for <c>--service-host=&lt;name&gt;</c>; returns when the service stops.</summary>
    public static int Run(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return 2;
        using var host = new ApplicationServiceHost(name);
        Run(host);
        return host.ExitCode;
    }

    internal sealed record HostedProgram(string Application, string? Arguments, string? Directory, bool Restart);

    internal static HostedProgram? ReadProgram(string serviceName)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}\{ParametersKey}");
        if (key?.GetValue(ApplicationValue) is not string { Length: > 0 } application)
            return null;
        return new HostedProgram(
            application,
            key.GetValue(ArgumentsValue) as string,
            key.GetValue(DirectoryValue) as string,
            key.GetValue(RestartValue) is not int restart || restart != 0);
    }

    protected override void OnStart(string[] args)
    {
        var program = ReadProgram(ServiceName) ?? throw new InvalidOperationException($"No program is configured for service '{ServiceName}'.");
        if (!File.Exists(program.Application))
            throw new FileNotFoundException("The program of this service does not exist.", program.Application);

        OpenLog();
        _job = CreateKillOnCloseJob();
        _supervisor = new Thread(() => Supervise(program)) { IsBackground = true, Name = "service host" };
        _supervisor.Start();
    }

    protected override void OnStop() => StopChild();

    protected override void OnShutdown() => StopChild();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Dispose();
            _child?.Dispose();
            _log?.Dispose();
        }

        if (_job != 0)
        {
            CloseHandle(_job); // kills anything still in the job
            _job = 0;
        }

        base.Dispose(disposing);
    }

    private void Supervise(HostedProgram program)
    {
        var pause = TimeSpan.FromSeconds(1);
        while (!_stop.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            try
            {
                using var child = StartChild(program);
                child.WaitForExit();
                if (_stop.IsCancellationRequested)
                    return;
                Log($"The program exited with code {child.ExitCode.ToString(CultureInfo.InvariantCulture)}.");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
                Log($"The program could not be started: {ex.Message}");
            }
            finally
            {
                _child = null;
            }

            if (!program.Restart)
            {
                ExitCode = 1;
                ThreadPool.QueueUserWorkItem(_ => Stop());
                return;
            }

            // A program that ran for a while restarts quickly; one that keeps failing waits up to a minute.
            pause = DateTime.UtcNow - started > MaximumPause ? TimeSpan.FromSeconds(1) : TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, MaximumPause.Ticks));
            Log($"Restarting in {pause.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s.");
            if (_stop.Token.WaitHandle.WaitOne(pause))
                return;
        }
    }

    private Process StartChild(HostedProgram program)
    {
        var start = new ProcessStartInfo(program.Application)
        {
            Arguments = program.Arguments ?? string.Empty,
            WorkingDirectory = string.IsNullOrWhiteSpace(program.Directory) ? Path.GetDirectoryName(program.Application)! : program.Directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // The host's own extraction folder is not the program's business.
        start.Environment.Remove("DOTNET_BUNDLE_EXTRACT_BASE_DIR");

        var child = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned no process.");
        if (_job != 0)
            AssignProcessToJobObject(_job, child.Handle);
        child.OutputDataReceived += (_, e) => Log(e.Data);
        child.ErrorDataReceived += (_, e) => Log(e.Data);
        child.BeginOutputReadLine();
        child.BeginErrorReadLine();
        _child = child;
        Log($"Started {program.Application} (process {child.Id.ToString(CultureInfo.InvariantCulture)}).");
        return child;
    }

    /// <summary>Asks a windowed program to close, then ends the program and everything it started.</summary>
    private void StopChild()
    {
        _stop.Cancel();
        if (_child is { } child)
        {
            try
            {
                RequestAdditionalTime((int)StopGrace.TotalMilliseconds + 5000);
                if (!child.HasExited && child.CloseMainWindow())
                    child.WaitForExit(StopGrace);
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
        }

        if (_job != 0)
            TerminateJobObject(_job, 0);
        _supervisor?.Join(StopGrace);
        Log("Service stopped.");
    }

    private void OpenLog()
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ZeloraTune", "ServiceLogs");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, ServiceName + ".log");
            if (File.Exists(file) && new FileInfo(file).Length > 5 * 1024 * 1024)
                File.Move(file, file + ".old", overwrite: true);
            _log = new StreamWriter(new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log = null; // the program still runs, without a log
        }
    }

    private void Log(string? line)
    {
        if (line is null || _log is null)
            return;
        lock (_logGate)
        {
            try
            {
                _log.WriteLine($"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}  {line}");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private static nint CreateKillOnCloseJob()
    {
        var job = CreateJobObject(0, null);
        if (job == 0)
            return 0;
        var info = new JobObjectExtendedLimitInformation { BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            CloseHandle(job);
            return 0;
        }

        return job;
    }

    private const uint JobObjectLimitKillOnJobClose = 0x2000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObject(nint attributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass, ref JobObjectExtendedLimitInformation info, uint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
