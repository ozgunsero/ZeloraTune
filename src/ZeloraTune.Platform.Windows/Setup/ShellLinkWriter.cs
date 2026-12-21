// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace ZeloraTune.Platform.Windows.Setup;

/// <summary>Creates <c>.lnk</c> shortcuts through the shell's <c>IShellLinkW</c> (source-generated COM, trim-safe).</summary>
internal static partial class ShellLinkWriter
{
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly StrategyBasedComWrappers ComWrappers = new();

    public static void Create(string linkPath, string targetPath, string arguments, string description)
    {
        var hr = CoCreateInstance(ClsidShellLink, 0, 1 /* CLSCTX_INPROC_SERVER */, IidShellLinkW, out var unknown);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var link = (IShellLinkW)ComWrappers.GetOrCreateObjectForComInstance(unknown, CreateObjectFlags.UniqueInstance);
            link.SetPath(targetPath);
            link.SetArguments(arguments);
            link.SetWorkingDirectory(Path.GetDirectoryName(targetPath) ?? string.Empty);
            link.SetDescription(description);
            link.SetIconLocation(targetPath, 0);
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
            ((IPersistFile)link).Save(linkPath, true);
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal partial interface IShellLinkW
    {
        void GetPath(nint file, int maxChars, nint findData, uint flags);

        void GetIDList(out nint idList);

        void SetIDList(nint idList);

        void GetDescription(nint name, int maxChars);

        void SetDescription(string name);

        void GetWorkingDirectory(nint directory, int maxChars);

        void SetWorkingDirectory(string directory);

        void GetArguments(nint arguments, int maxChars);

        void SetArguments(string arguments);

        void GetHotkey(out ushort hotkey);

        void SetHotkey(ushort hotkey);

        void GetShowCmd(out int showCommand);

        void SetShowCmd(int showCommand);

        void GetIconLocation(nint iconPath, int maxChars, out int iconIndex);

        void SetIconLocation(string iconPath, int iconIndex);

        void SetRelativePath(string path, uint reserved);

        void Resolve(nint window, uint flags);

        void SetPath(string file);
    }

    /// <summary>IPersistFile (IPersist's GetClassID flattened in, as the generator needs the full vtable).</summary>
    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    internal partial interface IPersistFile
    {
        void GetClassID(out Guid classId);

        [PreserveSig]
        int IsDirty();

        void Load(string fileName, uint mode);

        void Save(string fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);

        void SaveCompleted(string fileName);

        void GetCurFile(out nint fileName);
    }
}
