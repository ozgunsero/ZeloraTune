// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.Platform.Linux.RegistryCare;

/// <summary>
/// Linux has no registry: configuration lives in plain files, which the junk cleaner and leftover scanner already
/// cover. No categories means the shell hides the Registry page.
/// </summary>
public sealed class NoRegistryCleaner : IPlatformRegistryCleaner
{
    public IReadOnlyList<RegistryCategoryInfo> Categories => [];

    public Task<IReadOnlyList<RegistryIssue>> ScanAsync(
        IReadOnlySet<RegistryIssueCategory> categories,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RegistryIssue>>([]);
}

/// <summary>Registry previews never occur on Linux (no artifact is ever a registry key).</summary>
public sealed class NoRegistryBrowser : IPlatformRegistryBrowser
{
    public RegistryKeyPreview Preview(string keyPath, int maxValues = 64) => new(keyPath, false, 0, [], false);

    public bool OpenInEditor(string keyPath) => false;
}
