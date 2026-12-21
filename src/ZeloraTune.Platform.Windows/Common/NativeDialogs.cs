// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>
/// Plain Windows message boxes for the moments before (or without) the UI framework: requirement checks, startup
/// errors and the uninstaller started from "Apps &amp; features".
/// </summary>
public static partial class NativeDialogs
{
    private const uint YesNo = 0x04;
    private const uint IconError = 0x10;
    private const uint IconQuestion = 0x20;
    private const uint IconWarning = 0x30;
    private const uint IconInformation = 0x40;
    private const uint SetForeground = 0x10000;
    private const int IdYes = 6;

    public static bool AskYesNo(string title, string text) => MessageBox(0, text, title, YesNo | IconQuestion | SetForeground) == IdYes;

    public static void ShowError(string title, string text) => MessageBox(0, text, title, IconError | SetForeground);

    public static void ShowWarning(string title, string text) => MessageBox(0, text, title, IconWarning | SetForeground);

    public static void ShowInfo(string title, string text) => MessageBox(0, text, title, IconInformation | SetForeground);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string caption, uint type);
}
