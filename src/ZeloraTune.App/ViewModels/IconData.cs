// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.App.ViewModels;

/// <summary>
/// 24×24 icons. Module icons are filled shapes (<see cref="IsFilled"/>); the rest are stroke icons rendered with
/// round caps/joins.
/// </summary>
public static class IconData
{
    public const string Dashboard = "M3.5,3.5 H10.5 V10.5 H3.5 Z M13.5,3.5 H20.5 V10.5 H13.5 Z M3.5,13.5 H10.5 V20.5 H3.5 Z M13.5,13.5 H20.5 V20.5 H13.5 Z";
    /// <remarks>Filled icon (render with the <c>filled</c> class).</remarks>
    public const string Storage = "M4,4 H20 A2,2 0 0,1 22,6 V18 A2,2 0 0,1 20,20 H4 A2,2 0 0,1 2,18 V6 A2,2 0 0,1 4,4 Z M4,14 V18 H20 V14 H4 Z M6,15 H8 V17 H6 V15 Z M12,6 A3,3 0 1,0 15,9 A3,3 0 0,0 12,6 Z";
    /// <remarks>Filled icon (render with the <c>filled</c> class).</remarks>
    public const string Junk = "M19.36,2.72 L20.78,4.14 L15.06,9.85 C16.13,11.39 16.28,13.24 15.38,14.44 L9.06,8.12 C10.26,7.22 12.11,7.37 13.65,8.44 L19.36,2.72 Z M5.93,17.57 C3.92,15.56 2.69,13.16 2.35,10.92 L7.23,8.83 L14.67,16.27 L12.58,21.15 C10.34,20.81 7.94,19.58 5.93,17.57 Z";
    /// <remarks>Filled icon (render with the <c>filled</c> class).</remarks>
    public const string Duplicates = "M16,1 H4 C2.9,1 2,1.9 2,3 V17 H4 V3 H16 V1 Z M19,5 H8 C6.9,5 6,5.9 6,7 V21 C6,22.1 6.9,23 8,23 H19 C20.1,23 21,22.1 21,21 V7 C21,5.9 20.1,5 19,5 Z M19,21 H8 V7 H19 V21 Z";
    /// <remarks>Filled icon (render with the <c>filled</c> class).</remarks>
    public const string Performance = "M12,16 A3,3 0 0,1 9,13 C9,11.88 9.61,10.9 10.5,10.39 L20.21,4.77 L14.68,14.35 C14.18,15.33 13.17,16 12,16 M12,3 C13.81,3 15.5,3.5 16.97,4.32 L14.87,5.53 C14,5.19 13,5 12,5 A8,8 0 0,0 4,13 C4,15.21 4.89,17.21 6.34,18.65 L4.93,20.07 C3.12,18.26 2,15.76 2,13 A10,10 0 0,1 12,3 M22,13 C22,15.76 20.88,18.26 19.07,20.07 L17.66,18.65 C19.11,17.21 20,15.21 20,13 C20,12 19.81,11 19.47,10.13 L20.68,8.03 C21.5,9.5 22,11.18 22,13 Z";
    /// <remarks>Filled icon (render with the <c>filled</c> class).</remarks>
    public const string Uninstaller = "M9,3 V4 H4 V6 H5 V19 A2,2 0 0,0 7,21 H17 A2,2 0 0,0 19,19 V6 H20 V4 H15 V3 H9 M7,6 H17 V19 H7 V6 M9,8 V17 H11 V8 H9 M13,8 V17 H15 V8 H13 Z";
    /// <summary>Stacked service blocks with a status dot: Windows services.</summary>
    public const string Services = "M4,4 H20 V10 H4 Z M4,14 H20 V20 H4 Z M7,7 H7.01 M7,17 H7.01 M11,7 H16 M11,17 H16";
    /// <summary>Sparkles: on-device "smart" suggestions.</summary>
    public const string Smart = "M10,3.5 L11.7,8.8 L17,10.5 L11.7,12.2 L10,17.5 L8.3,12.2 L3,10.5 L8.3,8.8 Z M18,3 V7 M16,5 H20 M17.5,16 V21 M15,18.5 H20";
    /// <summary>Registry: a tree of keys.</summary>
    public const string Registry = "M4,4 H10 V9 H4 Z M14,10 H20 V15 H14 Z M14,17 H20 V21 H14 Z M7,9 V19 H14 M7,12.5 H14";
    /// <summary>Shield with sliders: Windows debloat and privacy.</summary>
    /// <remarks>Filled icon (render with the <c>filled</c> class).</remarks>
    public const string Debloater = "M12,1 L3,5 V11 C3,16.55 6.84,21.74 12,23 C17.16,21.74 21,16.55 21,11 V5 L12,1 Z M12,11.99 H19 C18.47,16.11 15.72,19.78 12,20.93 V12 H5 V6.3 L12,3.19 V11.99 Z";
    /// <summary>Drive with a health pulse: Disk Doctor.</summary>
    /// <remarks>Filled icon (render with the <c>filled</c> class).</remarks>
    public const string DiskDoctor = "M6,2 H18 A2,2 0 0,1 20,4 V20 A2,2 0 0,1 18,22 H6 A2,2 0 0,1 4,20 V4 A2,2 0 0,1 6,2 Z M6,12 H8.5 L10,9 L12.5,15 L14,12 H18 V4 H6 V12 Z M6,18 V20 H18 V18 H6 Z M16,18.5 A0.5,0.5 0 1,1 15.5,19 A0.5,0.5 0 0,1 16,18.5 Z";
    public const string Safety = "M12,3 L19.5,6 V11.5 C19.5,16 16.3,19.4 12,21 C7.7,19.4 4.5,16 4.5,11.5 V6 Z M8.8,12 L11.2,14.4 L15.4,10";
    /// <remarks>Filled icon (render with the <c>filled</c> class).</remarks>
    public const string Settings = "M12,15.5 A3.5,3.5 0 0,1 8.5,12 A3.5,3.5 0 0,1 12,8.5 A3.5,3.5 0 0,1 15.5,12 A3.5,3.5 0 0,1 12,15.5 M19.43,12.97 C19.47,12.65 19.5,12.33 19.5,12 C19.5,11.67 19.47,11.34 19.43,11 L21.54,9.37 C21.73,9.22 21.78,8.95 21.66,8.73 L19.66,5.27 C19.54,5.05 19.27,4.96 19.05,5.05 L16.56,6.05 C16.04,5.66 15.5,5.32 14.87,5.07 L14.5,2.42 C14.46,2.18 14.25,2 14,2 H10 C9.75,2 9.54,2.18 9.5,2.42 L9.13,5.07 C8.5,5.32 7.96,5.66 7.44,6.05 L4.95,5.05 C4.73,4.96 4.46,5.05 4.34,5.27 L2.34,8.73 C2.21,8.95 2.27,9.22 2.46,9.37 L4.57,11 C4.53,11.34 4.5,11.67 4.5,12 C4.5,12.33 4.53,12.65 4.57,12.97 L2.46,14.63 C2.27,14.78 2.21,15.05 2.34,15.27 L4.34,18.73 C4.46,18.95 4.73,19.03 4.95,18.95 L7.44,17.94 C7.96,18.34 8.5,18.68 9.13,18.93 L9.5,21.58 C9.54,21.82 9.75,22 10,22 H14 C14.25,22 14.46,21.82 14.5,21.58 L14.87,18.93 C15.5,18.67 16.04,18.34 16.56,17.94 L19.05,18.95 C19.27,19.03 19.54,18.95 19.66,18.73 L21.66,15.27 C21.78,15.05 21.73,14.78 21.54,14.63 L19.43,12.97 Z";
    public const string Menu = "M4,7 H20 M4,12 H20 M4,17 H20";
    public const string Shield = "M12,3 L19.5,6 V11.5 C19.5,16 16.3,19.4 12,21 C7.7,19.4 4.5,16 4.5,11.5 V6 Z";
    public const string Scan = "M4,9 V4 H9 M15,4 H20 V9 M20,15 V20 H15 M9,20 H4 V15 M7.5,12 H16.5";
    public const string Drive = "M3.5,14 L6,5.5 H18 L20.5,14 V19.5 H3.5 Z M3.5,14 H20.5 M16.5,17 H17.5";
    public const string Folder = "M3.5,7 A1.5,1.5 0 0,1 5,5.5 H9.5 L11.5,7.5 H19 A1.5,1.5 0 0,1 20.5,9 V17 A1.5,1.5 0 0,1 19,18.5 H5 A1.5,1.5 0 0,1 3.5,17 Z";
    public const string File = "M6.5,3.5 H13.5 L18,8 V20.5 H6.5 Z M13.5,3.5 V8 H18";
    public const string Sliders = "M4,7 H13 M17,7 H20 M15,5 V9 M4,17 H7 M11,17 H20 M9,15 V19";
    public const string Clock = "M12,3.5 A8.5,8.5 0 1 0 12,20.5 A8.5,8.5 0 1 0 12,3.5 Z M12,7.5 V12 L15,14";
    public const string Exclude = "M12,3.5 A8.5,8.5 0 1 0 12,20.5 A8.5,8.5 0 1 0 12,3.5 Z M6,6 L18,18";
    public const string Info ="M12,3.5 A8.5,8.5 0 1 0 12,20.5 A8.5,8.5 0 1 0 12,3.5 Z M12,11 V16.5 M12,7.8 V8";

    private static readonly HashSet<string> Filled = [Storage, Junk, Duplicates, Performance, Debloater, DiskDoctor, Uninstaller, Settings];

    /// <summary>Whether <paramref name="data"/> is a filled icon (as opposed to a stroke icon).</summary>
    public static bool IsFilled(string data) => Filled.Contains(data);
}
