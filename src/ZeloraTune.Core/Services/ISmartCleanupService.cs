// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using ZeloraTune.Core.Common;
using ZeloraTune.Core.Models;

namespace ZeloraTune.Core.Services;

/// <summary>
/// "Smart cleanup": on-device analysis that suggests (never deletes) pictures and files the user probably does not
/// need — similar photos, blurry photos, screenshots, forgotten downloads and stale build outputs. Nothing leaves the
/// computer.
/// </summary>
public interface ISmartCleanupService
{
    Task<ImageReport> AnalyzeImagesAsync(
        IReadOnlyList<string> roots,
        SmartScanOptions options,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ForgottenItem>> FindForgottenAsync(
        IReadOnlyList<string> roots,
        SmartScanOptions options,
        IExclusionPolicy exclusions,
        IProgress<OperationProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
