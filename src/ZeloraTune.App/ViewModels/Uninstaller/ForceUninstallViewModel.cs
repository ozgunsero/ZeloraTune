// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels.RegistryCare;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.App.ViewModels.Uninstaller;

public enum ForceUninstallStep
{
    Intro,
    Analyzing,
    Review,
    Removing,
    Done,
}

/// <summary>Services the force-uninstall wizard needs (kept together so the page can create wizards cheaply).</summary>
public sealed record ForceUninstallServices(
    IPlatformUninstaller Uninstaller,
    IPlatformForceUninstaller ForceUninstaller,
    ISafetyEngine Safety,
    IPlatformFileOperations Files,
    IPlatformRegistryBrowser Registry,
    IExclusionPolicy Exclusions,
    IDialogService Dialogs,
    IShellService Shell,
    ICleanupHistory History,
    RestartBannerViewModel? Restart = null);

/// <summary>
/// Removes a program whose uninstaller is missing or fails, step by step:
/// <list type="number">
/// <item><b>Intro</b> — optionally try the program's own uninstaller first.</item>
/// <item><b>Analysis</b> — deep scan: registration, Windows Installer records, registry keys and values, files,
/// services, scheduled tasks, firewall rules, running processes.</item>
/// <item><b>Review</b> — registry keys (with their contents), files and other items on separate tabs; nothing is
/// removed that the user did not leave ticked. Low-confidence matches start unticked.</item>
/// <item><b>Removal</b> — restore point, end processes, back up everything, delete (restorable from Backups).</item>
/// <item><b>Result</b> — what was removed, what was not and why; locked files can be deleted at the next restart.</item>
/// </list>
/// </summary>
public sealed partial class ForceUninstallViewModel : ObservableObject, IDisposable
{
    public const int RegistryTab = 0;
    public const int FilesTab = 1;
    public const int OtherTab = 2;

    private static readonly TimeSpan UninstallerTimeout = TimeSpan.FromMinutes(10);

    private readonly InstalledApp _app;
    private readonly ForceUninstallServices _services;
    private readonly ILocalizationService _localization;
    private readonly bool _silent;
    private readonly Action<bool> _closed;
    private readonly List<string> _rebootCandidates = [];
    private LocalizedMessage? _result;
    private bool _registrationRemoved;
    private CancellationTokenSource? _analysis;

    public ForceUninstallViewModel(InstalledApp app, ForceUninstallServices services, ILocalizationService localization, bool silent, Action<bool> closed)
    {
        _app = app;
        _services = services;
        _localization = localization;
        _silent = silent;
        _closed = closed;
        Preview = new RegistryPreviewViewModel(services.Registry, localization);
        CanRunUninstaller = app.Kind == AppPackageKind.Msix
            || app.PlatformData.ContainsKey("UninstallString") || app.PlatformData.ContainsKey("QuietUninstallString") || app.PlatformData.ContainsKey("ProductCode")
            || (app.PlatformData.TryGetValue("Manager", out var manager) && manager != "appimage"); // Linux package managers, Flatpak, Snap
        RunUninstallerFirst = CanRunUninstaller;
        Filter = new FilterViewModel(new FilterSpec
        {
            Size = true,
            CheckState = true,
            ChipGroups = [new("Filter.Group.Confidence", [.. Enum.GetValues<LeftoverConfidence>().Reverse().Select(c => new FilterChipSpec(c.ToString(), $"Uninstaller.Confidence.{c}"))])],
            Sorts = [new("confidence", "Filter.Sort.Confidence"), new("location", "Filter.Sort.Location"), new("size", "Filter.Sort.Size")],
        }, localization);
        Filter.Changed += (_, _) => ApplyFilter();
    }

    /// <summary>One filter for the three review tabs: search, size, confidence, ticked; sort order.</summary>
    public FilterViewModel Filter { get; }

    public ObservableCollection<ForceItemViewModel> VisibleRegistryItems { get; } = [];

    public ObservableCollection<ForceItemViewModel> VisibleFileItems { get; } = [];

    public ObservableCollection<ForceItemViewModel> VisibleOtherItems { get; } = [];

    private void ApplyFilter()
    {
        static FilterItem Describe(ForceItemViewModel i) =>
            new($"{i.Location} {i.ReasonText} {i.KindText}", i.Leftover.SizeBytes > 0 ? i.Leftover.SizeBytes : null, null, [i.Leftover.Confidence.ToString()], i.IsChecked);
        static IComparable? Key(ForceItemViewModel i, string sort) => sort switch
        {
            "location" => i.Location,
            "size" => i.Leftover.SizeBytes,
            _ => (int)i.Leftover.Confidence,
        };

        Filter.ApplyTo(VisibleRegistryItems, RegistryItems, Describe, Key);
        Filter.ApplyTo(VisibleFileItems, FileItems, Describe, Key);
        Filter.ApplyTo(VisibleOtherItems, OtherItems, Describe, Key);
        Filter.SetCounts(VisibleRegistryItems.Count + VisibleFileItems.Count + VisibleOtherItems.Count, RegistryItems.Count + FileItems.Count + OtherItems.Count);
    }

    public string AppName => _app.DisplayName;

    public string Title => _localization.Format("Force.Title", AppName);

    public RegistryPreviewViewModel Preview { get; }

    public ObservableCollection<ForceItemViewModel> RegistryItems { get; } = [];

    public ObservableCollection<ForceItemViewModel> FileItems { get; } = [];

    public ObservableCollection<ForceItemViewModel> OtherItems { get; } = [];

    public ObservableCollection<RunningProcessInfo> Processes { get; } = [];

    public ObservableCollection<string> Problems { get; } = [];

    public bool CanRunUninstaller { get; }

    [ObservableProperty]
    public partial bool RunUninstallerFirst { get; set; }

    [ObservableProperty]
    public partial bool EndProcesses { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIntro), nameof(IsWorking), nameof(IsAnalyzing), nameof(IsReview), nameof(IsDone))]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    public partial ForceUninstallStep Step { get; private set; }

    [ObservableProperty]
    public partial int SelectedTab { get; set; }

    [ObservableProperty]
    public partial ForceItemViewModel? SelectedRegistryItem { get; set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    [ObservableProperty]
    public partial bool RebootScheduled { get; private set; }

    public bool IsIntro => Step == ForceUninstallStep.Intro;

    public bool IsWorking => Step is ForceUninstallStep.Analyzing or ForceUninstallStep.Removing;

    public bool IsAnalyzing => Step == ForceUninstallStep.Analyzing;

    public bool IsReview => Step == ForceUninstallStep.Review;

    public bool IsDone => Step == ForceUninstallStep.Done;

    public bool HasProcesses => Processes.Count > 0;

    public bool HasProblems => Problems.Count > 0;

    public bool CanScheduleReboot => _rebootCandidates.Count > 0 && !RebootScheduled;

    public string RegistryTabText => _localization.Format("Force.Tab.Registry", RegistryItems.Count);

    public string FilesTabText => _localization.Format("Force.Tab.Files", FileItems.Count);

    public string OtherTabText => _localization.Format("Force.Tab.Other", OtherItems.Count);

    public string ReviewSummary => _localization.Format(
        "Force.ReviewSummary", RegistryItems.Count, FileItems.Count, _localization.FormatBytes(FileItems.Sum(i => i.Leftover.SizeBytes)), OtherItems.Count);

    public string SelectionText
    {
        get
        {
            var all = All().Where(i => i.IsChecked).ToList();
            return _localization.Format("Force.Selected", all.Count, _localization.FormatBytes(all.Sum(i => i.Leftover.SizeBytes)));
        }
    }

    public string ProcessesText => _localization.Format("Force.Processes", string.Join(", ", Processes.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase)));

    public string? ResultText => _result is null ? null : _localization.Render(_result);

    public string ResultTitle => _localization[_registrationRemoved ? "Force.DoneTitle" : "Force.DonePartialTitle"];

    public bool Succeeded => _registrationRemoved;

    public string? RebootText => RebootScheduled ? _localization.Format("Force.RebootScheduled", _rebootCandidates.Count) : null;

    [RelayCommand]
    private async Task StartAsync()
    {
        _analysis = new CancellationTokenSource();
        var token = _analysis.Token;
        Step = ForceUninstallStep.Analyzing;
        var progress = new Progress<OperationProgress>(p => ProgressText = _localization.Format(p.StageKey, p.CurrentItem));
        try
        {
            if (RunUninstallerFirst)
            {
                ProgressText = _localization["Force.RunningUninstaller"];
                var result = await _services.Uninstaller.UninstallAsync(_app, new UninstallOptions(_silent, ForceRemoval: true, ScanLeftoversAfterwards: false, UninstallerTimeout), progress, token);
                _registrationRemoved = result.RegistrationRemoved;
            }

            ProgressText = _localization["Force.Analyzing"];
            var analysis = await _services.ForceUninstaller.AnalyzeAsync(_app, _services.Exclusions, progress, token);
            Load(analysis);
            if (All().Any() || Processes.Count > 0)
            {
                Step = ForceUninstallStep.Review;
                SelectedTab = RegistryItems.Count > 0 ? RegistryTab : FileItems.Count > 0 ? FilesTab : OtherTab;
                SelectedRegistryItem = RegistryItems.FirstOrDefault();
            }
            else
            {
                Finish(new LocalizedMessage(_registrationRemoved ? "Force.NothingLeft" : "Force.NothingFound"), _registrationRemoved);
            }
        }
        catch (OperationCanceledException)
        {
            Step = ForceUninstallStep.Intro;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or System.Security.SecurityException)
        {
            Finish(new LocalizedMessage("Common.ErrorDetail", ex.Message), false);
        }
        finally
        {
            ProgressText = null;
            _analysis.Dispose();
            _analysis = null;
        }
    }

    [RelayCommand]
    private void CancelAnalysis() => _analysis?.Cancel();

    [RelayCommand]
    private void SelectRecommended() => SetChecks(i => i.Leftover.Confidence != LeftoverConfidence.Low);

    [RelayCommand]
    private void SelectAll() => SetChecks(_ => true);

    [RelayCommand]
    private void SelectNone() => SetChecks(_ => false);

    private bool CanRemove() => Step == ForceUninstallStep.Review && (All().Any(i => i.IsChecked) || (EndProcesses && Processes.Count > 0));

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private async Task RemoveAsync()
    {
        var marked = All().Where(i => i.IsChecked).ToList();
        if (!await _services.Dialogs.ConfirmAsync(_localization["Force.Remove"], _localization.Format("Force.Confirm", AppName, marked.Count)))
            return;

        Step = ForceUninstallStep.Removing;
        var progress = new Progress<OperationProgress>(p => ProgressText = _localization.Format(p.StageKey, p.CurrentItem));
        try
        {
            ProgressText = _localization["Progress.Stage.CreatingRestorePoint"];
            await _services.Safety.PrepareAsync(SafetyOperation.ForceUninstall, _localization.Format("Uninstaller.RestorePointDescription", 1));

            if (EndProcesses && Processes.Count > 0)
            {
                ProgressText = _localization["Force.EndingProcesses"];
                foreach (var failed in (await _services.ForceUninstaller.EndProcessesAsync(Processes.ToArray()))
                             .Where(r => r.Outcome is not (ItemOutcome.Succeeded or ItemOutcome.NotFound)))
                    Problems.Add(_localization.Format("Force.ProcessNotEnded", failed.Target));
            }

            // Services and tasks first (they hold files open), then files, then the registry.
            var artifacts = ArtifactSet.WithoutNested(marked.Select(i => i.Leftover.Artifact)).OrderBy(Order).ToArray();
            var (_, result) = await _services.Safety.QuarantineAndDeleteAsync(
                SafetyOperation.ForceUninstall, _localization.Format("Force.BackupDescription", AppName), artifacts, progress);

            var succeeded = result.Items.Where(i => i.Outcome is ItemOutcome.Succeeded or ItemOutcome.NotFound or ItemOutcome.ScheduledForReboot)
                .Select(i => i.Target).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (result.Count(ItemOutcome.ScheduledForReboot) > 0)
                _services.Restart?.Request(RestartReason.PendingDeletes);
            if (artifacts.Any(a => a.Kind == ArtifactKind.Service && succeeded.Contains(a.Location)))
                _services.Restart?.Request(RestartReason.Uninstall); // a deleted service goes away only after a restart
            foreach (var item in result.Items.Where(i => !succeeded.Contains(i.Target)))
            {
                var artifact = artifacts.FirstOrDefault(a => string.Equals(a.Location, item.Target, StringComparison.OrdinalIgnoreCase) || a.ToString() == item.Target);
                var where = artifact is null ? item.Target : artifact.ValueName is { } value ? $@"{artifact.Location}\{value}" : artifact.Location;
                var why = item.Message is { } message ? _localization.Render(message) : _localization[$"Force.Outcome.{item.Outcome}"];
                Problems.Add($"{where} — {why}");
                if (artifact is { Kind: ArtifactKind.File or ArtifactKind.Directory } && item.Outcome is ItemOutcome.Locked or ItemOutcome.AccessDenied or ItemOutcome.Failed
                    && item.Message?.Key is not ("Safety.BackupFailed" or "Safety.Excluded"))
                    _rebootCandidates.Add(artifact.Location);
            }

            var registration = _services.Uninstaller.GetRegistrationArtifacts(_app);
            _registrationRemoved |= registration.Count > 0 && registration.All(r => succeeded.Contains(r.Location));
            var removed = marked.Where(i => succeeded.Contains(i.Leftover.Artifact.Location) || succeeded.Contains(i.Leftover.Artifact.ToString())).ToList();
            var bytes = removed.Sum(i => i.Leftover.SizeBytes);
            await _services.History.RecordAsync(new CleanupRecord(DateTimeOffset.UtcNow, CleanupSource.Uninstaller, bytes, removed.Count, result.Items.Count - succeeded.Count));

            Finish(Problems.Count > 0 ? new LocalizedMessage("Force.DonePartial", removed.Count, Problems.Count)
                : bytes > 0 ? new LocalizedMessage("Force.Done", removed.Count, _localization.FormatBytes(bytes))
                : new LocalizedMessage("Force.DoneCount", removed.Count), _registrationRemoved);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or System.Security.SecurityException)
        {
            Finish(new LocalizedMessage("Common.ErrorDetail", ex.Message), _registrationRemoved);
        }
        finally
        {
            ProgressText = null;
        }
    }

    [RelayCommand]
    private async Task ScheduleRebootAsync()
    {
        var result = await _services.Files.DeleteAsync(new DeletionRequest(_rebootCandidates.ToArray(), DeletionMethod.Permanent, LockedFilePolicy.ScheduleDeleteOnReboot));
        RebootScheduled = result.Items.Any(i => i.Outcome is ItemOutcome.ScheduledForReboot or ItemOutcome.Succeeded);
        if (RebootScheduled)
            _services.Restart?.Request(RestartReason.PendingDeletes);
        OnPropertyChanged(nameof(CanScheduleReboot));
        OnPropertyChanged(nameof(RebootText));
    }

    [RelayCommand]
    private void Reveal(string? path)
    {
        if (!string.IsNullOrEmpty(path) && (File.Exists(path) || Directory.Exists(path)))
            _services.Shell.Reveal(path);
    }

    [RelayCommand]
    private void Close()
    {
        _analysis?.Cancel();
        _closed(_registrationRemoved);
    }

    partial void OnSelectedRegistryItemChanged(ForceItemViewModel? value) => Preview.Show(value?.Leftover.Artifact);

    partial void OnEndProcessesChanged(bool value) => RemoveCommand.NotifyCanExecuteChanged();

    private void Load(ForceUninstallAnalysis analysis)
    {
        foreach (var process in analysis.Processes)
            Processes.Add(process);
        foreach (var leftover in analysis.Items)
        {
            var item = new ForceItemViewModel(leftover, _localization, OnItemChanged);
            (leftover.Artifact.Kind switch
            {
                ArtifactKind.RegistryKey or ArtifactKind.RegistryValue => RegistryItems,
                ArtifactKind.File or ArtifactKind.Directory => FileItems,
                _ => OtherItems,
            }).Add(item);
        }

        RaiseLists();
    }

    private void Finish(LocalizedMessage result, bool registrationRemoved)
    {
        _result = result;
        _registrationRemoved = registrationRemoved;
        Step = ForceUninstallStep.Done;
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(ResultTitle));
        OnPropertyChanged(nameof(Succeeded));
        OnPropertyChanged(nameof(HasProblems));
        OnPropertyChanged(nameof(CanScheduleReboot));
    }

    private static int Order(ArtifactReference artifact) => artifact.Kind switch
    {
        ArtifactKind.Service => 0,
        ArtifactKind.ScheduledTask => 1,
        ArtifactKind.StartupEntry => 2,
        ArtifactKind.FirewallRule => 3,
        ArtifactKind.File => 4,
        ArtifactKind.Directory => 5,
        ArtifactKind.RegistryValue => 6,
        _ => 7,
    };

    private IEnumerable<ForceItemViewModel> All() => RegistryItems.Concat(FileItems).Concat(OtherItems);

    /// <summary>The rows the current tab shows (the selection buttons act on what the user sees).</summary>
    private ObservableCollection<ForceItemViewModel> CurrentTab() => SelectedTab switch
    {
        RegistryTab => VisibleRegistryItems,
        FilesTab => VisibleFileItems,
        _ => VisibleOtherItems,
    };

    private void SetChecks(Func<ForceItemViewModel, bool> rule)
    {
        foreach (var item in CurrentTab())
            item.SetCheckedSilently(rule(item));
        OnItemChanged();
    }

    private void OnItemChanged()
    {
        OnPropertyChanged(nameof(SelectionText));
        RemoveCommand.NotifyCanExecuteChanged();
    }

    private void RaiseLists()
    {
        OnPropertyChanged(nameof(RegistryTabText));
        OnPropertyChanged(nameof(FilesTabText));
        OnPropertyChanged(nameof(OtherTabText));
        OnPropertyChanged(nameof(ReviewSummary));
        OnPropertyChanged(nameof(HasProcesses));
        OnPropertyChanged(nameof(ProcessesText));
        ApplyFilter();
        OnItemChanged();
    }

    public void Refresh()
    {
        Filter.Refresh();
        OnPropertyChanged(string.Empty);
        foreach (var item in All())
            item.Refresh();
        Preview.Refresh();
    }

    public void Dispose() => _analysis?.Dispose();
}

/// <summary>One registry key/value, file, folder, service, task or rule in the review lists.</summary>
public sealed partial class ForceItemViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Action _changed;
    private bool _isChecked;

    public ForceItemViewModel(Leftover leftover, ILocalizationService localization, Action changed)
    {
        Leftover = leftover;
        _localization = localization;
        _changed = changed;
        _isChecked = leftover.Confidence != LeftoverConfidence.Low;
    }

    public Leftover Leftover { get; }

    public string Location => Leftover.Artifact.ValueName is { } value ? $@"{Leftover.Artifact.Location}\{value}" : Leftover.Artifact.Location;

    /// <summary>For registry items: the hive ("HKLM"/"HKCU") as a badge.</summary>
    public string Hive => Leftover.Artifact.Location.Split('\\')[0].ToUpperInvariant() switch
    {
        "HKEY_LOCAL_MACHINE" => "HKLM",
        "HKEY_CURRENT_USER" => "HKCU",
        var other => other,
    };

    public string KindText => _localization[$"Uninstaller.ArtifactKind.{Leftover.Artifact.Kind}"];

    public string ReasonText => _localization.Render(Leftover.MatchReason);

    public string ConfidenceText => _localization[$"Uninstaller.Confidence.{Leftover.Confidence}"];

    public bool IsHighConfidence => Leftover.Confidence == LeftoverConfidence.High;

    public bool IsLowConfidence => Leftover.Confidence == LeftoverConfidence.Low;

    public bool IsPath => Leftover.Artifact.Kind is ArtifactKind.File or ArtifactKind.Directory;

    public string SizeText => Leftover.SizeBytes > 0 ? _localization.FormatBytes(Leftover.SizeBytes) : string.Empty;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (SetProperty(ref _isChecked, value))
                _changed();
        }
    }

    public void SetCheckedSilently(bool value)
    {
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}
