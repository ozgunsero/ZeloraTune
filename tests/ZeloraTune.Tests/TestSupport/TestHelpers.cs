// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using ZeloraTune.Core.Localization;
using ZeloraTune.Infrastructure.Common;
using ZeloraTune.Infrastructure.Localization;
using ZeloraTune.Infrastructure.Settings;
using ZeloraTune.Infrastructure.Threading;

namespace ZeloraTune.Tests.TestSupport;

/// <summary>Self-deleting temporary directory.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ZeloraTune.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        // Link-safe: junctions created by tests are removed as links, never followed.
        ZeloraTune.Core.Common.FileSystemUtilities.DeleteDirectory(Path);
    }
}

/// <summary>In-memory locale source: culture name → JSON text.</summary>
internal sealed class InMemoryLocaleSource : ILocaleSource
{
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);

    public int LoadCount { get; private set; }

    public event EventHandler? Changed;

    public InMemoryLocaleSource Add(string culture, string json)
    {
        _files[culture] = json;
        return this;
    }

    public void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    public Task<IReadOnlyList<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LanguageInfo>>(_files.Keys.Select(Parse).Select(d => d.Language).ToList());

    public Task<LocaleDocument?> LoadAsync(string cultureName, CancellationToken cancellationToken = default)
    {
        LoadCount++;
        return Task.FromResult(_files.ContainsKey(cultureName) ? Parse(cultureName) : null);
    }

    private LocaleDocument Parse(string culture) => LocaleJsonParser.Parse(Encoding.UTF8.GetBytes(_files[culture]), culture);
}

internal static class TestFactory
{
    public static LocalizationService CreateLocalization(ILocaleSource source, string defaultCulture = "en-US") =>
        new(source, ImmediateUiDispatcher.Instance, NullLogger<LocalizationService>.Instance, new LocalizationOptions
        {
            DefaultCulture = defaultCulture,
            ApplyToThreadCulture = false,
        });

    public static JsonSettingsService CreateSettings(TempDirectory dir, TimeProvider? time = null) =>
        new(
            new DefaultAppPaths(dir.Combine("roaming"), dir.Combine("local"), dir.Combine("locales")),
            ImmediateUiDispatcher.Instance,
            time ?? TimeProvider.System,
            NullLogger<JsonSettingsService>.Instance);
}

/// <summary>Deterministic clock for retention/expiry tests.</summary>
internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}
