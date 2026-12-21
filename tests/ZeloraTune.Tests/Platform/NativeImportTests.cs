// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Runtime.InteropServices;
using ZeloraTune.Platform.Windows.Booster;

namespace ZeloraTune.Tests.Platform;

/// <summary>
/// Every P/Invoke resolves to a real export. LibraryImport does not probe for the A/W suffix the way DllImport
/// does, so a missing EntryPoint only fails at the first call (game mode once broke on user32!PostMessage).
/// </summary>
public class NativeImportTests
{
    [Fact]
    public void Every_native_import_names_an_existing_export()
    {
        var missing = new List<string>();
        var checkedCount = 0;
        foreach (var method in typeof(BackgroundApps).Assembly.GetTypes()
                     .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                     .Where(m => m.Attributes.HasFlag(MethodAttributes.PinvokeImpl)))
        {
            var import = method.GetCustomAttribute<DllImportAttribute>();
            if (import is null)
                continue;

            var entry = import.EntryPoint ?? method.Name;
            checkedCount++;
            if (!NativeLibrary.TryLoad(import.Value, typeof(BackgroundApps).Assembly, DllImportSearchPath.System32, out var library)
                || !NativeLibrary.TryGetExport(library, entry, out _))
            {
                missing.Add($"{import.Value}!{entry} ({method.DeclaringType?.Name})");
            }
        }

        Assert.True(checkedCount > 0);
        Assert.Empty(missing);
    }
}
