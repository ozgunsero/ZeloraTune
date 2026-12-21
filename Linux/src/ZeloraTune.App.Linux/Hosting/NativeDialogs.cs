// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Platform.Linux.Common;

namespace ZeloraTune.App.Hosting;

/// <summary>
/// Message boxes before (or without) Avalonia — start-up errors and the command-line uninstaller: zenity (GNOME,
/// Cinnamon, MATE, Xfce) or kdialog (KDE Plasma), and the terminal when neither exists or there is no display.
/// </summary>
internal static class NativeDialogs
{
    public static void ShowError(string title, string text) => Show("--error", "--error", title, text);

    public static void ShowWarning(string title, string text) => Show("--warning", "--sorry", title, text);

    public static void ShowInfo(string title, string text) => Show("--info", "--msgbox", title, text);

    public static bool AskYesNo(string title, string text)
    {
        if (SecureStartup.HasDisplay)
        {
            if (Run("zenity", ["--question", "--title", title, "--text", text, "--no-wrap"]) is { } zenity)
                return zenity == 0;
            if (Run("kdialog", ["--title", title, "--yesno", text]) is { } kdialog)
                return kdialog == 0;
        }

        if (Console.IsInputRedirected)
            return false;
        Console.Write($"{title}: {text} [y/N] ");
        var answer = Console.ReadLine()?.Trim();
        return answer is not null && (answer.StartsWith('y') || answer.StartsWith('Y') || answer.StartsWith('e') || answer.StartsWith('E'));
    }

    private static void Show(string zenityKind, string kdialogKind, string title, string text)
    {
        Console.Error.WriteLine($"{title}: {text}");
        if (!SecureStartup.HasDisplay)
            return;
        if (Run("zenity", [zenityKind, "--title", title, "--text", text, "--no-wrap"]) is null)
            _ = Run("kdialog", ["--title", title, kdialogKind, text]);
    }

    /// <summary>Exit code, or <c>null</c> when the tool is not installed.</summary>
    private static int? Run(string tool, string[] args)
    {
        if (!LinuxTool.Exists(tool))
            return null;
        try
        {
            return LinuxTool.RunAsync(tool, args, TimeSpan.FromHours(1)).GetAwaiter().GetResult().ExitCode;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
