// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Platform;
using ZeloraTune.Platform.Windows.Common;

namespace ZeloraTune.Platform.Windows.Startup;

/// <summary>
/// "Launch at sign-in" through a per-user Task Scheduler logon task with <c>HighestAvailable</c> run level.
/// A Run-key entry would be silently blocked by UAC because the app manifest requires administrator rights.
/// <c>schtasks.exe</c> is invoked from the System32 directory (never via PATH) to avoid binary planting.
/// </summary>
public sealed partial class WindowsAutoLaunch(IAppPaths paths, ILogger<WindowsAutoLaunch> logger) : IPlatformAutoLaunch
{
    internal const string TaskName = @"ZeloraTune\AutoStart";

    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken = default)
    {
        var (exitCode, _) = await RunAsync(["/Query", "/TN", TaskName], cancellationToken).ConfigureAwait(false);
        return exitCode == 0;
    }

    public async Task SetEnabledAsync(bool enabled, string executablePath, string arguments, CancellationToken cancellationToken = default)
    {
        if (!enabled)
        {
            if (await IsEnabledAsync(cancellationToken).ConfigureAwait(false))
                await RunCheckedAsync(["/Delete", "/TN", TaskName, "/F"], cancellationToken).ConfigureAwait(false);
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        if (!Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("Executable path must be absolute.", nameof(executablePath));

        var definition = await TaskDefinitionFile.CreateAsync(paths.ProtectedDataDirectory, BuildTaskXml(executablePath, arguments), cancellationToken).ConfigureAwait(false);
        await using (definition.ConfigureAwait(false))
            await RunCheckedAsync(["/Create", "/TN", TaskName, "/XML", definition.Path, "/F"], cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildTaskXml(string executablePath, string arguments)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = SecurityElement.Escape(identity.Name);
        var workingDirectory = SecurityElement.Escape(Path.GetDirectoryName(executablePath) ?? string.Empty);

        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Starts Zelora Tune with AI when you sign in.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{user}</UserId>
                  <Delay>PT10S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(executablePath)}</Command>
                  <Arguments>{SecurityElement.Escape(arguments)}</Arguments>
                  <WorkingDirectory>{workingDirectory}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private async Task RunCheckedAsync(string[] args, CancellationToken cancellationToken)
    {
        var result = await RunAsync(args, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            LogSchTasksFailed(args[0], result.ExitCode, result.Output);
            throw new InvalidOperationException($"schtasks {args[0]} failed with exit code {result.ExitCode}: {result.Output}");
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var result = await SystemTool.RunAsync("schtasks.exe", args, cancellationToken: cancellationToken).ConfigureAwait(false);
        return (result.ExitCode, result.Combined);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "schtasks {Verb} failed ({ExitCode}): {Output}")]
    private partial void LogSchTasksFailed(string verb, int exitCode, string output);
}
