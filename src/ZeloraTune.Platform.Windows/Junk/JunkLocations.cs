// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Platform.Windows.Junk;

/// <summary>
/// Root folders the junk scanner works from. Resolved from the environment in production; tests point every root at
/// a temporary sandbox so no real data is ever touched.
/// </summary>
/// <param name="UserTemp">%TEMP%.</param>
/// <param name="WindowsDirectory">%WINDIR%.</param>
/// <param name="LocalAppData">%LOCALAPPDATA%.</param>
/// <param name="RoamingAppData">%APPDATA%.</param>
/// <param name="ProgramData">%PROGRAMDATA%.</param>
/// <param name="UserProfile">%USERPROFILE%.</param>
/// <param name="SystemDrive">System drive root.</param>
/// <param name="RecycleBin">The user's Recycle Bin; <c>null</c> (the sandbox) offers no Recycle Bin category.</param>
public sealed record JunkLocations(
    string UserTemp,
    string WindowsDirectory,
    string LocalAppData,
    string RoamingAppData,
    string ProgramData,
    string UserProfile,
    string SystemDrive,
    IRecycleBin? RecycleBin = null)
{
    public static JunkLocations FromEnvironment() => new(
        Path.GetTempPath(),
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\",
        new WindowsRecycleBin());

    /// <summary>Every root under one sandbox folder (for tests); no Recycle Bin.</summary>
    public static JunkLocations Sandbox(string root) => new(
        Path.Combine(root, "Temp"),
        Path.Combine(root, "Windows"),
        Path.Combine(root, "AppData", "Local"),
        Path.Combine(root, "AppData", "Roaming"),
        Path.Combine(root, "ProgramData"),
        Path.Combine(root, "Profile"),
        root);
}
