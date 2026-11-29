using System.ComponentModel;
using System.ComponentModel.Composition;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Input;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Plugin;
using NINA.Plugin.Interfaces;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.Mediator;
using PsfGuard.Nina.Plugin.SequenceActivity;
using PsfGuard.Nina.Sync;
using PsfGuard.Nina.Sync.Client;
using PsfGuard.Nina.Sync.Protocol;
using PsfGuard.Nina.Sync.Queue;
using PsfGuard.Nina.Sync.StarDetection;
using PsfGuard.Nina.Sync.TargetScheduler;

namespace PsfGuard.Nina.Plugin;

[Export(typeof(IPluginManifest))]
[Export(typeof(IDeferredUploadController))]
[PartCreationPolicy(CreationPolicy.Shared)]
public sealed partial class PsfGuardPlugin : PluginBase, INotifyPropertyChanged, IDeferredUploadController
{
    private readonly IProfileService profileService;
    private readonly IImageSaveMediator imageSaveMediator;
    private readonly PluginSettings settings;
    private readonly Action<string> notifySuccess;
    private readonly Action<string> notifyError;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DurablePushQueue queue;
    private readonly DurableImageUploadQueue imageUploadQueue;
    private readonly StarDetectionSettingsReporter starDetectionReporter;
    private readonly List<INotifyPropertyChanged> watchedStarDetectionSettings = [];
    private readonly Channel<CaptureWorkItem> captureWork =
        Channel.CreateUnbounded<CaptureWorkItem>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });
    private Task? captureWorker;
    private string lastStatus = "Not connected";
    private PendingPreviewContext? pendingPreview;
    private readonly object statusGate = new();
    private readonly List<AsyncRelayCommand> manualCommands = [];
    private long nextOperationId;
    private long activeOperationId;
    private long nextStatusSequence;
    private long displayedStatusSequence;
    private readonly AsyncRelayCommand applyPreviewCommand;
    private readonly AsyncRelayCommand forgetPreviewCommand;
    private int refusedUploadCount;

    [ImportingConstructor]
    public PsfGuardPlugin(
        IProfileService profileService,
        IImageSaveMediator imageSaveMediator,
        // Optional, so the plugin loads even where N.I.N.A. lacks one; only
        // sequence activity reports read them.
        [Import(AllowDefault = true)] ISequenceMediator? sequenceMediator,
        [Import(AllowDefault = true)] IGuiderMediator? guiderMediator,
        [Import(AllowDefault = true)] ITelescopeMediator? telescopeMediator,
        [Import(AllowDefault = true)] IFocuserMediator? focuserMediator,
        [Import(AllowDefault = true)] IFilterWheelMediator? filterWheelMediator)
        : this(
            profileService,
            imageSaveMediator,
            new PluginSettings(profileService),
            sequenceSources: new NinaSequenceSources(
                sequenceMediator,
                guiderMediator,
                telescopeMediator,
                focuserMediator,
                filterWheelMediator))
    {
    }

    internal PsfGuardPlugin(
        IProfileService profileService,
        IImageSaveMediator imageSaveMediator,
        PluginSettings settings,
        Action<string>? notifySuccess = null,
        Action<string>? notifyError = null,
        NinaSequenceSources? sequenceSources = null)
    {
        this.profileService = profileService;
        this.imageSaveMediator = imageSaveMediator;
        this.settings = settings;
        sequenceMediator = sequenceSources?.Sequence;
        filterWheelMediator = sequenceSources?.FilterWheel;
        sequenceEvents = new NinaSequenceEvents(
            sequenceEventLog,
            sequenceSources is null ? null : imageSaveMediator,
            sequenceSources?.Guider,
            sequenceSources?.Telescope,
            sequenceSources?.Focuser);
        sequenceStatusReporter = CreateSequenceStatusReporter();
        this.notifySuccess = notifySuccess ?? Notification.ShowSuccess;
        this.notifyError = notifyError ?? Notification.ShowError;
        queue = new DurablePushQueue(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NINA",
                "PsfGuardSync",
                "queue"),
            CreateQueuedClient,
            SetBackgroundStatus);
        imageUploadQueue = new DurableImageUploadQueue(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NINA",
                "PsfGuardSync",
                "image-upload-queue"),
            CreateQueuedClient,
            SetBackgroundStatus);
        queue.RefusedUploadsChanged += QueueRefusedUploadsChanged;
        imageUploadQueue.RefusedUploadsChanged += QueueRefusedUploadsChanged;
        starDetectionReporter = new StarDetectionSettingsReporter(
            CaptureStarDetectionSettings,
            SendStarDetectionSettingsAsync,
            PsfGuardSyncClient.IsMissingStarDetectionRoute,
            PsfGuardSyncClient.IsRefusedStarDetectionProfile,
            message => Logger.Info($"PSF Guard Sync: {message}"));

        TestConnectionCommand = CreateManualCommand(
            () => RunCommandAsync(TestConnectionAsync, "Testing the PSF Guard connection..."),
            CanUseRemote);
        PairCommand = CreateManualCommand(
            () => RunCommandAsync(PairAsync, "Pairing with PSF Guard..."));
        ResetPairingCommand = CreateManualCommand(
            () => RunCommandAsync(
                _ =>
                {
                    settings.ResetPairing();
                    sequenceStatusReporter.RequestRecheck();
                    ClearPairingCode();
                    SetPendingPreview(null);
                    RaisePropertyChanged(nameof(CatalogId));
                    return Task.FromResult(
                        "Pairing reset. Create a new one-time code in PSF Guard Settings "
                        + "(Pair a client), then enter it here. Queued jobs were kept.");
                },
                "Resetting PSF Guard pairing..."),
            () => settings.HasPairingMetadata);
        PushAllCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token =>
                {
                    await CreateOrchestrator().QueueFullMergeAsync(token).ConfigureAwait(false);
                    return "Full Target Scheduler merge queued.";
                },
                "Preparing a full Target Scheduler merge for the queue..."),
            CanUseCatalogSync);
        ReconcileCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token =>
                {
                    var configuration = CaptureSyncConfiguration();
                    var orchestrator = CreateOrchestrator(configuration);
                    var pullBack = RoundTripReconcile;
                    var reconcileProgress = CreateSyncProgress(
                        suppressCompleted: pullBack && configuration.AutoApplyPushes);
                    if (pullBack)
                    {
                        await orchestrator.EnsureRoundTripSupportedAsync(token, reconcileProgress)
                            .ConfigureAwait(false);
                    }

                    var receipt = await orchestrator
                        .ReconcileCatalogAsync(
                            configuration.AutoApplyPushes,
                            token,
                            reconcileProgress)
                        .ConfigureAwait(false);
                    SetPendingPreview(receipt.Applied
                        ? null
                        : new PendingPreviewContext(receipt, configuration));
                    if (!receipt.Applied || !pullBack)
                    {
                        return FormatPushReceipt("Catalog reconcile", receipt);
                    }

                    var pulled = await orchestrator
                        .PullMergedCatalogAsync(token, CreateSyncProgress())
                        .ConfigureAwait(false);
                    return FormatPushReceipt("Catalog reconcile", receipt)
                        + " "
                        + FormatApplyResult("Catalog pull-back", pulled);
                },
                "Starting full catalog reconcile..."),
            CanUseCatalogSync);
        applyPreviewCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token =>
                {
                    var pending = pendingPreview
                        ?? throw new InvalidOperationException("There is no pending PSF Guard preview.");
                    var orchestrator = CreateOrchestrator(pending.Configuration);
                    var pullBack = RoundTripReconcile;
                    var applyProgress = CreateSyncProgress(suppressCompleted: pullBack);
                    if (pullBack)
                    {
                        await orchestrator.EnsureRoundTripSupportedAsync(token, applyProgress)
                            .ConfigureAwait(false);
                    }

                    var receipt = await orchestrator
                        .ApplyPreviewAsync(pending.Receipt, token, applyProgress)
                        .ConfigureAwait(false);
                    SetPendingPreview(null);
                    if (!pullBack)
                    {
                        return FormatPushReceipt("Catalog reconcile", receipt);
                    }

                    var pulled = await orchestrator
                        .PullMergedCatalogAsync(token, CreateSyncProgress())
                        .ConfigureAwait(false);
                    return FormatPushReceipt("Catalog reconcile", receipt)
                        + " "
                        + FormatApplyResult("Catalog pull-back", pulled);
                },
                "Starting PSF Guard preview apply..."),
            () => HasPendingPreview && CanUseRemote());
        forgetPreviewCommand = CreateManualCommand(
            () =>
            {
                var previewId = pendingPreview?.Receipt.PreviewId;
                SetPendingPreview(null);
                SetBackgroundStatus(
                    previewId is null
                        ? "There is no pending PSF Guard preview."
                        : $"Forgot preview {previewId}; PSF Guard will expire it automatically.");
                return Task.CompletedTask;
            },
            () => HasPendingPreview);
        PullMergedCatalogCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token =>
                {
                    var result = await CreateOrchestrator()
                        .PullMergedCatalogAsync(token, CreateSyncProgress())
                        .ConfigureAwait(false);
                    return FormatApplyResult("Catalog pull", result);
                },
                "Starting merged catalog pull..."),
            CanUseCatalogSync);
        PushPlanningCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token =>
                {
                    await CreateOrchestrator().QueuePlanningPushAsync(token).ConfigureAwait(false);
                    return "Planning push queued.";
                },
                "Preparing planning rows for the queue..."),
            CanUseCatalogSync);
        PushGradesCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token =>
                {
                    await CreateOrchestrator().QueueGradePushAsync(token).ConfigureAwait(false);
                    return "Reviewed-grade push queued.";
                },
                "Preparing reviewed grades for the queue..."),
            CanUseCatalogSync);
        PullPlanningCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token =>
                {
                    var result = await CreateOrchestrator()
                        .PullPlanningAsync(token)
                        .ConfigureAwait(false);
                    return FormatApplyResult("Planning pull", result);
                },
                "Pulling planning rows from PSF Guard..."),
            CanUseCatalogSync);
        RefreshProjectsCommand = CreateManualCommand(
            () => RunCommandAsync(RefreshProjectsAsync, "Reading Target Scheduler projects..."),
            () => HasTargetSchedulerDatabase(TargetSchedulerDatabase));
        MoveProjectCommand = CreateManualCommand(
            () => RunCommandAsync(MoveProjectAsync, "Moving the selected project..."),
            () => SelectedProjectToMove is not null && listedDestination == ProjectDestination());
        PullGradesCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token =>
                {
                    var result = await CreateOrchestrator()
                        .PullGradesAsync(token, CreateSyncProgress())
                        .ConfigureAwait(false);
                    return FormatApplyResult("Grade pull", result);
                },
                "Pulling reviewed grades from PSF Guard..."),
            CanUseCatalogSync);
        RetryBlockedCommand = CreateManualCommand(
            () => RunCommandAsync(RetryBlockedAsync, "Retrying blocked PSF Guard jobs..."),
            CanUseRemote);
        RetryRefusedUploadsCommand = CreateManualCommand(
            () => RunCommandAsync(
                RetryRefusedUploadsAsync,
                "Re-queueing uploads that PSF Guard refused..."),
            () => CanUseRemote() && RefusedUploadCount > 0);
        ForgetRefusedUploadsCommand = CreateManualCommand(
            () => RunCommandAsync(
                ForgetRefusedUploadsAsync,
                "Forgetting uploads that PSF Guard refused..."),
            () => CanUseRemote() && RefusedUploadCount > 0);
        StartQueuedUploadsCommand = CreateManualCommand(
            () => RunCommandAsync(
                async token => FormatReleasedUploads(
                    await StartQueuedUploadsAsync(token).ConfigureAwait(false)),
                "Starting queued PSF Guard uploads..."),
            CanUseRemote);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ICommand TestConnectionCommand { get; }

    public ICommand PairCommand { get; }

    public ICommand ResetPairingCommand { get; }

    private string pairingCode = string.Empty;

    /// <summary>One-time code from PSF Guard Settings. Never persisted —
    /// pairing consumes it and stores the returned credential instead.</summary>
    public string PairingCode
    {
        get => pairingCode;
        set
        {
            pairingCode = value ?? string.Empty;
            RaisePropertyChanged();
            RaiseCommandStates();
        }
    }

    public ICommand PushAllCommand { get; }

    public ICommand ReconcileCommand { get; }

    public ICommand ApplyPreviewCommand => applyPreviewCommand;

    public ICommand ForgetPreviewCommand => forgetPreviewCommand;

    public ICommand PullMergedCatalogCommand { get; }

    public ICommand PushPlanningCommand { get; }

    public ICommand PushGradesCommand { get; }

    public ICommand PullPlanningCommand { get; }

    public ICommand PullGradesCommand { get; }

    public ICommand RetryBlockedCommand { get; }

    /// <summary>
    /// Re-queue the uploads PSF Guard refused with 410 Gone for the current
    /// destination, after the project was allowed back or the reject restored.
    /// </summary>
    public ICommand RetryRefusedUploadsCommand { get; }

    /// <summary>
    /// Delete the queue records of uploads PSF Guard refused for the current
    /// destination. The image files stay on disk.
    /// </summary>
    public ICommand ForgetRefusedUploadsCommand { get; }

    /// <summary>
    /// Uploads for the current destination that PSF Guard refused and the
    /// queues hold.
    /// </summary>
    public int RefusedUploadCount => Volatile.Read(ref refusedUploadCount);

    public string RefusedUploadsStatus => RefusedUploadCount switch
    {
        0 => "No uploads are held after a refusal by PSF Guard.",
        1 => "1 upload is held because PSF Guard refused it.",
        var count => $"{count:N0} uploads are held because PSF Guard refused them.",
    };

    public ICommand StartQueuedUploadsCommand { get; }

    public string ServerUrl
    {
        get => settings.ServerUrl;
        set
        {
            if (!string.Equals(settings.ServerUrl, value, StringComparison.Ordinal))
            {
                SetPendingPreview(null);
                ClearPairingCode();
            }

            settings.ServerUrl = value;
            sequenceStatusReporter.RequestRecheck();
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(HasStoredCredential));
            RaisePropertyChanged(nameof(PairingStatus));
            RaiseCommandStates();
            _ = RefreshRefusedUploadCountAsync();
            starDetectionReporter.RequestSend();
        }
    }

    public string CatalogId => settings.CatalogId;

    public bool HasStoredCredential => settings.HasPairingCredential;

    public string PairingStatus => settings.GetPairingAvailability(ServerUrl) switch
    {
        PairingAvailability.Ready => "Paired",
        PairingAvailability.CredentialMissing => "Credential missing; pair with a new code",
        PairingAvailability.ServerChanged => "Server changed; pair again",
        PairingAvailability.CredentialUnavailable => "Credential unavailable",
        _ => "Not paired",
    };

    public string TargetSchedulerDatabase
    {
        get => settings.TargetSchedulerDatabase;
        set
        {
            if (!string.Equals(
                    settings.TargetSchedulerDatabase,
                    value,
                    StringComparison.OrdinalIgnoreCase))
            {
                SetPendingPreview(null);
                ClearProjectList();
            }

            settings.TargetSchedulerDatabase = value;
            RaisePropertyChanged();
            RaiseCommandStates();
        }
    }

    public bool Enabled
    {
        get => settings.Enabled;
        set
        {
            settings.Enabled = value;
            RaisePropertyChanged();
            SetBackgroundStatus(
                value ? "Profile automation is active." : "Profile automation is disabled.");
        }
    }

    public bool AutoPushCaptures
    {
        get => settings.AutoPushCaptures;
        set
        {
            settings.AutoPushCaptures = value;
            RaisePropertyChanged();
        }
    }

    public bool UploadCapturedImages
    {
        get => settings.UploadCapturedImages;
        set
        {
            settings.UploadCapturedImages = value;
            RaisePropertyChanged();
        }
    }

    public bool UploadCalibrationImages
    {
        get => settings.UploadCalibrationImages;
        set
        {
            settings.UploadCalibrationImages = value;
            RaisePropertyChanged();
        }
    }

    public bool DeferImageUploads
    {
        get => settings.DeferImageUploads;
        set
        {
            settings.DeferImageUploads = value;
            RaisePropertyChanged();
        }
    }

    public bool SendStarDetectionSettings
    {
        get => settings.SendStarDetectionSettings;
        set
        {
            settings.SendStarDetectionSettings = value;
            starDetectionReporter.Enabled = value;
            RaisePropertyChanged();
        }
    }

    /// <summary>
    /// Send what the Advanced Sequencer is doing to the paired server. On by
    /// default and independent of <see cref="Enabled"/>.
    /// </summary>
    public bool ReportSequenceActivity
    {
        get => settings.ReportSequenceActivity;
        set
        {
            if (value == settings.ReportSequenceActivity) return;
            settings.ReportSequenceActivity = value;
            sequenceStatusReporter.RequestRecheck();
            RaisePropertyChanged();
        }
    }

    public bool AutoApplyPushes
    {
        get => settings.AutoApplyPushes;
        set
        {
            settings.AutoApplyPushes = value;
            RaisePropertyChanged();
        }
    }

    public bool IncludeThumbnails
    {
        get => settings.IncludeThumbnails;
        set
        {
            settings.IncludeThumbnails = value;
            RaisePropertyChanged();
        }
    }

    public bool RoundTripReconcile
    {
        get => settings.RoundTripReconcile;
        set
        {
            settings.RoundTripReconcile = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(PendingPreviewStatus));
        }
    }

    public string LastStatus
    {
        get => lastStatus;
        private set
        {
            lastStatus = value;
            RaisePropertyChanged();
        }
    }

    public bool HasPendingPreview => pendingPreview is not null;

    public bool IsOperationRunning => Volatile.Read(ref activeOperationId) != 0;

    public bool IsSettingsEditable => !IsOperationRunning;

    public string PendingPreviewStatus
    {
        get
        {
            if (pendingPreview is null)
            {
                return "No pending remote preview.";
            }

            var status = FormatPushReceipt("Catalog reconcile", pendingPreview.Receipt);
            var pullBack = RoundTripReconcile
                ? " Applying it will then pull the merged catalog back into Target Scheduler."
                : string.Empty;
            return pendingPreview.Receipt.ExpiresAt is null
                ? status + pullBack
                : $"{status} Expires {pendingPreview.Receipt.ExpiresAt.Value.LocalDateTime:t}." + pullBack;
        }
    }

    public override Task Initialize()
    {
        profileService.ProfileChanged += ProfileServiceProfileChanged;
        imageSaveMediator.ImageSaved += ImageSaved;
        queue.Start();
        imageUploadQueue.Start();
        WatchStarDetectionSettings(profileService.ActiveProfile);
        starDetectionReporter.Enabled = settings.SendStarDetectionSettings;
        starDetectionReporter.Start();
        _ = RefreshRefusedUploadCountAsync();
        captureWorker = Task.Run(ProcessCaptureWorkAsync);
        StartSequenceReporting();
        SetBackgroundStatus(
            Enabled ? "Profile automation is active." : "Profile automation is disabled.");
        return base.Initialize();
    }

    public override async Task Teardown()
    {
        profileService.ProfileChanged -= ProfileServiceProfileChanged;
        imageSaveMediator.ImageSaved -= ImageSaved;
        WatchStarDetectionSettings(null);
        queue.RefusedUploadsChanged -= QueueRefusedUploadsChanged;
        imageUploadQueue.RefusedUploadsChanged -= QueueRefusedUploadsChanged;
        await StopSequenceReportingAsync().ConfigureAwait(false);
        lifetime.Cancel();
        captureWork.Writer.TryComplete();

        try
        {
            if (captureWorker is not null)
            {
                await captureWorker.ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            Logger.Error(exception);
        }
        finally
        {
            await DisposeQueueAsync(starDetectionReporter).ConfigureAwait(false);
            await DisposeQueueAsync(imageUploadQueue).ConfigureAwait(false);
            await DisposeQueueAsync(queue).ConfigureAwait(false);
            lifetime.Dispose();
        }

        await base.Teardown().ConfigureAwait(false);
    }

    private void ImageSaved(object? sender, ImageSavedEventArgs args)
    {
        try
        {
            if (args.PathToImage is null)
            {
                return;
            }

            var captureSettings = settings.CaptureSnapshot();
            if (!captureSettings.Enabled)
            {
                return;
            }

            var imageType = args.MetaData?.Image?.ImageType;
            if (string.IsNullOrWhiteSpace(imageType))
            {
                SetBackgroundStatus("Skipped saved image without an image type.");
                return;
            }

            var shouldUpload = captureSettings.UploadCapturedImages
                && CaptureImageTypes.ShouldDirectUpload(
                    imageType,
                    captureSettings.UploadCalibrationImages);
            var schedulerPushRequested = captureSettings.AutoPushCaptures
                && CaptureImageTypes.IsLight(imageType);
            var schedulerDatabaseConfigured = !string.IsNullOrWhiteSpace(
                captureSettings.TargetSchedulerDatabase);
            var shouldPushScheduler = schedulerPushRequested
                && schedulerDatabaseConfigured;
            var missingSchedulerDatabase = schedulerPushRequested
                && !HasTargetSchedulerDatabase(captureSettings.TargetSchedulerDatabase);

            if (!shouldUpload && !shouldPushScheduler)
            {
                if (missingSchedulerDatabase)
                {
                    SetBackgroundStatus(
                        "Could not queue Target Scheduler sync for "
                        + $"{Path.GetFileName(args.PathToImage.LocalPath)}; "
                        + "the configured scheduler database was not found.");
                }

                return;
            }

            var imagePath = args.PathToImage.LocalPath;
            var supportedUpload = shouldUpload
                && CaptureImageTypes.IsSupportedImagePath(imagePath);
            if (shouldUpload && !supportedUpload && !shouldPushScheduler)
            {
                var result = missingSchedulerDatabase
                    ? "Could not queue Target Scheduler sync; "
                        + "the configured scheduler database was not found. "
                    : string.Empty;
                result += $"Skipped {Path.GetFileName(imagePath)}; "
                    + "PSF Guard accepts FITS and XISF files.";
                SetBackgroundStatus(result);
                return;
            }

            var work = new PendingCaptureWork(
                captureSettings.RequireQueueDestination(),
                imagePath,
                args.MetaData?.Image?.ExposureStart ?? default,
                supportedUpload,
                shouldUpload && !supportedUpload,
                shouldPushScheduler,
                missingSchedulerDatabase,
                captureSettings.TargetSchedulerDatabase,
                captureSettings.AutoApplyPushes,
                captureSettings.IncludeThumbnails,
                captureSettings.DeferImageUploads,
                TargetSchedulerVersion());
            if (!captureWork.Writer.TryWrite(work))
            {
                SetBackgroundStatus("Skipped saved image because PSF Guard sync is stopping.");
            }
        }
        catch (Exception exception)
        {
            Logger.Error(exception);
            SetBackgroundStatus($"Could not queue saved image: {exception.Message}");
        }
    }

    private SyncOrchestrator CreateOrchestrator()
    {
        return CreateOrchestrator(CaptureSyncConfiguration());
    }

    private SyncOrchestrator CreateOrchestrator(SyncConfiguration configuration)
    {
        var reader = new TargetSchedulerCatalogReader(
            configuration.TargetSchedulerDatabase,
            configuration.TargetSchedulerVersion,
            configuration.ProfileId);
        var writer = new TargetSchedulerCatalogWriter(
            configuration.TargetSchedulerDatabase,
            configuration.ProfileId);
        return new SyncOrchestrator(
            configuration.CatalogId,
            configuration.AutoApplyPushes,
            configuration.IncludeThumbnails,
            () => CreateClient(configuration.ServerUri, configuration.ApiToken),
            reader,
            writer,
            queue,
            configuration.QueueDestination,
            new FlatHistoryCatalog(configuration.TargetSchedulerDatabase));
    }

    private static PsfGuardSyncClient CreateClient(Uri serverUri, string apiToken) =>
        new(new HttpClient(), serverUri, apiToken);

    private PsfGuardSyncClient CreateQueuedClient(RemoteQueueDestination destination) =>
        CreatePairedClient(destination, allowRedirect: true);

    private static PsfGuardSyncClient CreatePairedClient(RemoteQueueDestination destination, bool allowRedirect)
    {
        destination.Validate();
        var apiToken = WindowsCredentialStore.Read(destination.CredentialReference);
        if (string.IsNullOrWhiteSpace(apiToken))
        {
            throw new InvalidOperationException(
                "The pairing credential for this queued job is no longer available.");
        }

        return new PsfGuardSyncClient(
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = allowRedirect }),
            new Uri(destination.ServerUrl, UriKind.Absolute),
            apiToken);
    }

    private RemoteQueueDestination CurrentQueueDestination()
    {
        return settings.CaptureSnapshot().RequireQueueDestination();
    }

    private async Task<string> PairAsync(CancellationToken cancellationToken)
    {
        var pairingTarget = settings.CapturePairingTarget();
        if (!TryGetServerUri(pairingTarget.ServerUrl, out var serverUri))
        {
            throw new InvalidOperationException(
                "Enter an HTTPS PSF Guard server URL. HTTP is allowed only for loopback.");
        }
        if (string.IsNullOrWhiteSpace(PairingCode))
        {
            throw new InvalidOperationException(
                "Enter the pairing code from PSF Guard Settings (Pair a client).");
        }
        var pairingCode = PairingCode.Trim();

        // No API token: the pairing code is the entire authorization.
        using var client = CreateClient(serverUri!, apiToken: string.Empty);
        var paired = await client.PairAsync(
                pairingCode,
                $"{Environment.MachineName} · {pairingTarget.ProfileName}",
                cancellationToken)
            .ConfigureAwait(false);

        await CommitPairingAsync(pairingTarget, paired).ConfigureAwait(false);
        _ = RefreshRefusedUploadCountAsync();
        return $"Paired with {paired.Product} {paired.ProductVersion}; "
            + $"catalog {paired.CatalogName} ({paired.CatalogId}). "
            + "The credential is stored; the code is now used up. "
            + "Use Retry blocked to resume any blocked jobs for this catalog.";
    }

    private async Task<string> TestConnectionAsync(CancellationToken cancellationToken)
    {
        var captureSettings = settings.CaptureSnapshot();
        var destination = captureSettings.RequireQueueDestination();
        using var client = CreateClient(
            new Uri(destination.ServerUrl, UriKind.Absolute),
            captureSettings.RequireApiToken());
        var capabilities = await client.GetCapabilitiesAsync(cancellationToken)
            .ConfigureAwait(false);
        var catalog = capabilities.Catalogs.FirstOrDefault(
            item => string.Equals(item.Id, destination.CatalogId, StringComparison.Ordinal));
        if (catalog is null)
        {
            throw new InvalidOperationException(
                $"PSF Guard did not advertise catalog '{destination.CatalogId}'.");
        }
        if (captureSettings.UploadCapturedImages
            && !capabilities.Capabilities.Contains("image_upload", StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "Remote image upload is disabled for PSF Guard catalog "
                + $"'{destination.CatalogId}'.");
        }

        return $"Connected to {capabilities.Product} {capabilities.ProductVersion}; "
            + $"catalog {catalog.Name} is {(catalog.Writable ? "writable" : "read-only")}.";
    }

    private async Task RunCommandAsync(
        Func<CancellationToken, Task<string>> operation,
        string startingStatus)
    {
        var operationId = Interlocked.Increment(ref nextOperationId);
        lock (statusGate)
        {
            if (activeOperationId != 0)
            {
                return;
            }

            Volatile.Write(ref activeOperationId, operationId);
        }

        RaiseCommandStates();
        try
        {
            SetOperationStatus(operationId, startingStatus);
            var result = await operation(lifetime.Token).ConfigureAwait(false);
            SetOperationStatus(operationId, result);
            notifySuccess(result);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Logger.Error(exception);
            SetOperationStatus(operationId, exception.Message);
            notifyError(exception.Message);
        }
        finally
        {
            lock (statusGate)
            {
                if (activeOperationId == operationId)
                {
                    Volatile.Write(ref activeOperationId, 0);
                }
            }

            RaiseCommandStates();
        }
    }

    private async Task<string> RetryBlockedAsync(CancellationToken cancellationToken)
    {
        var destination = CurrentQueueDestination();
        var imageJobs = await imageUploadQueue
            .RetryBlockedAsync(destination, cancellationToken)
            .ConfigureAwait(false);
        var syncJobs = await queue
            .RetryBlockedAsync(destination, cancellationToken)
            .ConfigureAwait(false);
        return $"Retried {imageJobs} image and {syncJobs} scheduler jobs.";
    }

    private async Task<string> RetryRefusedUploadsAsync(CancellationToken cancellationToken)
    {
        var destination = CurrentQueueDestination();
        var count = await imageUploadQueue
                .RetryRefusedUploadsAsync(destination, cancellationToken)
                .ConfigureAwait(false)
            + await queue
                .RetryRefusedUploadsAsync(destination, cancellationToken)
                .ConfigureAwait(false);
        await RefreshRefusedUploadCountAsync().ConfigureAwait(false);
        return count == 1
            ? "Re-queued 1 upload that PSF Guard refused."
            : $"Re-queued {count:N0} uploads that PSF Guard refused.";
    }

    private async Task<string> ForgetRefusedUploadsAsync(CancellationToken cancellationToken)
    {
        var destination = CurrentQueueDestination();
        var count = await imageUploadQueue
                .ForgetRefusedUploadsAsync(destination, cancellationToken)
                .ConfigureAwait(false)
            + await queue
                .ForgetRefusedUploadsAsync(destination, cancellationToken)
                .ConfigureAwait(false);
        await RefreshRefusedUploadCountAsync().ConfigureAwait(false);
        return (count == 1
                ? "Removed 1 refused upload from the queue."
                : $"Removed {count:N0} refused uploads from the queue.")
            + " The image files are still on disk.";
    }

    private void QueueRefusedUploadsChanged(object? sender, EventArgs args) =>
        _ = RefreshRefusedUploadCountAsync();

    /// <summary>
    /// Count the uploads both queues hold for the current destination after a
    /// refusal. Without a paired destination the count is zero.
    /// </summary>
    private async Task RefreshRefusedUploadCountAsync()
    {
        var count = 0;
        try
        {
            if (CanUseRemote())
            {
                var destination = CurrentQueueDestination();
                count = await imageUploadQueue
                        .CountRefusedUploadsAsync(destination, lifetime.Token)
                        .ConfigureAwait(false)
                    + await queue
                        .CountRefusedUploadsAsync(destination, lifetime.Token)
                        .ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Logger.Debug($"PSF Guard Sync could not count refused uploads: {exception.Message}");
            return;
        }

        Interlocked.Exchange(ref refusedUploadCount, count);
        var dispatcher = Application.Current?.Dispatcher;
        void Raise()
        {
            RaisePropertyChanged(nameof(RefusedUploadCount));
            RaisePropertyChanged(nameof(RefusedUploadsStatus));
            RaiseCommandStates();
        }

        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(Raise);
        }
        else
        {
            Raise();
        }
    }

    public async Task QueueDeferredImageUploadAsync(
        RemoteQueueDestination destination,
        string imagePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Validate();
        if (!CaptureImageTypes.IsSupportedImagePath(imagePath))
        {
            throw new InvalidOperationException(
                $"PSF Guard accepts FITS and XISF files, not {Path.GetExtension(imagePath)}.");
        }

        var worker = captureWorker
            ?? throw new InvalidOperationException("PSF Guard capture sync is not running.");
        var work = new PendingDeferredImageUpload(
            destination,
            imagePath);
        if (!captureWork.Writer.TryWrite(work))
        {
            throw new InvalidOperationException(
                "Could not defer the image because PSF Guard sync is stopping.");
        }

        await Task.WhenAny(work.Persisted.Task, worker)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        if (!work.Persisted.Task.IsCompleted)
        {
            await worker.ConfigureAwait(false);
            throw new InvalidOperationException("PSF Guard capture sync stopped unexpectedly.");
        }

        var failure = await work.Persisted.Task.ConfigureAwait(false);
        if (failure is not null)
        {
            throw new InvalidOperationException(
                "Could not queue the deferred image upload.",
                failure);
        }
    }

    public async Task<int> StartQueuedUploadsAsync(CancellationToken cancellationToken)
    {
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            lifetime.Token);
        var operationToken = linkedCancellation.Token;
        var destination = CurrentQueueDestination();
        var worker = captureWorker
            ?? throw new InvalidOperationException("PSF Guard capture sync is not running.");
        var barrier = new CaptureWorkBarrier();
        if (!captureWork.Writer.TryWrite(barrier))
        {
            throw new InvalidOperationException(
                "Could not start queued uploads because PSF Guard sync is stopping.");
        }

        try
        {
            var completed = await Task.WhenAny(barrier.Reached.Task, worker)
                .WaitAsync(operationToken)
                .ConfigureAwait(false);
            if (completed == worker)
            {
                await worker.ConfigureAwait(false);
                throw new InvalidOperationException("PSF Guard capture sync stopped unexpectedly.");
            }

            var released = await Task.WhenAll(
                    queue.ReleaseDeferredAsync(destination, operationToken),
                    imageUploadQueue.ReleaseDeferredAsync(destination, operationToken))
                .ConfigureAwait(false);
            return released.Sum();
        }
        finally
        {
            barrier.Resume.TrySetResult(true);
        }
    }

    private async Task ProcessCaptureWorkAsync()
    {
        await foreach (var item in captureWork.Reader.ReadAllAsync())
        {
            if (item is CaptureWorkBarrier barrier)
            {
                barrier.Reached.TrySetResult(true);
                await barrier.Resume.Task.ConfigureAwait(false);
                continue;
            }

            if (item is PendingDeferredImageUpload deferredImage)
            {
                try
                {
                    await imageUploadQueue.EnqueueAsync(
                            deferredImage.Destination,
                            deferredImage.ImagePath,
                            deferImageUpload: true,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    deferredImage.Persisted.TrySetResult(null);
                    SetBackgroundStatus("Queued deferred image upload.");
                }
                catch (Exception exception)
                {
                    Logger.Error(exception);
                    deferredImage.Persisted.TrySetResult(exception);
                    SetBackgroundStatus(
                        $"Could not queue deferred image upload: {exception.Message}");
                }

                continue;
            }

            var work = (PendingCaptureWork)item;
            var queued = new List<string>(2);
            var errors = new List<string>(2);
            var dependentUpload = work.UploadImage
                && work.PushScheduler
                && work.AutoApplyPushes;
            var withheldUpload = work.UploadImage
                && work.PushScheduler
                && !work.AutoApplyPushes;
            if (work.PushScheduler)
            {
                try
                {
                    var reader = new TargetSchedulerCatalogReader(
                        work.TargetSchedulerDatabase,
                        work.TargetSchedulerVersion);
                    var writer = new TargetSchedulerCatalogWriter(
                        work.TargetSchedulerDatabase);
                    var orchestrator = new SyncOrchestrator(
                        work.Destination.CatalogId,
                        work.AutoApplyPushes,
                        work.IncludeThumbnails,
                        () => CreateQueuedClient(work.Destination),
                        reader,
                        writer,
                        queue,
                        work.Destination);
                    await orchestrator.QueueCapturedImageAsync(
                            work.ImagePath,
                            work.ExposureStart,
                            dependentUpload,
                            dependentUpload && work.DeferImageUpload,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    queued.Add(dependentUpload && work.DeferImageUpload
                        ? "scheduler sync with deferred image upload"
                        : dependentUpload
                            ? "scheduler sync with dependent image upload"
                            : "scheduler sync");
                }
                catch (Exception exception)
                {
                    Logger.Error(exception);
                    errors.Add($"scheduler sync: {exception.Message}");
                }
            }
            else if (work.UploadImage && !work.MissingSchedulerDatabase)
            {
                try
                {
                    await imageUploadQueue.EnqueueAsync(
                            work.Destination,
                            work.ImagePath,
                            work.DeferImageUpload,
                            CancellationToken.None)
                        .ConfigureAwait(false);
                    queued.Add(work.DeferImageUpload
                        ? "deferred image upload"
                        : "image upload");
                }
                catch (Exception exception)
                {
                    Logger.Error(exception);
                    errors.Add($"image upload: {exception.Message}");
                }
            }

            if (withheldUpload)
            {
                errors.Add(
                    "image upload: enable automatic preview apply when scheduler sync is enabled");
            }

            var result = queued.Count > 0
                ? $"Queued {string.Join(" and ", queued)}."
                : string.Empty;
            if (work.SkippedUnsupportedUpload)
            {
                result += " Skipped unsupported image upload.";
            }

            if (work.MissingSchedulerDatabase)
            {
                if (work.PushScheduler)
                {
                    result += " Waiting for the configured scheduler database.";
                }
                else
                {
                    errors.Add(
                        "scheduler sync and dependent image upload: configure a scheduler database");
                }
            }

            if (errors.Count > 0)
            {
                result += $" Could not queue {string.Join("; ", errors)}.";
            }

            SetBackgroundStatus(result.Trim());
        }
    }

    private static bool HasTargetSchedulerDatabase(string databasePath) =>
        !string.IsNullOrWhiteSpace(databasePath)
        && File.Exists(databasePath);

    private void ProfileServiceProfileChanged(object? sender, EventArgs args)
    {
        ClearProjectList();
        SetPendingPreview(null);
        ClearPairingCode();
        settings.EnsurePairingMetadata();
        sequenceStatusReporter.RequestRecheck();
        foreach (var property in new[]
        {
            nameof(ServerUrl),
            nameof(CatalogId),
            nameof(TargetSchedulerDatabase),
            nameof(HasStoredCredential),
            nameof(PairingStatus),
            nameof(Enabled),
            nameof(AutoPushCaptures),
            nameof(UploadCapturedImages),
            nameof(UploadCalibrationImages),
            nameof(DeferImageUploads),
            nameof(SendStarDetectionSettings),
            nameof(ReportSequenceActivity),
            nameof(AutoApplyPushes),
            nameof(IncludeThumbnails),
            nameof(RoundTripReconcile),
        })
        {
            RaisePropertyChanged(property);
        }

        RaiseCommandStates();
        _ = RefreshRefusedUploadCountAsync();
        WatchStarDetectionSettings(profileService.ActiveProfile);
        starDetectionReporter.Enabled = settings.SendStarDetectionSettings;
        starDetectionReporter.RequestSend();
    }

    /// <summary>
    /// The active profile's star-detection settings and its paired catalog,
    /// or null when the profile is not paired with the selected server.
    /// </summary>
    private StarDetectionSettingsCapture? CaptureStarDetectionSettings()
    {
        var snapshot = settings.CaptureSnapshot();
        if (!settings.IsPairedForServer(snapshot.ServerUrl))
        {
            return null;
        }

        var destination = snapshot.RequireQueueDestination();
        var profile = profileService.ActiveProfile;
        var report = StarDetectionProfileReader.Read(
            profile,
            StarDetectionProfileReader.NinaVersion(),
            StarDetectionProfileReader.HocusFocusVersion(),
            DateTimeOffset.UtcNow);
        if (profile.Id != snapshot.ProfileId || profileService.ActiveProfile.Id != profile.Id)
        {
            throw new InvalidOperationException(
                "The active N.I.N.A. profile changed while PSF Guard read its star-detection settings.");
        }

        return new StarDetectionSettingsCapture(
            $"{destination.ServerUrl}\n{destination.CatalogId}",
            report,
            destination);
    }

    private async Task SendStarDetectionSettingsAsync(
        StarDetectionSettingsCapture capture,
        CancellationToken cancellationToken)
    {
        var destination = (RemoteQueueDestination)capture.Destination!;
        using var client = CreateQueuedClient(destination);
        await client
            .SendStarDetectionProfileAsync(destination.CatalogId, capture.Report, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Checks the star-detection settings again whenever one of the profile's
    /// settings groups that holds them reports a change. The once-a-minute
    /// check covers changes N.I.N.A. does not report.
    /// </summary>
    private void WatchStarDetectionSettings(IProfile? profile)
    {
        lock (watchedStarDetectionSettings)
        {
            foreach (var watched in watchedStarDetectionSettings)
            {
                watched.PropertyChanged -= StarDetectionSettingChanged;
            }

            watchedStarDetectionSettings.Clear();
            if (profile is null)
            {
                return;
            }

            try
            {
                foreach (var group in new INotifyPropertyChanged?[]
                {
                    profile.ImageSettings,
                    profile.FocuserSettings,
                    profile.TelescopeSettings,
                    profile.CameraSettings,
                    profile.ApplicationSettings,
                    profile.PluginSettings,
                })
                {
                    if (group is null)
                    {
                        continue;
                    }

                    group.PropertyChanged += StarDetectionSettingChanged;
                    watchedStarDetectionSettings.Add(group);
                }
            }
            catch (Exception exception)
            {
                // The once-a-minute check still finds changes.
                Logger.Error(exception);
            }
        }
    }

    private void StarDetectionSettingChanged(object? sender, PropertyChangedEventArgs args) =>
        starDetectionReporter.RequestSend();

    private bool CanUseRemote() =>
        settings.IsPairedForServer(ServerUrl)
        && TryGetServerUri(ServerUrl, out _);

    private bool CanUseCatalogSync() =>
        CanUseRemote() && !string.IsNullOrWhiteSpace(TargetSchedulerDatabase);

    private static bool TryGetServerUri(string value, out Uri? serverUri)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out serverUri))
        {
            return false;
        }

        return serverUri.Scheme == Uri.UriSchemeHttps
            || (serverUri.Scheme == Uri.UriSchemeHttp && serverUri.IsLoopback);
    }

    private async Task CommitPairingAsync(PairingTarget target, PairResponse paired)
    {
        void CommitPairing()
        {
            PairingCode = string.Empty;
            settings.StorePairing(target, paired.CatalogId, paired.Token);
            starDetectionReporter.RequestSend();
            sequenceStatusReporter.RequestRecheck();
            SetPendingPreview(null);
            RaisePropertyChanged(nameof(CatalogId));
            RaisePropertyChanged(nameof(HasStoredCredential));
            RaisePropertyChanged(nameof(PairingStatus));
            RaiseCommandStates();
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            await dispatcher.InvokeAsync(CommitPairing).Task.ConfigureAwait(false);
            return;
        }

        CommitPairing();
    }

    private void ClearPairingCode()
    {
        if (pairingCode.Length == 0)
        {
            return;
        }

        pairingCode = string.Empty;
        RaisePropertyChanged(nameof(PairingCode));
    }

    private AsyncRelayCommand CreateManualCommand(
        Func<Task> execute,
        Func<bool>? canExecute = null)
    {
        var command = new AsyncRelayCommand(
            execute,
            () => !IsOperationRunning && (canExecute?.Invoke() ?? true));
        manualCommands.Add(command);
        return command;
    }

    private void SetOperationStatus(long operationId, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        long sequence;
        lock (statusGate)
        {
            if (operationId == 0 || activeOperationId != operationId)
            {
                return;
            }

            sequence = ++nextStatusSequence;
        }

        Logger.Info($"PSF Guard Sync: {value}");
        DispatchStatus(sequence, value);
    }

    private void SetBackgroundStatus(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            Logger.Info($"PSF Guard Sync: {value}");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        long sequence;
        lock (statusGate)
        {
            if (activeOperationId != 0)
            {
                return;
            }

            sequence = ++nextStatusSequence;
        }

        DispatchStatus(sequence, value);
    }

    private void DispatchStatus(long sequence, string value)
    {
        void ApplyStatus()
        {
            if (sequence <= Volatile.Read(ref displayedStatusSequence))
            {
                return;
            }

            Interlocked.Exchange(ref displayedStatusSequence, sequence);
            LastStatus = value;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(ApplyStatus);
        }
        else
        {
            ApplyStatus();
        }
    }

    private IProgress<SyncProgress> CreateSyncProgress(bool suppressCompleted = false)
    {
        var operationId = Volatile.Read(ref activeOperationId);
        return new CallbackProgress<SyncProgress>(
            update =>
            {
                if (!suppressCompleted || update.Stage != SyncProgressStage.Completed)
                {
                    SetOperationStatus(operationId, update.Message);
                }
            });
    }

    private void SetPendingPreview(PendingPreviewContext? pending)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(() => SetPendingPreview(pending));
            return;
        }

        if (pending is not null && !MatchesCurrentConfiguration(pending.Configuration))
        {
            return;
        }

        pendingPreview = pending;
        RaisePropertyChanged(nameof(HasPendingPreview));
        RaisePropertyChanged(nameof(PendingPreviewStatus));
        RaiseCommandStates();
    }

    internal void RefreshPairingState() => RaiseCommandStates();

    private void RaiseCommandStates()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            _ = dispatcher.BeginInvoke(RaiseCommandStates);
            return;
        }

        RaisePropertyChanged(nameof(IsOperationRunning));
        RaisePropertyChanged(nameof(IsSettingsEditable));
        RaisePropertyChanged(nameof(HasStoredCredential));
        RaisePropertyChanged(nameof(PairingStatus));
        foreach (var command in manualCommands)
        {
            command.RaiseCanExecuteChanged();
        }
    }

    private static string TargetSchedulerVersion()
    {
        var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(
            item => string.Equals(
                item.GetName().Name,
                "NINA.Plugin.TargetScheduler",
                StringComparison.OrdinalIgnoreCase));
        return assembly?.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version
            ?? assembly?.GetName().Version?.ToString()
            ?? "unknown";
    }

    private static string FormatApplyResult(string label, ApplyResult result) =>
        $"{label}: {result.Inserted} inserted, {result.Updated} updated, "
        + $"{result.Unchanged} unchanged, {result.Skipped} skipped."
        + (result.DeletedProjectsSummary is null ? string.Empty : " " + result.DeletedProjectsSummary)
        + (result.DeletedTemplatesSummary is null ? string.Empty : " " + result.DeletedTemplatesSummary)
        + (result.MergedTemplatesSummary is null ? string.Empty : " " + result.MergedTemplatesSummary)
        + (result.FlatHistory is null ? string.Empty : " " + result.FlatHistory.Summary);

    private static string FormatReleasedUploads(int count) => count switch
    {
        0 => "No deferred uploads.",
        1 => "Released 1 deferred upload.",
        _ => $"Released {count} deferred uploads.",
    };

    private static string FormatPushReceipt(string label, PushReceipt receipt)
    {
        var message = receipt.Applied
            ? $"{label} applied in PSF Guard"
            : $"{label} preview {receipt.PreviewId} is ready in PSF Guard";
        if (!receipt.TryGetChangeCounts(out var inserted, out var updated))
        {
            return $"{message}."
                + (receipt.FlatHistory is null ? string.Empty : " " + receipt.FlatHistory.Summary);
        }

        return message
            + (receipt.Applied
                ? $": {inserted} inserted, {updated} updated."
                : $": {inserted} to insert, {updated} to update.")
            + (receipt.FlatHistory is null ? string.Empty : " " + receipt.FlatHistory.Summary);
    }

    private void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private static async Task DisposeQueueAsync(IAsyncDisposable queue)
    {
        try
        {
            await queue.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Logger.Error(exception);
        }
    }

    private abstract record CaptureWorkItem;

    private sealed record CaptureWorkBarrier : CaptureWorkItem
    {
        public TaskCompletionSource<bool> Reached { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Resume { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record PendingDeferredImageUpload(
        RemoteQueueDestination Destination,
        string ImagePath) : CaptureWorkItem
    {
        public TaskCompletionSource<Exception?> Persisted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record PendingCaptureWork(
        RemoteQueueDestination Destination,
        string ImagePath,
        DateTime ExposureStart,
        bool UploadImage,
        bool SkippedUnsupportedUpload,
        bool PushScheduler,
        bool MissingSchedulerDatabase,
        string TargetSchedulerDatabase,
        bool AutoApplyPushes,
        bool IncludeThumbnails,
        bool DeferImageUpload,
        string TargetSchedulerVersion) : CaptureWorkItem;

    private SyncConfiguration CaptureSyncConfiguration()
    {
        var captureSettings = settings.CaptureSnapshot();
        var destination = captureSettings.RequireQueueDestination();
        if (!HasTargetSchedulerDatabase(captureSettings.TargetSchedulerDatabase))
        {
            throw new InvalidOperationException(
                "A Target Scheduler database is required for catalog sync actions.");
        }

        return new SyncConfiguration(
            new Uri(destination.ServerUrl, UriKind.Absolute),
            destination.CatalogId,
            captureSettings.RequireApiToken(),
            captureSettings.TargetSchedulerDatabase,
            captureSettings.AutoApplyPushes,
            captureSettings.IncludeThumbnails,
            TargetSchedulerVersion(),
            destination,
            captureSettings.ProfileId);
    }

    private bool MatchesCurrentConfiguration(SyncConfiguration configuration) =>
        Uri.TryCreate(ServerUrl, UriKind.Absolute, out var serverUri)
        && serverUri == configuration.ServerUri
        && string.Equals(CatalogId, configuration.CatalogId, StringComparison.Ordinal)
        && string.Equals(
            settings.CredentialReference,
            configuration.QueueDestination.CredentialReference,
            StringComparison.Ordinal)
        && string.Equals(
            TargetSchedulerDatabase,
            configuration.TargetSchedulerDatabase,
            StringComparison.OrdinalIgnoreCase)
        // The writer places waiting rows in this profile.
        && profileService.ActiveProfile?.Id == configuration.ProfileId;

    private sealed record PendingPreviewContext(
        PushReceipt Receipt,
        SyncConfiguration Configuration);

    private sealed record SyncConfiguration(
        Uri ServerUri,
        string CatalogId,
        string ApiToken,
        string TargetSchedulerDatabase,
        bool AutoApplyPushes,
        bool IncludeThumbnails,
        string TargetSchedulerVersion,
        RemoteQueueDestination QueueDestination,
        Guid ProfileId);

    private sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}
