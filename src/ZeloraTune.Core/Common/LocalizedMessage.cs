// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

namespace ZeloraTune.Core.Common;

/// <summary>
/// A user-facing message expressed as a localization key plus format arguments instead of a rendered string.
/// Services return these so the UI can re-render every status line, warning and notification
/// instantly when the language changes (hot-reload), without the service knowing about cultures.
/// </summary>
public sealed class LocalizedMessage : IEquatable<LocalizedMessage>
{
    public LocalizedMessage(string key, params object?[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Key = key;
        Args = args ?? [];
    }

    public string Key { get; }

    public IReadOnlyList<object?> Args { get; }

    public bool Equals(LocalizedMessage? other) =>
        other is not null && Key == other.Key && Args.SequenceEqual(other.Args);

    public override bool Equals(object? obj) => Equals(obj as LocalizedMessage);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Key, StringComparer.Ordinal);
        foreach (var arg in Args)
            hash.Add(arg);
        return hash.ToHashCode();
    }

    public override string ToString() => Args.Count == 0 ? Key : $"{Key}({string.Join(", ", Args)})";
}

/// <summary>A byte count inside a <see cref="LocalizedMessage"/>: rendered with the active language's units ("4,2 GB").</summary>
public readonly record struct ByteSize(long Bytes);
