// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;
using ZeloraTune.Core.Settings;

namespace ZeloraTune.App.ViewModels.Safety;

/// <summary>Backups &amp; restore page: the quarantine vault (one-click restore) and Windows restore points.</summary>
public sealed partial class SafetyViewModel : LocalizedViewModelBase, IActivatable
{
    private const int RestorePointLimit = 8;

    private readonly IQuarantineVault _vault;
    private readonly IPlatformRestorePointService _restorePoints;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly RestartBannerViewModel _restart;
    private readonly IShellService _shell;
    private LocalizedMessage? _status;

    public SafetyViewModel(
        IQuarantineVault vault,
        IPlatformRestorePointService restorePoints,
        ISettingsService settings,
        IDialogService dialogs,
        IShellService shell,
        RestartBannerViewModel restart,
        ILocalizationService localization)
        : base(localization)
    {
        _restart = restart;
        _vault = vault;
        _restorePoints = restorePoints;
        _settings = settings;
        _dialogs = dialogs;
        _shell = shell;
        _settings.SettingsChanged += OnSettingsChanged;
        Filter = new FilterViewModel(new FilterSpec
        {
            Size = true,
            DateLabelKey = "Filter.Date.Created",
            ChipGroups = [new("Filter.Group.Operation", [.. Enum.GetValues<SafetyOperation>().Select(o => new FilterChipSpec(o.ToString(), $"Backups.Operation.{o}"))])],
            Sorts = [new("date", "Filter.Sort.Date"), new("size", "Filter.Sort.Size"), new("operation", "Filter.Sort.Operation")],
        }, localization);
        Filter.Changed += (_, _) => ApplyFilter();
        Entries.CollectionChanged += (_, _) => ApplyFilter();
    }

    /// <summary>Search (description, contents), size, date, operation; sort order.</summary>
    public FilterViewModel Filter { get; }

    public ObservableCollection<QuarantineEntryViewModel> Entries { get; } = [];

    public ObservableCollection<QuarantineEntryViewModel> VisibleEntries { get; } = [];

    private void ApplyFilter() =>
        Filter.ApplyTo(
            VisibleEntries,
            Entries,
            static e => new FilterItem($"{e.Entry.Description} {e.OperationText} {string.Join(' ', e.Entry.Backups.Select(b => b.Artifact.Location))}",
                e.Entry.TotalBytes, e.Entry.CreatedUtc.UtcDateTime, [e.Entry.Operation.ToString()]),
            static (e, sort) => sort switch
            {
                "size" => e.Entry.TotalBytes,
                "operation" => e.OperationText,
                _ => e.Entry.CreatedUtc,
            });

    public ObservableCollection<RestorePointViewModel> RestorePoints { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateRestorePointCommand), nameof(RestoreCommand), nameof(DeleteCommand), nameof(DeleteAllCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    public bool RestorePointsSupported => _restorePoints.IsSupported;

    public bool QuarantineDisabled => !_settings.Current.Safety.QuarantineEnabled;

    public bool HasEntries => Entries.Count > 0;

    public bool HasRestorePoints => RestorePoints.Count > 0;

    public string VaultSummary => Localization.Format("Backups.VaultSummary", Entries.Count, Localization.FormatBytes(Entries.Sum(e => e.Entry.TotalBytes)));

    public string RetentionText => Localization.Format("Backups.Retention", _settings.Current.Safety.QuarantineRetentionDays);

    public string? StatusText => _status is null ? null : Localization.Render(_status);

    public void Activate() => _ = RefreshAsync();

    public void Deactivate()
    {
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var entries = await _vault.ListAsync();
        Entries.Clear();
        foreach (var entry in entries.OrderByDescending(e => e.CreatedUtc))
            Entries.Add(new QuarantineEntryViewModel(entry, Localization));

        var points = await _restorePoints.ListAsync();
        RestorePoints.Clear();
        foreach (var point in points.Take(RestorePointLimit))
            RestorePoints.Add(new RestorePointViewModel(point, Localization));

        RaiseSummary();
    }

    private bool CanRun() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task CreateRestorePointAsync()
    {
        IsBusy = true;
        ProgressText = T("Progress.Stage.CreatingRestorePoint");
        try
        {
            var before = RestorePoints.FirstOrDefault()?.Point.SequenceNumber;
            var result = await _restorePoints.CreateAsync(T("Backups.ManualRestorePoint"));
            await RefreshAsync();

            // Windows silently skips a new point if one was created in the last 24 hours.
            SetStatus(result.Created && RestorePoints.FirstOrDefault()?.Point.SequenceNumber == before && before is not null
                ? new LocalizedMessage("Backups.RestorePointThrottled")
                : result.Message ?? new LocalizedMessage(result.Created ? "Messages.RestorePointCreated" : "Messages.RestorePointFailed", string.Empty));
        }
        finally
        {
            IsBusy = false;
            ProgressText = null;
        }
    }

    [RelayCommand]
    private void OpenSystemRestore() => _shell.OpenSystemRestore();

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task RestoreAsync(QuarantineEntryViewModel? item)
    {
        if (item is null || !await _dialogs.ConfirmAsync(T("Common.Restore"), Localization.Format("Backups.RestoreConfirm", item.Description, item.Entry.Backups.Count)))
            return;

        IsBusy = true;
        ProgressText = T("Backups.Restoring");
        try
        {
            var result = await _vault.RestoreAsync(item.Entry.Id);
            var failed = result.Items.Where(i => i.Outcome is not (ItemOutcome.Succeeded or ItemOutcome.ScheduledForReboot)).ToList();
            if (failed.Count == 0)
            {
                // Everything is back in place: the backup has served its purpose.
                await _vault.DeleteAsync(item.Entry.Id);
                Entries.Remove(item);
                SetStatus(result.Count(ItemOutcome.ScheduledForReboot) > 0 ? new LocalizedMessage("Safety.RebootRequired") : new LocalizedMessage("Messages.QuarantineRestored"));
                if (result.Count(ItemOutcome.ScheduledForReboot) > 0 || item.Entry.Backups.Any(b => b.Artifact.Kind == ArtifactKind.Service))
                    _restart.Request(RestartReason.Restore);
            }
            else
            {
                SetStatus(failed.Count == 1 && failed[0].Message is { } message ? message : new LocalizedMessage("Backups.RestorePartial", result.Items.Count - failed.Count, failed.Count));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or KeyNotFoundException)
        {
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
        finally
        {
            IsBusy = false;
            ProgressText = null;
            RaiseSummary();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task DeleteAsync(QuarantineEntryViewModel? item)
    {
        if (item is null || !await _dialogs.ConfirmAsync(T("Common.Delete"), Localization.Format("Backups.DeleteConfirm", item.Description)))
            return;
        await DeleteEntriesAsync([item]);
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private async Task DeleteAllAsync()
    {
        if (Entries.Count == 0 || !await _dialogs.ConfirmAsync(T("Backups.DeleteAll"), Localization.Format("Backups.DeleteAllConfirm", Entries.Count)))
            return;
        await DeleteEntriesAsync(Entries.ToList());
    }

    private async Task DeleteEntriesAsync(List<QuarantineEntryViewModel> items)
    {
        IsBusy = true;
        try
        {
            foreach (var item in items)
            {
                await _vault.DeleteAsync(item.Entry.Id);
                Entries.Remove(item);
            }

            SetStatus(new LocalizedMessage("Backups.Deleted", items.Count));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException)
        {
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }
        finally
        {
            IsBusy = false;
            RaiseSummary();
        }
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (!e.Changed(SettingsSection.Safety))
            return;
        OnPropertyChanged(nameof(QuarantineDisabled));
        OnPropertyChanged(nameof(RetentionText));
    }

    private void RaiseSummary()
    {
        OnPropertyChanged(nameof(HasEntries));
        OnPropertyChanged(nameof(HasRestorePoints));
        OnPropertyChanged(nameof(VaultSummary));
        DeleteAllCommand.NotifyCanExecuteChanged();
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    protected override void OnLanguageChanged()
    {
        Filter.Refresh();
        foreach (var entry in Entries)
            entry.Refresh();
        foreach (var point in RestorePoints)
            point.Refresh();
        OnPropertyChanged(nameof(VaultSummary));
        OnPropertyChanged(nameof(RetentionText));
        OnPropertyChanged(nameof(StatusText));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _settings.SettingsChanged -= OnSettingsChanged;
        base.Dispose(disposing);
    }
}

public sealed class QuarantineEntryViewModel(QuarantineEntry entry, ILocalizationService localization) : ObservableObject
{
    public QuarantineEntry Entry { get; } = entry;

    public string Description => Entry.Description;

    public string OperationText => localization[$"Backups.Operation.{Entry.Operation}"];

    public string DateText => Entry.CreatedUtc.ToLocalTime().ToString("g", localization.CurrentCulture);

    public string DetailsText => localization.Format("Backups.EntryDetails", Entry.Backups.Count, localization.FormatBytes(Entry.TotalBytes));

    public string ItemsPreview => string.Join(
        Environment.NewLine,
        Entry.Backups.Take(12).Select(b => b.Artifact.ValueName is { } v ? $@"{b.Artifact.Location}\{v}" : b.Artifact.Location)
            .Concat(Entry.Backups.Count > 12 ? [localization.Format("Backups.AndMore", Entry.Backups.Count - 12)] : []));

    public void Refresh() => OnPropertyChanged(string.Empty);
}

public sealed class RestorePointViewModel(RestorePointEntry point, ILocalizationService localization) : ObservableObject
{
    public RestorePointEntry Point { get; } = point;

    public string Description => string.IsNullOrWhiteSpace(Point.Description) ? "—" : Point.Description;

    public string DateText => Point.CreatedUtc.ToLocalTime().ToString("g", localization.CurrentCulture);

    public void Refresh() => OnPropertyChanged(string.Empty);
}
