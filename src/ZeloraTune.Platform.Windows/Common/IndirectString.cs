// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>Resolves "@%SystemRoot%\system32\x.dll,-123" and "@{Package?ms-resource://…}" strings to display text.</summary>
internal static partial class IndirectString
{
    public static unsafe string? Resolve(string source)
    {
        const int capacity = 1024;
        var buffer = stackalloc char[capacity];
        return SHLoadIndirectString(source, buffer, capacity, 0) == 0 ? new string(buffer) : null;
    }

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int SHLoadIndirectString(string source, char* output, int capacity, nint reserved);
}
