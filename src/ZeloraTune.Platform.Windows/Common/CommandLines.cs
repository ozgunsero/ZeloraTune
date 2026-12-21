// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Text;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>Extracts the program path from command lines as found in Run keys, services and uninstall entries.</summary>
internal static class CommandLines
{
    private static readonly string[] ExecutableExtensions = [".exe", ".com", ".bat", ".cmd", ".dll", ".msc", ".scr", ".ps1", ".vbs"];

    /// <summary>
    /// <c>"C:\Program Files\A\a.exe" /min</c> → <c>C:\Program Files\A\a.exe</c>;
    /// <c>C:\Program Files\A\a.exe -x</c> (unquoted, with spaces) is resolved by probing the file system;
    /// <c>rundll32.exe C:\x\y.dll,Entry</c> → the DLL (that is what identifies the publisher).
    /// </summary>
    public static (string? Executable, string Arguments) Split(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return (null, string.Empty);

        var text = Environment.ExpandEnvironmentVariables(commandLine.Trim());
        string? exe;
        string rest;

        if (text.StartsWith('"'))
        {
            var close = text.IndexOf('"', 1);
            exe = close > 1 ? text[1..close] : text.Trim('"');
            rest = close > 1 ? text[(close + 1)..].Trim() : string.Empty;
        }
        else
        {
            (exe, rest) = ProbeUnquoted(text);
        }

        if (exe is not null && Path.GetFileName(exe).StartsWith("rundll32", StringComparison.OrdinalIgnoreCase))
        {
            var dll = rest.Split(',')[0].Trim().Trim('"');
            if (dll.Length > 0)
                return (ResolveSystemRelative(dll), rest);
        }

        return (exe is null ? null : ResolveSystemRelative(exe), rest);
    }

    private static (string? Exe, string Remainder) ProbeUnquoted(string text)
    {
        // Grow the candidate token by token until it names an existing file or ends in an executable extension.
        var parts = text.Split(' ');
        for (var i = 1; i <= parts.Length; i++)
        {
            var candidate = string.Join(' ', parts.Take(i));
            if (ExecutableExtensions.Any(e => candidate.EndsWith(e, StringComparison.OrdinalIgnoreCase)) || File.Exists(candidate))
                return (candidate, string.Join(' ', parts.Skip(i)));
        }

        return (parts[0], string.Join(' ', parts.Skip(1)));
    }

    /// <summary>"svchost.exe" / "\SystemRoot\System32\x.sys" style paths → absolute paths.</summary>
    private static string ResolveSystemRelative(string path)
    {
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path[@"\SystemRoot\".Length..]);
        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
            return path[4..];
        if (!Path.IsPathFullyQualified(path))
        {
            var inSystem = Path.Combine(Environment.SystemDirectory, path);
            if (File.Exists(inSystem))
                return inSystem;
        }

        return path;
    }
}

/// <summary>
/// Minimal reader for Windows shortcut (.lnk) files per [MS-SHLLINK]: link target (LinkInfo local base path)
/// and command-line arguments. No COM, no shell — safe to call on untrusted files.
/// </summary>
internal static class ShellLink
{
    private const uint HasLinkTargetIdList = 0x01;
    private const uint HasLinkInfo = 0x02;
    private const uint HasName = 0x04;
    private const uint HasRelativePath = 0x08;
    private const uint HasWorkingDir = 0x10;
    private const uint HasArguments = 0x20;
    private const uint IsUnicode = 0x80;

    public static (string? Target, string Arguments) Read(string lnkPath)
    {
        try
        {
            var data = File.ReadAllBytes(lnkPath);
            if (data.Length < 0x4C || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0x4C)
                return (null, string.Empty);

            var flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x14));
            var offset = 0x4C;
            if ((flags & HasLinkTargetIdList) != 0)
                offset += 2 + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));

            string? target = null;
            if ((flags & HasLinkInfo) != 0)
            {
                var info = data.AsSpan(offset);
                var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(info);
                var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(info[4..]);
                var infoFlags = BinaryPrimitives.ReadUInt32LittleEndian(info[8..]);
                if ((infoFlags & 1) != 0)
                {
                    if (headerSize >= 0x24)
                    {
                        var unicodeBase = (int)BinaryPrimitives.ReadUInt32LittleEndian(info[28..]);
                        var unicodeSuffix = (int)BinaryPrimitives.ReadUInt32LittleEndian(info[32..]);
                        target = ReadWide(info, unicodeBase) + (unicodeSuffix > 0 ? ReadWide(info, unicodeSuffix) : string.Empty);
                    }
                    else
                    {
                        var ansiBase = (int)BinaryPrimitives.ReadUInt32LittleEndian(info[16..]);
                        var ansiSuffix = (int)BinaryPrimitives.ReadUInt32LittleEndian(info[24..]);
                        target = ReadAnsi(info, ansiBase) + ReadAnsi(info, ansiSuffix);
                    }
                }

                offset += size;
            }

            var unicode = (flags & IsUnicode) != 0;
            string? relative = null;
            var arguments = string.Empty;
            foreach (var (flag, assign) in new (uint, Action<string>)[]
                     {
                         (HasName, _ => { }),
                         (HasRelativePath, s => relative = s),
                         (HasWorkingDir, _ => { }),
                         (HasArguments, s => arguments = s),
                     })
            {
                if ((flags & flag) == 0)
                    continue;
                var count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
                offset += 2;
                var bytes = unicode ? count * 2 : count;
                assign(unicode ? Encoding.Unicode.GetString(data, offset, bytes) : Encoding.Latin1.GetString(data, offset, bytes));
                offset += bytes;
            }

            if (string.IsNullOrEmpty(target) && relative is not null)
                target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(lnkPath)!, relative));

            return (string.IsNullOrEmpty(target) ? null : target, arguments);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or IndexOutOfRangeException)
        {
            return (null, string.Empty);
        }
    }

    private static string ReadWide(ReadOnlySpan<byte> span, int offset)
    {
        if (offset <= 0 || offset >= span.Length)
            return string.Empty;
        var slice = span[offset..];
        var end = 0;
        while (end + 1 < slice.Length && (slice[end] != 0 || slice[end + 1] != 0))
            end += 2;
        return Encoding.Unicode.GetString(slice[..end]);
    }

    private static string ReadAnsi(ReadOnlySpan<byte> span, int offset)
    {
        if (offset <= 0 || offset >= span.Length)
            return string.Empty;
        var slice = span[offset..];
        var end = slice.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? slice : slice[..end]);
    }
}
