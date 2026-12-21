// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>
/// Notification-area icon through <c>Shell_NotifyIcon</c> (version 4) with a hidden window for its callbacks. Unlike a
/// native popup menu, the right-click menu is left to the app (<see cref="RightClick"/>), so it can be drawn in the
/// app's own theme. Must be created and disposed on the UI thread, whose message loop delivers the callbacks.
/// The icon is re-added automatically when Explorer restarts (<c>TaskbarCreated</c>).
/// </summary>
public sealed unsafe partial class NotifyIcon : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 0x51; // WM_APP + n
    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    private const uint NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifShowTip = 0x80;
    private const uint NotifyIconVersion4 = 4;
    private const uint WmContextMenu = 0x007B, WmLButtonUp = 0x0202, NinSelect = 0x0400, NinKeySelect = 0x0401;
    private const int SmCxSmIcon = 49;

    private static readonly Dictionary<nint, NotifyIcon> Instances = [];
    private static readonly uint TaskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private static ushort s_windowClass;

    private readonly nint _window;
    private nint _icon;
    private string _tooltip;
    private bool _disposed;

    /// <param name="icoFile">Contents of a <c>.ico</c> file; the entry closest to the small-icon size is used.</param>
    /// <param name="tooltip">Initial tooltip.</param>
    public NotifyIcon(byte[] icoFile, string tooltip)
    {
        ArgumentNullException.ThrowIfNull(icoFile);
        _tooltip = tooltip;
        _icon = CreateIcon(icoFile, GetSystemMetrics(SmCxSmIcon));
        _window = CreateWindowEx(0, (nint)EnsureWindowClass(), "ZeloraTune.NotifyIcon", 0, 0, 0, 0, 0, 0, 0, GetModuleHandle(null), 0);
        if (_window == 0)
            throw new InvalidOperationException("Could not create the notification icon window.");
        Instances[_window] = this;
        Add();
    }

    /// <summary>Left click or keyboard selection.</summary>
    public event EventHandler? Click;

    /// <summary>Right click (or the context-menu key); carries the screen position in physical pixels.</summary>
    public event EventHandler<(int X, int Y)>? RightClick;

    public string Tooltip
    {
        get => _tooltip;
        set
        {
            _tooltip = value;
            var data = Data(NifTip | NifShowTip);
            Shell_NotifyIcon(NimModify, &data);
        }
    }

    private void Add()
    {
        var data = Data(NifMessage | NifIcon | NifTip | NifShowTip);
        Shell_NotifyIcon(NimAdd, &data);
        data.TimeoutOrVersion = NotifyIconVersion4;
        Shell_NotifyIcon(NimSetVersion, &data);
    }

    private NotifyIconData Data(uint flags)
    {
        var data = new NotifyIconData
        {
            Size = (uint)sizeof(NotifyIconData),
            Window = _window,
            Id = 1,
            Flags = flags,
            CallbackMessage = CallbackMessage,
            Icon = _icon,
        };
        var tip = _tooltip.Length > 127 ? _tooltip[..127] : _tooltip;
        tip.AsSpan().CopyTo(new Span<char>(data.Tip, 128));
        return data;
    }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint window, uint message, nint wParam, nint lParam)
    {
        if (Instances.TryGetValue(window, out var icon))
        {
            if (message == CallbackMessage)
            {
                var notification = (uint)(lParam & 0xFFFF);
                var x = (short)(wParam & 0xFFFF);
                var y = (short)((wParam >> 16) & 0xFFFF);
                if (notification is WmLButtonUp or NinSelect or NinKeySelect)
                    icon.Click?.Invoke(icon, EventArgs.Empty);
                else if (notification == WmContextMenu)
                    icon.RightClick?.Invoke(icon, (x, y));
                return 0;
            }

            if (message == TaskbarCreated && TaskbarCreated != 0)
            {
                icon.Add();
                return 0;
            }
        }

        return DefWindowProc(window, message, wParam, lParam);
    }

    private static ushort EnsureWindowClass()
    {
        if (s_windowClass != 0)
            return s_windowClass;
        fixed (char* name = "ZeloraTune.NotifyIconWindow")
        {
            var windowClass = new WindowClassEx
            {
                Size = (uint)sizeof(WindowClassEx),
                WindowProc = &WindowProc,
                Instance = GetModuleHandle(null),
                ClassName = name,
            };
            s_windowClass = RegisterClassEx(&windowClass);
        }

        return s_windowClass;
    }

    /// <summary>Builds an HICON from the ICO entry nearest to <paramref name="size"/> (PNG or DIB payloads).</summary>
    private static nint CreateIcon(byte[] ico, int size)
    {
        var count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4));
        var best = -1;
        var bestScore = int.MaxValue;
        for (var i = 0; i < count; i++)
        {
            var entry = ico.AsSpan(6 + (i * 16));
            var width = entry[0] == 0 ? 256 : entry[0];
            var score = width >= size ? width - size : (size - width) * 4; // prefer scaling down
            if (score < bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        var chosen = ico.AsSpan(6 + (best * 16));
        var length = BinaryPrimitives.ReadInt32LittleEndian(chosen[8..]);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(chosen[12..]);
        fixed (byte* bits = &ico[offset])
            return CreateIconFromResourceEx(bits, (uint)length, 1, 0x00030000, size, size, 0);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        var data = Data(0);
        Shell_NotifyIcon(NimDelete, &data);
        Instances.Remove(_window);
        DestroyWindow(_window);
        if (_icon != 0)
            DestroyIcon(_icon);
        _icon = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State;
        public uint StateMask;
        public fixed char Info[256];
        public uint TimeoutOrVersion;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClassEx
    {
        public uint Size;
        public uint Style;
        public delegate* unmanaged<nint, uint, nint, nint, nint> WindowProc;
        public int ClassExtra;
        public int WindowExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public char* MenuName;
        public char* ClassName;
        public nint SmallIcon;
    }

    [LibraryImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIcon(uint message, NotifyIconData* data);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW")]
    private static partial ushort RegisterClassEx(WindowClassEx* windowClass);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint exStyle, nint className, string windowName, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProc(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessage(string name);

    [LibraryImport("user32.dll")]
    private static partial nint CreateIconFromResourceEx(byte* bits, uint size, int isIcon, uint version, int width, int height, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string? moduleName);
}
