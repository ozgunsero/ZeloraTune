// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.ViewModels;

/// <summary>Why a restart is needed; each value is shown as <c>Restart.Reason.{value}</c>.</summary>
public enum RestartReason
{
    /// <summary>Policies or services were changed (debloat tweaks, hidden startup services).</summary>
    SystemSettings,

    /// <summary>Locked files are deleted at the next restart.</summary>
    PendingDeletes,

    /// <summary>An uninstaller asked for a restart.</summary>
    Uninstall,

    /// <summary>Restored items take effect after a restart.</summary>
    Restore,

    /// <summary>A disk check and bad sector repair runs at the next start.</summary>
    DiskCheck,
}

/// <summary>
/// The shell-wide "restart needed" banner. Pages call <see cref="Request"/> after a system-wide change; the banner
/// offers a restart with a countdown that can be cancelled. The request survives closing the app (a small file in the
/// data folder, tied to the current boot) and disappears by itself after the restart.
/// </summary>
public sealed partial class RestartBannerViewModel : LocalizedViewModelBase
{
    /// <summary>Time to save work; Windows shows its own notice and <c>shutdown /a</c> can still cancel.</summary>
    public static readonly TimeSpan Countdown = TimeSpan.FromSeconds(30);

    private const string FileName = "restart-required.txt";

    private readonly IPlatformRestart _restart;
    private readonly IDialogService _dialogs;
    private readonly string _file;
    private readonly HashSet<RestartReason> _reasons = [];
    private CancellationTokenSource? _countdown;
    private LocalizedMessage? _status;

    public RestartBannerViewModel(IPlatformRestart restart, IDialogService dialogs, IAppPaths paths, ILocalizationService localization)
        : base(localization)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _restart = restart;
        _dialogs = dialogs;
        _file = Path.Combine(paths.DataDirectory, FileName);
        Load();
    }

    public IReadOnlyCollection<RestartReason> Reasons => _reasons;

    /// <summary>A restart is needed and the banner was not put off for this session.</summary>
    public bool IsVisible => (_reasons.Count > 0 && !IsDismissed) || IsScheduled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible))]
    public partial bool IsDismissed { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible), nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(RestartNowCommand), nameof(CancelCommand))]
    public partial bool IsScheduled { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountdownText))]
    public partial int SecondsLeft { get; private set; }

    public bool IsIdle => !IsScheduled;

    public string ReasonsText => string.Join(" · ", _reasons.Order().Select(r => T($"Restart.Reason.{r}")));

    public string? CountdownText => IsScheduled ? Localization.Format("Restart.Scheduled", SecondsLeft) : null;

    public string? StatusText => _status is null ? null : Localization.Render(_status);

    /// <summary>A page made a change that needs a restart; shows the banner again even if it was put off.</summary>
    public void Request(RestartReason reason)
    {
        var added = _reasons.Add(reason);
        IsDismissed = false;
        if (added)
            Save();
        _status = null;
        RaiseText();
    }

    [RelayCommand]
    private void Later() => IsDismissed = true;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task RestartNowAsync()
    {
        if (!await _dialogs.ConfirmAsync(T("Restart.Now"), Localization.Format("Restart.Confirm", (int)Countdown.TotalSeconds)))
            return;
        if (!await _restart.ScheduleAsync(Countdown, T("Restart.Message")))
        {
            SetStatus(new LocalizedMessage("Restart.Failed"));
            return;
        }

        SetStatus(null);
        IsScheduled = true;
        _countdown = new CancellationTokenSource();
        var token = _countdown.Token;
        try
        {
            for (SecondsLeft = (int)Countdown.TotalSeconds; SecondsLeft > 0; SecondsLeft--)
                await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand(CanExecute = nameof(IsScheduled))]
    private async Task CancelAsync()
    {
        _countdown?.Cancel();
        await _restart.CancelAsync();
        IsScheduled = false;
        SetStatus(new LocalizedMessage("Restart.Cancelled"));
    }

    /// <summary>The reasons recorded during this boot (a file from before the last restart is stale and removed).</summary>
    private void Load()
    {
        try
        {
            if (!File.Exists(_file))
                return;
            var lines = File.ReadAllLines(_file);
            if (lines.Length > 0
                && long.TryParse(lines[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
                && (new DateTimeOffset(ticks, TimeSpan.Zero) - _restart.BootTimeUtc).Duration() < TimeSpan.FromMinutes(2))
            {
                foreach (var line in lines.Skip(1))
                {
                    if (Enum.TryParse<RestartReason>(line, out var reason) && Enum.IsDefined(reason))
                        _reasons.Add(reason);
                }
            }
            else
            {
                File.Delete(_file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllLines(_file, [_restart.BootTimeUtc.UtcTicks.ToString(CultureInfo.InvariantCulture), .. _reasons.Select(r => r.ToString())]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private void RaiseText()
    {
        OnPropertyChanged(nameof(Reasons));
        OnPropertyChanged(nameof(ReasonsText));
        OnPropertyChanged(nameof(IsVisible));
    }

    protected override void OnLanguageChanged()
    {
        RaiseText();
        OnPropertyChanged(nameof(CountdownText));
        OnPropertyChanged(nameof(StatusText));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _countdown?.Dispose();
        base.Dispose(disposing);
    }
}
