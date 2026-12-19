namespace WinCon;

// Process-scoped state survives an address change. Only the HTTP listener is rebuilt.
internal sealed class WinConFeatures : IAsyncDisposable
{
    private readonly WinConSettings settings;
    private readonly MutationHistory history;
    private readonly SystemLifecycle? lifecycle;
    private readonly Serilog.ILogger logger;
    private readonly SemaphoreSlim screen = new(1, 1);
    private readonly SemaphoreSlim slots;
    private readonly AppOperations? apps;
    private readonly CaptureHistory captures;
    private readonly UiWorker? worker;
    private readonly FileApi? files;
    private readonly ScreenEndpoints? screens;
    private readonly UiEndpoint? ui;
    private readonly InputEndpoints? inputs;
    private readonly ProcessEndpoint? processes;
    private readonly DesktopNotices? notices;
    private readonly NoticeEndpoint? notice;
    private readonly CommandEndpoints? commands;
    private readonly List<string> capabilities = ["health"];
    private readonly bool localOnly;
    private readonly bool appManagesSlots;

    internal WinConFeatures(WinConLayout layout, WinConSettings settings, V2Settings options,
        MutationHistory history, SystemLifecycle lifecycle, Serilog.ILogger logger, CancellationToken stopping
#if WINCON_VALIDATION
        , ValidationHost validation
#endif
        )
    {
#if WINCON_VALIDATION
        int stage = validation.Stage;
        var fixtures = validation.Targets;
#else
        const int stage = 9;
        int[]? fixtures = null;
#endif
        this.settings = settings;
        this.history = history;
        this.logger = logger;
        localOnly = fixtures != null;
        slots = new SemaphoreSlim(options.MaxConcurrentRequests, options.MaxConcurrentRequests);
        captures = new CaptureHistory(options, TimeProvider.System);
        appManagesSlots = stage >= 6;
        if (stage >= 2)
        {
            // The load generator is a process-test target, never an app target.
            var appFixtures = stage >= 3 ? fixtures?.Where(id => ProcessSampling.Read(id, true)?.Name == "WinConStage2Fixture").ToArray() : fixtures;
            apps = new AppOperations(options, history, appFixtures, screen, appManagesSlots ? slots : null,
                layout.Work);
            capabilities.AddRange(["requests", "app"]);
        }
        if (stage >= 3)
        {
            processes = new ProcessEndpoint(options.ProcessSampleIntervalMs, fixtures, stopping);
            capabilities.Add("process");
        }
        if (stage >= 4)
        {
#if STAGE4_TEST
            Func<DisplayLayout> read = ScreenFixture.Read;
            screens = new ScreenEndpoints(screen, captures, read, ScreenFixture.CopyPixels);
#else
            Func<DisplayLayout> read = DisplayLayout.Read;
            screens = new ScreenEndpoints(screen, captures, read, DisplayLayout.CopyPixels);
#endif
            capabilities.Add("screen");
            if (stage >= 5)
            {
                inputs = new InputEndpoints(options, history, screen, slots, captures, screens, read, stopping);
                capabilities.Add("input");
            }
            if (stage >= 7)
            {
                notices = new DesktopNotices(options.DisplayLanguage);
                files = new FileApi(layout, settings, options, history, logger, stopping, notices.AskAsync);
                capabilities.AddRange(["file", "file_transfer", "job"]);
            }
            if (stage >= 8)
            {
                worker = new UiWorker();
                ui = new UiEndpoint(settings, worker, screen, read, captures);
                capabilities.Add("ui");
            }
        }
        if (stage >= 9)
        {
            this.lifecycle = lifecycle;
            capabilities.Add("system");
            commands = new CommandEndpoints(layout.Root, history);
            files?.AttachCommandJobs(commands);
            capabilities.Add("command");
            notice = new NoticeEndpoint(history, notices!.ShowAsync);
            capabilities.AddRange(["notice", "archive_password_prompt"]);
        }
    }

    internal WebApplication Build(ListenerBinding binding, long started)
    {
        var app = WinConHttp.Create(binding, settings.Port, logger,
            address => TailscaleBinding.IsTailscaleIPv4(address) && (!localOnly || binding.Address.Equals(address)),
            settings.FileTransferBytes, lifecycle);
        if (apps != null)
        {
            app.Use(CountRequests);
            app.MapPost("/app", apps.HandleAsync);
        }
        if (processes != null) app.MapGet("/process", (Delegate)processes.HandleAsync);
        screens?.Map(app);
        if (ui != null) app.MapPost("/ui", (Delegate)ui.HandleAsync);
        if (inputs != null) app.MapPost("/input", inputs.HandleAsync);
        files?.Map(app);
        if (notice != null) app.MapPost("/notice", (Delegate)notice.HandleAsync);
        if (commands != null) commands.MapCommandOnly(app);
        else if (lifecycle != null) ReservedCommandEndpoints.MapCommand(app);
        WinConHttp.MapCommon(app, started, capabilities, lifecycle, apps == null ? null : history);
        return app;
    }

    private async Task CountRequests(HttpContext context, RequestDelegate next)
    {
        var endpoint = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        if (endpoint is "/health" or "/system" or "/requests" or "/input" or "/job/{id}/cancel" ||
            (appManagesSlots && endpoint == "/app"))
        {
            await next(context);
            return;
        }
        if (!slots.Wait(0))
        {
            await ApiReply.Failure(context, "busy", "Concurrent request limit reached.").ExecuteAsync(context);
            return;
        }
        try { await next(context); }
        finally { slots.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (files != null) await files.DisposeAsync();
        }
        finally
        {
            try
            {
                try { if (notices != null) await notices.DisposeAsync(); }
                finally { if (worker != null) await worker.DisposeAsync(); }
            }
            finally
            {
                commands?.Dispose();
                captures.Dispose();
                apps?.Dispose();
                slots.Dispose();
                screen.Dispose();
            }
        }
    }
}
