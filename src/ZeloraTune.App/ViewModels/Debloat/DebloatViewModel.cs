// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Services;
using ZeloraTune.App.ViewModels.Filtering;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;
using ZeloraTune.Core.Services;

namespace ZeloraTune.App.ViewModels.Debloat;

/// <summary>
/// Windows debloat and privacy page. Every switch shows the tweak's live state; flipping it only marks a pending change.
/// "Apply changes" applies and reverts the pending tweaks together, after a restore point and a backup of every
/// registry key and service they modify. Presets only flip switches (and, for Strict, tick apps) — nothing changes
/// until the user confirms.
/// </summary>
public sealed partial class DebloatViewModel : LocalizedViewModelBase, IActivatable
{
    private const int ConfirmListLimit = 14;

    private readonly IDebloatService _debloat;
    private readonly IPlatformStartupManager _startup;
    private readonly ISafetyEngine _safety;
    private readonly IDialogService _dialogs;
    private readonly RestartBannerViewModel _restart;
    private readonly List<DebloatRuleViewModel> _rules;
    private readonly List<AppxPackageViewModel> _apps = [];
    private readonly List<BackgroundItemViewModel> _background = [];
    private LocalizedMessage? _status;
    private LocalizedMessage? _appStatus;
    private bool _loaded;

    public DebloatViewModel(
        IDebloatService debloat,
        IPlatformStartupManager startup,
        ISafetyEngine safety,
        IDialogService dialogs,
        RestartBannerViewModel restart,
        ILocalizationService localization)
        : base(localization)
    {
        _restart = restart;
        _debloat = debloat;
        _startup = startup;
        _safety = safety;
        _dialogs = dialogs;
        _rules = debloat.Rules.Select(r => new DebloatRuleViewModel(r, localization, OnRuleToggled)).ToList();
        PrivacyRules = [.. _rules.Where(r => r.Info.Category == DebloatCategory.Privacy)];
        ModernRules = [.. _rules.Where(r => r.Info.Category == DebloatCategory.ModernFeatures)];
        TweakRules = [.. _rules.Where(r => r.Info.Category == DebloatCategory.SystemTweaks)];
        Presets = [.. Enum.GetValues<DebloatPreset>().Select(p => new DebloatPresetViewModel(p, localization))];
        AppFilter = new FilterViewModel(new FilterSpec
        {
            CheckState = true,
            ChipGroups =
            [
                new("Filter.Group.Category", [.. Enum.GetValues<AppxBloatCategory>().Select(c => new FilterChipSpec(c.ToString(), $"Debloat.Apps.Category.{c}"))]),
            ],
            Sorts = [new("name", "Filter.Sort.Name"), new("category", "Filter.Sort.Category"), new("publisher", "Filter.Sort.Publisher")],
            DefaultDescending = false,
        }, localization);
        AppFilter.Changed += (_, _) => ApplyAppFilter();
        BackgroundFilter = new FilterViewModel(new FilterSpec
        {
            CheckState = true,
            ChipGroups =
            [
                new("Filter.Group.Kind", [.. BackgroundKinds.Select(k => new FilterChipSpec(k.ToString(), $"Performance.LocationKind.{k}"))]),
            ],
            Sorts = [new("name", "Filter.Sort.Name"), new("publisher", "Filter.Sort.Publisher"), new("impact", "Filter.Sort.Impact")],
            DefaultDescending = false,
        }, localization);
        BackgroundFilter.Changed += (_, _) => ApplyBackgroundFilter();
    }

    /// <summary>Auto-starts Task Manager's Startup list does not show: services and boot/logon scheduled tasks.</summary>
    private static readonly StartupLocationKind[] BackgroundKinds = [StartupLocationKind.Service, StartupLocationKind.ScheduledTask];

    /// <summary>Search (name, publisher, command), kind, on/off; sort order.</summary>
    public FilterViewModel BackgroundFilter { get; }

    public ObservableCollection<BackgroundItemViewModel> VisibleBackground { get; } = [];

    public bool HasBackground => _background.Count > 0;

    public bool NoBackground => _loaded && !IsLoading && _background.Count == 0;

    public string BackgroundSummaryText => Localization.Format("Debloat.Background.Summary", _background.Count, _background.Count(b => b.Entry.IsEnabled));

    public IReadOnlyList<DebloatRuleViewModel> PrivacyRules { get; }

    public IReadOnlyList<DebloatRuleViewModel> ModernRules { get; }

    public IReadOnlyList<DebloatRuleViewModel> TweakRules { get; }

    public IReadOnlyList<DebloatPresetViewModel> Presets { get; }

    /// <summary>Search (name, package, publisher), category, ticked; sort order.</summary>
    public FilterViewModel AppFilter { get; }

    public ObservableCollection<AppxPackageViewModel> VisibleApps { get; } = [];

    [ObservableProperty]
    public partial int SelectedTab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(SummaryText))]
    [NotifyCanExecuteChangedFor(nameof(ApplyChangesCommand), nameof(RemoveAppsCommand), nameof(RefreshCommand), nameof(DiscardCommand), nameof(RestartExplorerCommand))]
    public partial bool IsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy))]
    [NotifyCanExecuteChangedFor(nameof(ApplyChangesCommand), nameof(RemoveAppsCommand), nameof(RefreshCommand), nameof(DiscardCommand), nameof(RestartExplorerCommand))]
    public partial bool IsWorking { get; private set; }

    [ObservableProperty]
    public partial string? ProgressText { get; private set; }

    [ObservableProperty]
    public partial double? ProgressPercent { get; private set; }

    /// <summary>A UI tweak was applied; Explorer must restart before it shows.</summary>
    [ObservableProperty]
    public partial bool ExplorerRestartPending { get; private set; }

    /// <summary>Also keep Windows from installing the removed apps for new user accounts.</summary>
    [ObservableProperty]
    public partial bool DeprovisionApps { get; set; } = true;

    public bool IsBusy => IsLoading || IsWorking;

    public bool IsIdle => !IsBusy;

    public bool HasApps => _apps.Count > 0;

    public bool NoApps => _loaded && !IsLoading && _apps.Count == 0;

    public int PendingCount => _rules.Count(r => r.IsPending) + _background.Count(b => b.IsPending);

    public bool HasPending => PendingCount > 0;

    public string SummaryText => !_loaded
        ? T("Debloat.Loading")
        : Localization.Format("Debloat.Summary", _rules.Count(r => r.State == DebloatState.Applied), _rules.Count(r => r.IsAvailable));

    public string PendingText => HasPending ? Localization.Format("Debloat.Pending", PendingCount) : T("Debloat.NoPending");

    public string? StatusText => _status is null ? null : Localization.Render(_status);

    public string AppSummaryText => Localization.Format("Debloat.Apps.Summary", _apps.Count(a => !a.IsRemoved), _apps.Count(a => a.IsChecked));

    public string? AppStatusText => _appStatus is null ? null : Localization.Render(_appStatus);

    public void Activate()
    {
        if (!_loaded && !IsLoading)
            _ = RefreshAsync();
    }

    public void Deactivate()
    {
    }

    private bool CanRefresh() => !IsBusy;

    /// <summary>Reads every tweak's live state and the removable apps; pending switches are reset to what is in effect.</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var items = await _debloat.InspectAsync();
            foreach (var item in items)
                _rules.FirstOrDefault(r => r.Info.Id == item.Rule.Id)?.SetState(item.State, resetSwitch: true);

            var packages = await _debloat.FindPackagesAsync();
            _apps.Clear();
            _apps.AddRange(packages.Select(p => new AppxPackageViewModel(p, Localization, OnAppToggled)));

            var entries = await _startup.GetEntriesAsync(includeOsComponents: false);
            _background.Clear();
            _background.AddRange(entries.Where(e => BackgroundKinds.Contains(e.Location)).Select(e => new BackgroundItemViewModel(e, Localization, OnRuleToggled)));
            _loaded = true;
        }
        finally
        {
            IsLoading = false;
            ApplyAppFilter();
            ApplyBackgroundFilter();
            RaiseSummary();
            RaiseApps();
        }
    }

    /// <summary>Flips the switches of the preset's tweaks on (Strict also ticks the safe-to-remove apps). Nothing is applied yet.</summary>
    [RelayCommand]
    private void ApplyPreset(DebloatPresetViewModel preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        foreach (var rule in _rules.Where(r => r.IsAvailable && r.Info.Presets.Contains(preset.Preset)))
            rule.SetSwitchSilently(true);

        var apps = 0;
        if (preset.Preset == DebloatPreset.Strict)
        {
            foreach (var app in _apps.Where(a => !a.IsRemoved && a.Package.Category == AppxBloatCategory.SafeToRemove))
            {
                app.SetCheckedSilently(true);
                apps++;
            }
        }

        SetStatus(apps > 0
            ? new LocalizedMessage("Debloat.PresetSelectedApps", new LocalizedMessage($"Debloat.Preset.{preset.Preset}.Name"), PendingCount, apps)
            : new LocalizedMessage("Debloat.PresetSelected", new LocalizedMessage($"Debloat.Preset.{preset.Preset}.Name"), PendingCount));
        ApplyAppFilter();
        RaiseSummary();
        RaiseApps();
    }

    private bool CanDiscard() => !IsBusy && HasPending;

    [RelayCommand(CanExecute = nameof(CanDiscard))]
    private void Discard()
    {
        foreach (var rule in _rules)
            rule.SetSwitchSilently(rule.State == DebloatState.Applied);
        foreach (var item in _background)
            item.SetSwitchSilently(item.Entry.IsEnabled);
        SetStatus(null);
        RaiseSummary();
    }

    private bool CanApplyChanges() => !IsBusy && HasPending;

    [RelayCommand(CanExecute = nameof(CanApplyChanges))]
    private async Task ApplyChangesAsync()
    {
        var pending = _rules.Where(r => r.IsPending).ToList();
        var background = _background.Where(b => b.IsPending).ToList();
        if (pending.Count == 0 && background.Count == 0)
            return;
        var changes = pending.Select(r => new DebloatChange(r.Info.Id, r.IsOn)).ToList();
        if (!await _dialogs.ConfirmAsync(T("Debloat.ApplyConfirmTitle"), BuildApplyConfirmation(pending, background)))
            return;

        IsWorking = true;
        SetStatus(null);
        try
        {
            ProgressPercent = null;
            ProgressText = T("Progress.Stage.CreatingRestorePoint");
            await _safety.PrepareAsync(SafetyOperation.SystemTweaks, T("Debloat.RestorePointDescription"));

            ProgressText = T("Progress.Stage.BackingUp");
            IReadOnlyList<ArtifactReference> artifacts =
            [
                .. _debloat.GetBackupArtifacts(changes),
                .. background.Where(b => b.Entry.Location == StartupLocationKind.Service).Select(b => new ArtifactReference(ArtifactKind.Service, b.Entry.LocationDetail)),
            ];
            await _safety.BackupAsync(SafetyOperation.SystemTweaks, Localization.Format("Debloat.BackupDescription", changes.Count + background.Count), artifacts.Distinct().ToList());

            var progress = new Progress<OperationProgress>(p =>
            {
                ProgressPercent = p.Fraction * 100;
                if (p.CurrentItem is { } id && _rules.FirstOrDefault(r => r.Info.Id == id) is { } rule)
                    ProgressText = Localization.Format("Debloat.Stage.Applying", rule.Name);
            });
            var results = changes.Count > 0 ? await _debloat.ApplyAsync(changes, progress) : [];
            var backgroundFailed = await ApplyBackgroundAsync(background);

            foreach (var result in results)
            {
                if (_rules.FirstOrDefault(r => r.Info.Id == result.RuleId) is not { } rule)
                    continue;
                rule.SetState(result.State, resetSwitch: true);
                rule.SetError(result.Outcome is ItemOutcome.Succeeded or ItemOutcome.Skipped ? null : result.Message);
            }

            var succeeded = results.Count(r => r.Outcome is ItemOutcome.Succeeded or ItemOutcome.Skipped) + background.Count - backgroundFailed;
            var failed = results.Count + background.Count - succeeded;
            if (results.Any(r => r.Outcome == ItemOutcome.Succeeded && _rules.First(x => x.Info.Id == r.RuleId).Info.RestartsExplorer))
                ExplorerRestartPending = true;
            if (results.Any(r => r.Outcome == ItemOutcome.Succeeded && _rules.First(x => x.Info.Id == r.RuleId).Info.RequiresRestart)
                || background.Count > backgroundFailed && background.Any(b => b.Entry.Location == StartupLocationKind.Service))
                _restart.Request(RestartReason.SystemSettings);
            SetStatus(failed == 0
                ? new LocalizedMessage("Debloat.Applied", succeeded)
                : new LocalizedMessage("Debloat.AppliedPartial", succeeded, failed));
        }
        finally
        {
            IsWorking = false;
            ProgressText = null;
            ProgressPercent = null;
            ApplyBackgroundFilter();
            RaiseSummary();
        }
    }

    /// <summary>Switches services and tasks through the startup manager; returns how many could not be changed.</summary>
    private async Task<int> ApplyBackgroundAsync(List<BackgroundItemViewModel> items)
    {
        var failed = 0;
        foreach (var item in items)
        {
            ProgressText = Localization.Format("Debloat.Stage.Applying", item.Name);
            try
            {
                item.Update(await _startup.SetEnabledAsync(item.Entry, item.IsOn));
                item.SetError(null);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
            {
                failed++;
                item.SetError(new LocalizedMessage("Performance.ToggleProtected", item.Name));
                item.SetSwitchSilently(item.Entry.IsEnabled);
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or IOException)
            {
                failed++;
                item.SetError(new LocalizedMessage("Common.ErrorDetail", ex.Message));
                item.SetSwitchSilently(item.Entry.IsEnabled);
            }
        }

        return failed;
    }

    private string BuildApplyConfirmation(List<DebloatRuleViewModel> pending, List<BackgroundItemViewModel> background)
    {
        var apply = pending.Where(r => r.IsOn).ToList();
        var revert = pending.Where(r => !r.IsOn).ToList();
        var text = new StringBuilder(Localization.Format("Debloat.ApplyConfirm", apply.Count, revert.Count)).AppendLine();
        foreach (var rule in pending.Take(ConfirmListLimit))
            text.AppendLine().Append(Localization.Format(rule.IsOn ? "Debloat.ConfirmApplyLine" : "Debloat.ConfirmRevertLine", rule.Name));
        if (pending.Count > ConfirmListLimit)
            text.AppendLine().Append(Localization.Format("Debloat.ConfirmMore", pending.Count - ConfirmListLimit));
        if (background.Count > 0)
        {
            text.AppendLine().AppendLine().Append(Localization.Format("Debloat.ApplyConfirmBackground", background.Count)).AppendLine();
            foreach (var item in background.Take(ConfirmListLimit))
                text.AppendLine().Append(Localization.Format(item.IsOn ? "Debloat.ConfirmEnableLine" : "Debloat.ConfirmDisableLine", item.Name));
            if (background.Count > ConfirmListLimit)
                text.AppendLine().Append(Localization.Format("Debloat.ConfirmMore", background.Count - ConfirmListLimit));
        }

        if (apply.Any(r => r.Info.Risk == DebloatRisk.Advanced))
            text.AppendLine().AppendLine().Append(T("Debloat.ApplyConfirmAdvanced"));
        text.AppendLine().AppendLine().Append(T("Debloat.ApplyConfirmSafety"));
        return text.ToString();
    }

    private bool CanRestartExplorer() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRestartExplorer))]
    private async Task RestartExplorerAsync()
    {
        if (!await _dialogs.ConfirmAsync(T("Debloat.Explorer.Restart"), T("Debloat.Explorer.Confirm")))
            return;
        IsWorking = true;
        try
        {
            ProgressPercent = null;
            ProgressText = T("Debloat.Explorer.Restarting");
            var restarted = await _debloat.RestartExplorerAsync();
            if (restarted)
                ExplorerRestartPending = false;
            SetStatus(new LocalizedMessage(restarted ? "Debloat.Explorer.Restarted" : "Debloat.Explorer.Failed"));
        }
        finally
        {
            IsWorking = false;
            ProgressText = null;
        }
    }

    // ---------- pre-installed apps ----------

    private bool CanRemoveApps() => !IsBusy && _apps.Any(a => a.IsChecked && !a.IsRemoved);

    [RelayCommand(CanExecute = nameof(CanRemoveApps))]
    private async Task RemoveAppsAsync()
    {
        var marked = _apps.Where(a => a.IsChecked && !a.IsRemoved).ToList();
        var text = new StringBuilder(Localization.Format("Debloat.Apps.RemoveConfirm", marked.Count)).AppendLine();
        foreach (var app in marked.Take(ConfirmListLimit))
            text.AppendLine().Append("• ").Append(app.DisplayName);
        if (marked.Count > ConfirmListLimit)
            text.AppendLine().Append(Localization.Format("Debloat.ConfirmMore", marked.Count - ConfirmListLimit));
        var caution = marked.Count(a => a.Package.Category == AppxBloatCategory.Caution);
        if (caution > 0)
            text.AppendLine().AppendLine().Append(Localization.Format("Debloat.Apps.RemoveConfirmCaution", caution));
        if (DeprovisionApps)
            text.AppendLine().AppendLine().Append(T("Debloat.Apps.RemoveConfirmDeprovision"));
        text.AppendLine().AppendLine().Append(T("Debloat.Apps.RemoveConfirmRestore"));
        if (!await _dialogs.ConfirmAsync(T("Debloat.Apps.Remove"), text.ToString()))
            return;

        IsWorking = true;
        SetAppStatus(null);
        try
        {
            ProgressPercent = null;
            ProgressText = T("Progress.Stage.CreatingRestorePoint");
            await _safety.PrepareAsync(SafetyOperation.SystemTweaks, T("Debloat.Apps.RestorePointDescription"));

            var progress = new Progress<OperationProgress>(p =>
            {
                ProgressPercent = p.Fraction * 100;
                ProgressText = p.CurrentItem is { } name ? Localization.Format("Debloat.Stage.Removing", name) : null;
            });
            var results = await _debloat.RemovePackagesAsync(marked.Select(a => a.Package).ToList(), DeprovisionApps, progress);

            var removed = 0;
            foreach (var result in results)
            {
                if (marked.FirstOrDefault(a => string.Equals(a.Package.FamilyName, result.Target, StringComparison.OrdinalIgnoreCase)) is not { } app)
                    continue;
                if (result.Outcome == ItemOutcome.Succeeded)
                {
                    app.MarkRemoved();
                    removed++;
                }
                else
                {
                    app.SetError(result.Message);
                }
            }

            SetAppStatus(removed == marked.Count
                ? new LocalizedMessage("Debloat.Apps.RemovedStatus", removed)
                : new LocalizedMessage("Debloat.Apps.RemovedPartial", removed, marked.Count - removed));
        }
        finally
        {
            IsWorking = false;
            ProgressText = null;
            ProgressPercent = null;
            ApplyAppFilter();
            RaiseApps();
        }
    }

    [RelayCommand]
    private void SelectAllApps() => SetAppChecks(true);

    [RelayCommand]
    private void SelectNoApps() => SetAppChecks(false);

    [RelayCommand]
    private void OpenStore(AppxPackageViewModel app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!_debloat.OpenStorePage(app.Package.FamilyName))
            SetAppStatus(new LocalizedMessage("Debloat.Apps.StoreFailed"));
    }

    private void SetAppChecks(bool value)
    {
        foreach (var app in VisibleApps.Where(a => !a.IsRemoved))
            app.SetCheckedSilently(value);
        RaiseApps();
    }

    private void ApplyAppFilter() => AppFilter.ApplyTo(
        VisibleApps,
        _apps,
        a => new FilterItem($"{a.DisplayName} {a.Package.Name} {a.Package.Publisher}", null, null, [a.Package.Category.ToString()], a.IsChecked),
        static (a, sort) => sort switch
        {
            "category" => (IComparable)a.Package.Category,
            "publisher" => a.Package.Publisher ?? string.Empty,
            _ => a.DisplayName,
        });

    private void ApplyBackgroundFilter()
    {
        BackgroundFilter.ApplyTo(
            VisibleBackground,
            _background,
            b => new FilterItem($"{b.Name} {b.Entry.Publisher} {b.Entry.Command} {b.Entry.LocationDetail}", null, null, [b.Entry.Location.ToString()], b.IsOn),
            static (b, sort) => sort switch
            {
                "publisher" => b.Entry.Publisher ?? string.Empty,
                "impact" => (IComparable)(int)b.Entry.Impact,
                _ => b.Name,
            });
        OnPropertyChanged(nameof(BackgroundSummaryText));
        OnPropertyChanged(nameof(HasBackground));
        OnPropertyChanged(nameof(NoBackground));
    }

    // ---------- plumbing ----------

    private void OnRuleToggled()
    {
        SetStatus(null);
        RaiseSummary();
    }

    private void OnAppToggled() => RaiseApps();

    private void RaiseSummary()
    {
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(PendingText));
        OnPropertyChanged(nameof(PendingCount));
        OnPropertyChanged(nameof(HasPending));
        OnPropertyChanged(nameof(IsIdle));
        ApplyChangesCommand.NotifyCanExecuteChanged();
        DiscardCommand.NotifyCanExecuteChanged();
    }

    private void RaiseApps()
    {
        OnPropertyChanged(nameof(AppSummaryText));
        OnPropertyChanged(nameof(HasApps));
        OnPropertyChanged(nameof(NoApps));
        RemoveAppsCommand.NotifyCanExecuteChanged();
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private void SetAppStatus(LocalizedMessage? status)
    {
        _appStatus = status;
        OnPropertyChanged(nameof(AppStatusText));
    }

    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(IsIdle));

    partial void OnIsWorkingChanged(bool value) => OnPropertyChanged(nameof(IsIdle));

    protected override void OnLanguageChanged()
    {
        AppFilter.Refresh();
        BackgroundFilter.Refresh();
        foreach (var item in _background)
            item.Refresh();
        foreach (var rule in _rules)
            rule.Refresh();
        foreach (var preset in Presets)
            preset.Refresh();
        foreach (var app in _apps)
            app.Refresh();
        RaiseSummary();
        RaiseApps();
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(AppStatusText));
        OnPropertyChanged(nameof(BackgroundSummaryText));
    }
}

/// <summary>
/// A service or boot/logon task that starts without appearing in Task Manager's Startup list. The switch is a pending
/// change like the tweaks: off = a service no longer starts with Windows (manual start), a task is disabled.
/// </summary>
public sealed partial class BackgroundItemViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Action _toggled;
    private LocalizedMessage? _error;
    private bool _isOn;

    public BackgroundItemViewModel(StartupEntry entry, ILocalizationService localization, Action toggled)
    {
        Entry = entry;
        _localization = localization;
        _toggled = toggled;
        _isOn = entry.IsEnabled;
    }

    public StartupEntry Entry { get; private set; }

    public string Name => Entry.Name;

    public string Publisher => Entry.Publisher ?? _localization["Performance.UnknownPublisher"];

    public string KindText => _localization[$"Performance.LocationKind.{Entry.Location}"];

    public string Detail => Entry.LocationDetail;

    public bool CanToggle => Entry.CanToggle;

    public bool IsProtected => Entry.IsProtected;

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (!CanToggle || !SetProperty(ref _isOn, value))
                return;
            OnPropertyChanged(nameof(IsPending));
            _toggled();
        }
    }

    public bool IsPending => CanToggle && IsOn != Entry.IsEnabled;

    public string? ErrorText => _error is null ? null : _localization.Render(_error);

    public void Update(StartupEntry entry)
    {
        Entry = entry;
        _isOn = entry.IsEnabled;
        OnPropertyChanged(string.Empty);
    }

    public void SetSwitchSilently(bool value)
    {
        _isOn = value;
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsPending));
    }

    public void SetError(LocalizedMessage? error)
    {
        _error = error;
        OnPropertyChanged(nameof(ErrorText));
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>One tweak: its live state and the switch the user flips (a pending change until applied).</summary>
public sealed partial class DebloatRuleViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Action _toggled;
    private LocalizedMessage? _error;
    private bool _isOn;

    public DebloatRuleViewModel(DebloatRuleInfo info, ILocalizationService localization, Action toggled)
    {
        Info = info;
        _localization = localization;
        _toggled = toggled;
    }

    public DebloatRuleInfo Info { get; }

    public DebloatState State { get; private set; } = DebloatState.NotApplied;

    /// <summary>The switch: on = the tweak should be in effect.</summary>
    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (!IsAvailable || !SetProperty(ref _isOn, value))
                return;
            OnPropertyChanged(nameof(IsPending));
            _toggled();
        }
    }

    public bool IsAvailable => State != DebloatState.NotAvailable;

    /// <summary>The switch differs from what is in effect.</summary>
    public bool IsPending => IsAvailable && IsOn != (State == DebloatState.Applied);

    public string Name => _localization[$"Debloat.Rule.{Info.Id}.Name"];

    public string Description => _localization[$"Debloat.Rule.{Info.Id}.Description"];

    public string SideEffectText => _localization.Format("Debloat.SideEffect", _localization[$"Debloat.Rule.{Info.Id}.SideEffect"]);

    public string RiskText => _localization[$"Debloat.Risk.{Info.Risk}"];

    public bool RequiresRestart => Info.RequiresRestart;

    public bool IsSafe => Info.Risk == DebloatRisk.Safe;

    public bool IsModerate => Info.Risk == DebloatRisk.Moderate;

    public bool IsAdvanced => Info.Risk == DebloatRisk.Advanced;

    public string StateText => _localization[$"Debloat.State.{State}"];

    public bool IsApplied => State == DebloatState.Applied;

    public bool IsPartial => State == DebloatState.Partial;

    public bool IsNeutralState => State is DebloatState.NotApplied or DebloatState.NotAvailable;

    public string? ErrorText => _error is null ? null : _localization.Render(_error);

    public void SetState(DebloatState state, bool resetSwitch)
    {
        State = state;
        if (resetSwitch)
            _isOn = state == DebloatState.Applied;
        OnPropertyChanged(string.Empty);
    }

    public void SetSwitchSilently(bool value)
    {
        if (!IsAvailable)
            return;
        _isOn = value;
        OnPropertyChanged(nameof(IsOn));
        OnPropertyChanged(nameof(IsPending));
    }

    public void SetError(LocalizedMessage? error)
    {
        _error = error;
        OnPropertyChanged(nameof(ErrorText));
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>A preset tile.</summary>
public sealed class DebloatPresetViewModel(DebloatPreset preset, ILocalizationService localization) : ObservableObject
{
    public DebloatPreset Preset { get; } = preset;

    public string Name => localization[$"Debloat.Preset.{Preset}.Name"];

    public string Description => localization[$"Debloat.Preset.{Preset}.Description"];

    public void Refresh() => OnPropertyChanged(string.Empty);
}

/// <summary>A removable pre-installed app.</summary>
public sealed partial class AppxPackageViewModel : ObservableObject
{
    private readonly ILocalizationService _localization;
    private readonly Action _toggled;
    private LocalizedMessage? _error;
    private bool _isChecked;

    public AppxPackageViewModel(AppxBloatPackage package, ILocalizationService localization, Action toggled)
    {
        Package = package;
        _localization = localization;
        _toggled = toggled;
    }

    public AppxBloatPackage Package { get; }

    public string DisplayName => Package.DisplayName;

    public string DetailText => Package.Publisher is { } publisher ? $"{Package.Name} · {publisher}" : Package.Name;

    public string CategoryText => _localization[$"Debloat.Apps.Category.{Package.Category}"];

    public bool IsCaution => Package.Category == AppxBloatCategory.Caution;

    public bool IsSafe => Package.Category == AppxBloatCategory.SafeToRemove;

    public bool IsProvisioned => Package.IsProvisioned && Package.IsInstalled && !IsRemoved;

    public bool IsProvisionedOnly => !Package.IsInstalled && !IsRemoved;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCheck), nameof(IsProvisioned), nameof(IsProvisionedOnly))]
    public partial bool IsRemoved { get; private set; }

    public bool CanCheck => !IsRemoved;

    public string? ErrorText => _error is null ? null : _localization.Render(_error);

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (IsRemoved || !SetProperty(ref _isChecked, value))
                return;
            _toggled();
        }
    }

    public void SetCheckedSilently(bool value)
    {
        if (IsRemoved)
            return;
        _isChecked = value;
        OnPropertyChanged(nameof(IsChecked));
    }

    public void MarkRemoved()
    {
        _isChecked = false;
        _error = null;
        IsRemoved = true;
        OnPropertyChanged(nameof(IsChecked));
        OnPropertyChanged(nameof(ErrorText));
    }

    public void SetError(LocalizedMessage? error)
    {
        _error = error;
        OnPropertyChanged(nameof(ErrorText));
    }

    public void Refresh() => OnPropertyChanged(string.Empty);
}
