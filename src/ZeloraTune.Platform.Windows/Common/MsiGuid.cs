// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text;

namespace ZeloraTune.Platform.Windows.Common;

/// <summary>
/// Windows Installer stores product codes "packed" in its registry data:
/// <c>{AC76BA86-7AD7-1033-7B44-AC0F074E4100}</c> → <c>68AB67CA7DA73301B744CAF070E41400</c>
/// (first three groups reversed, the remaining bytes with their two hex digits swapped).
/// </summary>
internal static class MsiGuid
{
    public static string? Pack(string? productCode)
    {
        if (!Guid.TryParse(productCode, out var guid))
            return null;
        var hex = guid.ToString("N").ToUpperInvariant();
        var packed = new StringBuilder(32);
        packed.Append(Reverse(hex[..8])).Append(Reverse(hex[8..12])).Append(Reverse(hex[12..16]));
        for (var i = 16; i < 32; i += 2)
            packed.Append(hex[i + 1]).Append(hex[i]);
        return packed.ToString();
    }

    private static string Reverse(string text)
    {
        var chars = text.ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }
}
