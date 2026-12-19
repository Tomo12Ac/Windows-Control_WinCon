namespace WinCon;

// Compiled into test builds only. A packaged host takes no stage arguments or controller pipe.
internal sealed class ValidationHost(int stage, int[]? targets, bool successor = false)
{
    public int Stage { get; } = stage;
    public int[]? Targets { get; } = targets;
    public int? ExitCode { get; private init; }
    private bool ready;

    public static ValidationHost Parse(string[] args, RestartResult? restarted)
    {
        static ValidationHost Exit(int code) => new(0, null) { ExitCode = code };
        if (args is ["--v21-checks"]) return Exit(V21Checks.RunAsync().GetAwaiter().GetResult());
        if (args is ["--v21-prompt-check"]) return Exit(V21Checks.CancelDialogAsync().GetAwaiter().GetResult());
        if (args is ["--v21-visible"] or ["--v21-windows"])
            return Exit(V21Checks.VisibleAsync(args[0] == "--v21-windows").GetAwaiter().GetResult());

#if STAGE3_TEST
        if (args is ["--process-checks"]) return Exit(ProcessChecks.Run());
#endif
#if STAGE4_TEST
        if (args is ["--protected-fixture-check", var pidText] && int.TryParse(pidText, out int fixture) && fixture > 0)
            return Exit(AppChecks.ProtectedFixture(fixture).GetAwaiter().GetResult());
        if (args is ["--calculator-check", var idText] && int.TryParse(idText, out int calculator) && calculator > 0)
            return Exit(AppChecks.Calculator(calculator));
        if (args is ["--stage9-rebind"] && Console.IsInputRedirected)
            return new(9, []) { RebindCheck = true };
        if (args is ["--capture-budget-checks"])
        {
            ScreenFixture.CheckDefaultBudget();
            return Exit(0);
        }
        if (restarted != null) return new(9, [], true);
        int[]? targets = [];
        int stage = args switch
        {
            ["--stage4"] => 4, ["--stage5-test"] => 5, ["--stage6-test"] => 6,
            ["--stage7-test"] => 7, ["--stage8-test"] => 8,
            ["--stage9-test"] or ["--stage9-test", _, _] => 9, _ => 0
        };
#else
        if (restarted != null) return new(9, null, true);
        int[]? targets = null;
        int stage = args switch
        {
            ["--stage1"] => 1, ["--stage2"] or ["--stage2-local", _, ..] => 2,
            ["--stage3"] or ["--stage3-local", _, ..] => 3, ["--stage4"] => 4,
            ["--stage5"] => 5, ["--stage6"] => 6, ["--stage7"] => 7,
            ["--stage8"] => 8, ["--stage9"] => 9, _ => 0
        };
#endif
        if (stage != 0 && args.Length > 1)
        {
            if (args.Skip(1).Any(a => !int.TryParse(a, out var id) || id <= 0)) return Exit(2);
            targets = args.Skip(1).Select(int.Parse).ToArray();
        }
        return stage == 0 || (stage != 9 && !Console.IsInputRedirected) ? Exit(2) : new(stage, targets);
    }

    public void Validate(WinConSettings settings, V2Settings options)
    {
        if (settings.Port != DevelopmentLayout.Port)
            throw new InvalidDataException("Unexpected validation port.");
#if STAGE4_TEST
        if (Stage is 6 or 9) ScreenFixture.CheckAppReplies(options);
        if (Stage >= 8) ScreenFixture.CheckStage8();
#endif
    }

    public void Ready()
    {
        if (!ready && !successor) Console.WriteLine("READY");
        ready = true;
    }

#if STAGE4_TEST
    public bool RebindCheck { get; private init; }
    private bool offline;
    public Task<ListenerBinding?> DiscoverAsync(CancellationToken token) =>
        offline ? Task.FromResult<ListenerBinding?>(null) : TailscaleBinding.DiscoverAsync(token);

    // Only the fixture drops its own listener. Windows networking stays untouched.
    public async Task CheckRebindAsync(ListenerSupervisor listener, CancellationToken token)
    {
        await listener.RefreshAsync(token);
        if (await Console.In.ReadLineAsync(token) != "detach") return;
        offline = true;
        await listener.RefreshAsync(token);
        Console.WriteLine("DETACHED");
        if (await Console.In.ReadLineAsync(token) != "restore") return;
        offline = ready = false;
        await listener.RefreshAsync(token);
        await Console.In.ReadLineAsync(token);
    }
#endif

    public void WatchController(CancellationTokenSource stopping)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                Console.ReadLine();
                await stopping.CancelAsync();
            }
            catch (ObjectDisposedException) { } // The server already stopped through /system.
        });
    }
}
