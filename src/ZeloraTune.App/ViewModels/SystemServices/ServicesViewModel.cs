// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZeloraTune.App.Services;
using ZeloraTune.Core.Common;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;
using ZeloraTune.Core.Platform;

namespace ZeloraTune.App.ViewModels.SystemServices;

public enum ServiceView
{
    All,
    Running,
    ThirdParty,
    CreatedByApp,
}

/// <summary>
/// Windows services page: every service with its state, start type and account; start, stop and restart (system and
/// security services are never stopped, Microsoft services only after a confirmation); and registering a program as a
/// new service, either a real service executable or a normal program run through Zelora Tune's service host. Only the
/// services added here can be removed here.
/// </summary>
public sealed partial class ServicesViewModel : LocalizedViewModelBase, IActivatable
{
    private readonly IPlatformServiceManager _manager;
    private readonly IDialogService _dialogs;
    private readonly List<ServiceItemViewModel> _all = [];
    private LocalizedMessage? _status;
    private bool _loaded;

    public ServicesViewModel(IPlatformServiceManager manager, IDialogService dialogs, ILocalizationService localization)
        : base(localization)
    {
        _manager = manager;
        _dialogs = dialogs;
        Views = Enum.GetValues<ServiceView>().Select(v => new Choice(v, () => T($"Services.View.{v}"))).ToArray();
        SelectedView = Views[0];
        StartModes = new[] { ServiceStartMode.Automatic, ServiceStartMode.AutomaticDelayed, ServiceStartMode.Manual }
            .Select(m => new Choice(m, () => T($"Services.StartMode.{m}"))).ToArray();
        Accounts = Enum.GetValues<ServiceAccount>().Select(a => new Choice(a, () => T($"Services.Account.{a}"))).ToArray();
        ResetForm();
    }

    public bool CanHostApplications => _manager.CanHostApplications;

    public IReadOnlyList<Choice> Views { get; }

    public IReadOnlyList<Choice> StartModes { get; }

    public IReadOnlyList<Choice> Accounts { get; }

    public ObservableCollection<ServiceItemViewModel> VisibleServices { get; } = [];

    [ObservableProperty]
    public partial string? SearchText { get; set; }

    [ObservableProperty]
    public partial Choice SelectedView { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(StartCommand), nameof(StopCommand), nameof(RestartCommand), nameof(DeleteCommand), nameof(CreateCommand))]
    public partial bool IsBusy { get; private set; }

    public string SummaryText => Localization.Format(
        "Services.Summary",
        _all.Count,
        _all.Count(s => s.Info.State == ServiceRunState.Running),
        _all.Count(s => s.Info.IsCreatedByApp));

    public string? StatusText => _status is null ? null : Localization.Render(_status);

    public void Activate()
    {
        if (_loaded)
            return;
        _loaded = true;
        _ = RefreshAsync();
    }

    public void Deactivate()
    {
    }

    partial void OnSearchTextChanged(string? value) => ApplyFilter();

    partial void OnSelectedViewChanged(Choice value) => ApplyFilter();

    protected override void OnLanguageChanged()
    {
        Choice.RefreshAll(Views);
        Choice.RefreshAll(StartModes);
        Choice.RefreshAll(Accounts);
        foreach (var item in _all)
            item.Refresh();
        OnPropertyChanged(nameof(SummaryText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(FormErrorText));
    }

    private void ApplyFilter()
    {
        var view = SelectedView?.Value is ServiceView v ? v : ServiceView.All;
        var search = SearchText?.Trim();
        VisibleServices.Clear();
        foreach (var item in _all)
        {
            var info = item.Info;
            var shown = view switch
            {
                ServiceView.Running => info.State == ServiceRunState.Running,
                ServiceView.ThirdParty => !info.IsMicrosoft,
                ServiceView.CreatedByApp => info.IsCreatedByApp,
                _ => true,
            };
            if (shown && !string.IsNullOrEmpty(search))
            {
                shown = info.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                        info.DisplayName.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                        (info.Description?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false) ||
                        (info.Command?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false);
            }

            if (shown)
                VisibleServices.Add(item);
        }
    }

    private void SetStatus(LocalizedMessage? status)
    {
        _status = status;
        OnPropertyChanged(nameof(StatusText));
    }

    private bool CanAct() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        try
        {
            await ReloadAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ReloadAsync()
    {
        try
        {
            var services = await _manager.GetServicesAsync();
            _all.Clear();
            _all.AddRange(services.Select(s => new ServiceItemViewModel(s, Localization)));
            ApplyFilter();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            SetStatus(new LocalizedMessage("Common.ErrorDetail", ex.Message));
        }

        OnPropertyChanged(nameof(SummaryText));
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private Task StartAsync(ServiceItemViewModel? item) =>
        item is null ? Task.CompletedTask : RunAsync(item, "Services.Started", () => _manager.StartAsync(item.Info.Name));

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task StopAsync(ServiceItemViewModel? item)
    {
        if (item is null || !await ConfirmStopAsync(item))
            return;
        await RunAsync(item, "Services.Stopped", () => _manager.StopAsync(item.Info.Name));
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task RestartAsync(ServiceItemViewModel? item)
    {
        if (item is null || !await ConfirmStopAsync(item))
            return;
        await RunAsync(item, "Services.Restarted", () => _manager.RestartAsync(item.Info.Name));
    }

    /// <summary>Stopping a Windows component can break features until it is started again: ask first.</summary>
    private Task<bool> ConfirmStopAsync(ServiceItemViewModel item) =>
        item.Info.IsMicrosoft
            ? _dialogs.ConfirmAsync(T("Services.Stop"), Localization.Format("Services.ConfirmStopMicrosoft", item.Info.DisplayName))
            : Task.FromResult(true);

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task DeleteAsync(ServiceItemViewModel? item)
    {
        if (item is null || !item.Info.IsCreatedByApp)
            return;
        if (!await _dialogs.ConfirmAsync(T("Services.Delete"), Localization.Format("Services.ConfirmDelete", item.Info.DisplayName, item.Info.Name)))
            return;
        await RunAsync(item, "Services.Deleted", () => _manager.DeleteAsync(item.Info.Name));
    }

    private async Task RunAsync(ServiceItemViewModel item, string successKey, Func<Task<ItemResult>> action)
    {
        IsBusy = true;
        SetStatus(null);
        try
        {
            var result = await action();
            SetStatus(result.Outcome == ItemOutcome.Succeeded
                ? new LocalizedMessage(successKey, item.Info.DisplayName)
                : Failure(item.Info.DisplayName, result));
            await ReloadAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static LocalizedMessage Failure(string name, ItemResult result) => result.Outcome switch
    {
        ItemOutcome.Excluded when result.Message is { } m => m,
        ItemOutcome.AccessDenied => new LocalizedMessage("Services.Error.AccessDenied", name),
        ItemOutcome.NotFound => new LocalizedMessage("Services.Error.NotFound", name),
        _ when result.Message is { } m => m,
        _ => new LocalizedMessage("Services.Error.Failed", name),
    };

    // ---------- add a service ----------

    [ObservableProperty]
    public partial bool IsAddOpen { get; private set; }

    [ObservableProperty]
    public partial string? NewName { get; set; }

    [ObservableProperty]
    public partial string? NewDisplayName { get; set; }

    [ObservableProperty]
    public partial string? NewDescription { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWritableWarning))]
    public partial string? NewExecutable { get; set; }

    [ObservableProperty]
    public partial string? NewArguments { get; set; }

    [ObservableProperty]
    public partial string? NewWorkingDirectory { get; set; }

    [ObservableProperty]
    public partial Choice? NewStartMode { get; set; }

    [ObservableProperty]
    public partial Choice? NewAccount { get; set; }

    /// <summary>Run a normal program through the service host (the default when the installed copy can host).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChooseAccount))]
    public partial bool NewUseHost { get; set; }

    [ObservableProperty]
    public partial bool NewRestartOnFailure { get; set; }

    [ObservableProperty]
    public partial bool NewStartNow { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormErrorText))]
    public partial LocalizedMessage? FormError { get; private set; }

    public string? FormErrorText => FormError is null ? null : Localization.Render(FormError);

    /// <summary>Hosted programs run as LocalSystem: the host's runtime lives in the admin-only data folder.</summary>
    public bool CanChooseAccount => !NewUseHost;

    /// <summary>A program anyone could replace would then run with the service's rights.</summary>
    public bool ShowWritableWarning =>
        !string.IsNullOrWhiteSpace(NewExecutable) && File.Exists(NewExecutable.Trim().Trim('"')) &&
        _manager.IsWritableByStandardUsers(NewExecutable.Trim().Trim('"'));

    partial void OnNewUseHostChanged(bool value)
    {
        if (value)
            NewAccount = Choice.Find(Accounts, ServiceAccount.LocalSystem);
    }

    partial void OnNewExecutableChanged(string? value)
    {
        FormError = null;
        // Suggest names from the program until the user types their own.
        if (string.IsNullOrWhiteSpace(value))
            return;
        var stem = Path.GetFileNameWithoutExtension(value.Trim().Trim('"'));
        if (string.IsNullOrWhiteSpace(NewName))
            NewName = new string(stem.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').ToArray());
        if (string.IsNullOrWhiteSpace(NewDisplayName))
            NewDisplayName = stem;
    }

    private void ResetForm()
    {
        NewName = NewDisplayName = NewDescription = NewExecutable = NewArguments = NewWorkingDirectory = null;
        NewStartMode = StartModes[0];
        NewAccount = Accounts[0];
        NewUseHost = _manager.CanHostApplications;
        NewRestartOnFailure = true;
        NewStartNow = true;
        FormError = null;
    }

    [RelayCommand]
    private void OpenAdd()
    {
        ResetForm();
        IsAddOpen = true;
    }

    [RelayCommand]
    private void CancelAdd() => IsAddOpen = false;

    [RelayCommand]
    private async Task BrowseExecutableAsync()
    {
        if (await _dialogs.PickOpenFileAsync(T("Services.PickProgram"), T("Services.Programs"), "*.exe") is { } path)
            NewExecutable = path;
    }

    [RelayCommand]
    private async Task BrowseFolderAsync()
    {
        if (await _dialogs.PickFolderAsync(T("Services.WorkingDirectory")) is { } path)
            NewWorkingDirectory = path;
    }

    private ServiceCreateRequest BuildRequest() => new(
        NewName?.Trim() ?? string.Empty,
        NewDisplayName?.Trim() ?? string.Empty,
        string.IsNullOrWhiteSpace(NewDescription) ? null : NewDescription.Trim(),
        NewExecutable?.Trim().Trim('"') ?? string.Empty,
        string.IsNullOrWhiteSpace(NewArguments) ? null : NewArguments.Trim(),
        NewUseHost && !string.IsNullOrWhiteSpace(NewWorkingDirectory) ? NewWorkingDirectory.Trim() : null,
        NewStartMode?.Value is ServiceStartMode mode ? mode : ServiceStartMode.Automatic,
        NewAccount?.Value is ServiceAccount account ? account : ServiceAccount.LocalSystem,
        NewUseHost && _manager.CanHostApplications,
        NewRestartOnFailure,
        NewStartNow);

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task CreateAsync()
    {
        var request = BuildRequest();
        if (_manager.Validate(request) is { } problem)
        {
            FormError = new LocalizedMessage(problem);
            return;
        }

        if (ShowWritableWarning &&
            !await _dialogs.ConfirmAsync(T("Services.Add"), Localization.Format("Services.ConfirmWritable", request.ExecutablePath)))
            return;

        IsBusy = true;
        FormError = null;
        try
        {
            var result = await _manager.CreateAsync(request);
            if (result.Outcome is ItemOutcome.Succeeded or ItemOutcome.Skipped)
            {
                IsAddOpen = false;
                SetStatus(result.Outcome == ItemOutcome.Succeeded
                    ? new LocalizedMessage("Services.Created", request.DisplayName)
                    : result.Message ?? new LocalizedMessage("Services.Created", request.DisplayName));
                SelectedView = Views[(int)ServiceView.CreatedByApp];
                await ReloadAsync();
            }
            else
            {
                FormError = Failure(request.DisplayName, result);
            }
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>One row of the services list.</summary>
public sealed partial class ServiceItemViewModel(SystemServiceInfo info, ILocalizationService localization) : ObservableObject
{
    public SystemServiceInfo Info { get; } = info;

    public string Name => Info.Name;

    public string DisplayName => Info.DisplayName;

    public string Details => string.Join("  ·  ", new[] { Info.Name, AccountText, Info.Description }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public string? Command => Info.HostedApplication is { } app ? localization.Format("Services.HostedProgram", app) : Info.Command;

    public string StateText => localization[$"Services.State.{Info.State}"];

    public string StartModeText => localization[$"Services.StartMode.{Info.StartMode}"];

    public string? AccountText => Info.Account switch
    {
        null or "" => null,
        var a when a.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase) => localization["Services.Account.LocalSystem"],
        var a when a.EndsWith("LocalService", StringComparison.OrdinalIgnoreCase) => localization["Services.Account.LocalService"],
        var a when a.EndsWith("NetworkService", StringComparison.OrdinalIgnoreCase) => localization["Services.Account.NetworkService"],
        var a => a,
    };

    public bool IsRunning => Info.State == ServiceRunState.Running;

    public bool IsStopped => Info.State == ServiceRunState.Stopped;

    public bool CanStart => IsStopped && Info.StartMode != ServiceStartMode.Disabled;

    public bool CanStop => Info.CanStop;

    public bool IsProtected => Info.IsProtected;

    public bool IsCreatedByApp => Info.IsCreatedByApp;

    public bool IsThirdParty => !Info.IsMicrosoft;

    public void Refresh() => OnPropertyChanged(string.Empty);
}
