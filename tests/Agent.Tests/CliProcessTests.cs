using Agent.App;
using Agent.Core.State;
using Agent.Core.Engine.FrontDesk;
using System.Diagnostics;
using System.Text.Json;
using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Tools;

namespace Agent.Tests;

public sealed class CliProcessTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("CLI 日本語 ");
    private string Marker => Path.Combine(_root.FullName, "started");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Shell => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe")
        : "/bin/sh";

    private static string[] Script(string windows, string unix) => OperatingSystem.IsWindows()
        ? ["-NoProfile", "-NonInteractive", "-Command", windows]
        : ["-c", unix];

    private string[] Slow(string marker) => Script(
        $"[IO.File]::WriteAllText('{marker.Replace("'", "''")}', [string]$PID); Start-Sleep 30",
        "echo $$ > \"$1\"; exec sleep 30").Concat(OperatingSystem.IsWindows() ? [] : new[] { "test", marker }).ToArray();

    private CliToolRunner Runner(int timeout = 60) => new(new ToolRegistry(
        [new ToolDefinition { Id = "test", Path = Shell, TimeoutSeconds = timeout }]), _root.FullName);

    private ToolSetup Setup(params string[][] scripts)
    {
        var config = Path.Combine(_root.FullName, "tools.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new ToolCatalog
        {
            Tools = scripts.Select((args, i) => new ToolDefinition
            {
                Id = i.ToString(), Path = Shell, VersionArgs = [.. args], AllowedArguments = ["only"]
            }).ToList()
        }));
        return ToolSetup.Load([config]);
    }

    private static string[] WriteMarker() => Script("Set-Content started ok", "echo ok > started");

    private CliToolRunner ProtectedRunner(ToolApprovalService? approvals) =>
        new(new ToolRegistry([new ToolDefinition { Id = "test", Path = Shell, RequiresApproval = true }]),
            _root.FullName, approvals);

    [Fact]
    public async Task ApprovalCoversOnlyTheDisplayedInvocation()
    {
        var setup = Setup(Script("exit 1", "exit 1"));
        var tool = setup.Registry.GetRequired("0");
        tool.RequiresApproval = true;
        tool.AllowedArguments.Clear();
        await setup.ValidateAsync(Token);
        Assert.True(setup.IsUsable("0"));

        var args = WriteMarker();
        var run = setup.CreateRunner(_root.FullName).RunAsync("0", args, Token);
        var request = Assert.Single(setup.Approvals.Requests);
        Assert.Contains("started", request.Details);
        Assert.Contains(_root.FullName, request.Details);
        Assert.False(File.Exists(Marker));
        args[^1] = "exit 1";
        Assert.True(setup.Approvals.Respond(request.Id, ApprovalResponse.Approve));
        Assert.False(setup.Approvals.Respond(request.Id, ApprovalResponse.Approve));
        Assert.Equal(0, (await run).ExitCode);
        Assert.True(File.Exists(Marker));
        Assert.Empty(setup.Approvals.Requests);
    }

    [Theory]
    [InlineData(ApprovalResponse.Reject)]
    [InlineData(ApprovalResponse.Cancel)]
    public async Task NegativeResponseDoesNotStartProcess(ApprovalResponse response)
    {
        var service = new ToolApprovalService();
        var run = ProtectedRunner(service).RunAsync("test", WriteMarker(), Token);
        var request = Assert.Single(service.Requests);
        Assert.True(service.Respond(request.Id, response));
        await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.False(service.Respond(request.Id, ApprovalResponse.Approve));
        Assert.Empty(service.Requests);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task ForbiddenOperationCannotBeApproved()
    {
        var service = new ToolApprovalService();
        var notifications = 0;
        service.Changed += () => notifications++;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.EnforceAsync(ToolAccess.Deny, "test", "禁止操作", Token));
        Assert.Equal(0, notifications);
    }

    [Fact]
    public async Task TimeoutOrMissingApprovalServiceFailsClosed()
    {
        var service = new ToolApprovalService(TimeSpan.FromMilliseconds(50));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProtectedRunner(service).RunAsync("test", WriteMarker(), Token));
        Assert.Contains("タイムアウト", error.Message);
        Assert.Empty(service.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ProtectedRunner(null).RunAsync("test", WriteMarker(), Token));
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopWithdrawsPendingRequest(bool shutdown)
    {
        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var service = new ToolApprovalService();
        var run = ProtectedRunner(service).RunAsync("test", WriteMarker(), cycle.Token);
        var request = Assert.Single(service.Requests);
        if (shutdown) service.Stop();
        else cycle.Cancel();
        Assert.False(service.Respond(request.Id, ApprovalResponse.Approve));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(service.Requests);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task CycleCancellationDuringApprovalWinsBeforeLaunch()
    {
        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var service = new ToolApprovalService();
        service.Changed += () =>
        {
            if (service.Requests.SingleOrDefault() is not { } request) return;
            Assert.True(service.Respond(request.Id, ApprovalResponse.Approve));
            cycle.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ProtectedRunner(service).RunAsync("test", WriteMarker(), cycle.Token));
        Assert.False(File.Exists(Marker));
    }

    private async Task<Process> StartedAsync()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        while (true)
        {
            await Task.Delay(20, limit.Token);
            try
            {
                if (int.TryParse(File.ReadAllText(Marker), out var pid))
                    return Process.GetProcessById(pid);
            }
            catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task CapturesBothStreamsAndExitCode(int code)
    {
        var args = Script(
            $"[Console]::OutputEncoding = [Text.Encoding]::UTF8; [Console]::WriteLine('結果'); [Console]::Error.WriteLine('err'); Set-Content marker ok; exit {code}",
            $"echo 結果; echo err >&2; touch marker; exit {code}");
        var result = await Runner().RunAsync("test", args, Token);
        Assert.Equal(code, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal("結果", result.StandardOutput.Trim());
        Assert.Equal("err", result.StandardError.Trim());
        Assert.True(File.Exists(Path.Combine(_root.FullName, "marker")));
    }

    [Fact]
    public async Task TimeoutWaitsForExit()
    {
        var run = Runner(3).RunAsync("test", Slow(Marker), Token);
        using var process = await StartedAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(6), Token);
        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.True(process.HasExited);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeadlineIncludesPipesInheritedAfterParentExit(bool cancel)
    {
        // 親をテスト側で観測してから子を起動させる。子はパイプを保持したまま
        // 実行結果の返却を待ち、生き残っていれば完了印を書く。
        var args = Script(
            "Set-Content started $PID -Encoding Ascii; " +
            "while (!(Test-Path launch)) { Start-Sleep -Milliseconds 20 }; " +
            "$p = Start-Process cmd.exe '/d /c child.cmd' -NoNewWindow -PassThru; " +
            "Set-Content child $p.Id -Encoding Ascii",
            "echo $$ > started; while [ ! -f launch ]; do sleep .02; done; " +
            "(for i in 1 2 3 4 5 6 7 8; do [ -f returned ] && break; sleep 1; done; " +
            "echo continued > done) & echo $! > child");
        string FileInRoot(string name) => Path.Combine(_root.FullName, name);
        File.WriteAllLines(FileInRoot("child.cmd"),
        [
            "@echo off",
            "for /L %%i in (1,1,8) do (",
            "  if exist returned goto done",
            "  ping -n 2 127.0.0.1 >nul",
            ")",
            ":done",
            "echo continued > done"
        ]);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = Runner(cancel ? 60 : 4).RunAsync("test", args, source.Token);
        using var parent = await StartedAsync();
        File.WriteAllText(FileInRoot("launch"), "");
        await parent.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        using var child = Process.GetProcessById(int.Parse(File.ReadAllText(FileInRoot("child"))));
        Assert.False(run.IsCompleted);
        Assert.False(child.HasExited);
        if (cancel)
        {
            source.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => run.WaitAsync(TimeSpan.FromSeconds(6), Token));
            Assert.Equal(source.Token, error.CancellationToken);
        }
        else
        {
            var result = await run.WaitAsync(TimeSpan.FromSeconds(6), Token);
            Assert.True(result.TimedOut);
        }
        var exited = child.HasExited;
        File.WriteAllText(FileInRoot("returned"), "");
        await Task.Delay(1500, Token);
        Assert.False(File.Exists(FileInRoot("done")));
        Assert.True(exited);
    }

    [Fact]
    public async Task PreCancelledFunctionDoesNotStart()
    {
        var function = new CliToolFunction(Runner(), "test");
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => function.RunAsync(Slow(Marker), source.Token));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task CancellationStopsValidationAndSkipsRemainingTools()
    {
        var next = Marker + "2";
        var setup = Setup(Slow(Marker), Slow(next));
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = setup.ValidateAsync(source.Token);
        using var process = await StartedAsync();
        source.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5), Token));
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.True(process.HasExited);
        Assert.False(File.Exists(next));
        Assert.All(setup.AllStatuses, status => Assert.Equal(ToolStatus.Unknown, status.Status));
    }

    [Fact]
    public async Task ValidationDistinguishesSuccessFailureAndTimeout()
    {
        var setup = Setup(Script("echo version", "echo version"), Script("exit 7", "exit 7"), Slow(Marker));
        var run = setup.ValidateAsync(Token);
        using var process = await StartedAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(15), Token);
        Assert.True(process.HasExited);
        Assert.True(setup.IsUsable("0"));
        Assert.Equal("version", setup.GetStatus("0").Detail);
        Assert.Equal(ToolStatus.Error, setup.GetStatus("1").Status);
        Assert.Contains("終了コード 7", setup.GetStatus("1").Detail);
        Assert.Equal(ToolStatus.Error, setup.GetStatus("2").Status);
        Assert.Contains("タイムアウト", setup.GetStatus("2").Detail);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SupervisorCancelAndLoopShutdownReachPublicFunction(bool shutdown)
    {
        using var agent = new TestAgent();
        var registry = new CliRegistry(agent.Runners.FrameworkRunners, new CliToolFunction(Runner(), "test"), Slow(Marker));
        var engine = new GoalCycleEngine(registry, agent.Runners.Verifier, agent.Runners.Curator,
            agent.Events, new AgentState(), frameworksRoot: _root.FullName);
        engine.AddFramework("調査", null, null);
        var bridge = new FrontDeskActionBridge(engine, registry);
        try
        {
            if (shutdown) engine.StartLoop();
            var cycle = shutdown ? null : engine.RunOneCycleAsync(Token);
            using var process = await StartedAsync();
            if (cycle != null)
            {
                await bridge.CancelCurrentActivityAsync("中止", Token);
                var report = await cycle.WaitAsync(TimeSpan.FromSeconds(5), Token);
                Assert.Equal(ShortTermGoalStatus.Cancelled, report.Outcome);
            }
            else
            {
                await engine.StopLoopAsync().WaitAsync(TimeSpan.FromSeconds(5), Token);
            }
            Assert.True(process.HasExited);
        }
        finally
        {
            await engine.StopLoopAsync();
        }
    }

    [Fact]
    public async Task ShutdownWhileAwaitingApprovalStopsLoopAndSavesWithoutStartingProcess()
    {
        using var agent = new TestAgent();
        var approvals = new ToolApprovalService();
        var pending = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        approvals.Changed += () =>
        {
            if (approvals.Requests.FirstOrDefault() is { } request) pending.TrySetResult(request.Id);
        };
        var registry = new CliRegistry(agent.Runners.FrameworkRunners,
            new CliToolFunction(ProtectedRunner(approvals), "test"), WriteMarker());
        var path = Path.Combine(_root.FullName, "state.json");
        var store = new AgentStateStore(path);
        var state = (await store.LoadAsync(Token)).State;
        var saves = new StateSaveQueue(() => store.SaveAsync(state, Token));
        var engine = new GoalCycleEngine(registry, agent.Runners.Verifier, agent.Runners.Curator,
            agent.Events, state, frameworksRoot: _root.FullName);
        engine.AddFramework("調査", null, null);
        var failures = new List<string>();
        engine.LoopFailed += failures.Add;
        var bridge = new FrontDeskActionBridge(engine, registry);
        var desk = new FrontDeskService(agent.Runners.CreateFrontDesk(bridge), engine, bridge,
            () => saves.SaveAsync());
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            await desk.StartAsync(Token);
            engine.StartLoop();
            var id = await pending.Task.WaitAsync(timeout, Token);
            AppShutdown.Begin(engine, approvals);
            // 検証の終了待ち中にループが先に抜ける順序を再現する。
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
            deadline.CancelAfter(timeout);
            while (engine.IsLoopRunning) await Task.Delay(10, deadline.Token);
            Assert.Empty(failures);
            engine.StartLoop();
            Assert.False(engine.IsLoopRunning);
            await desk.StopTurnsAsync().WaitAsync(timeout, Token);
            await engine.StopLoopAsync().WaitAsync(timeout, Token);
            await desk.StopAsync().WaitAsync(timeout, Token);
            await saves.FlushAndCloseAsync().WaitAsync(timeout, Token);

            Assert.Empty(failures);
            Assert.Equal(EngineRunState.Waiting, engine.RunState);
            Assert.False(engine.IsLoopRunning);
            Assert.Empty(approvals.Requests);
            Assert.False(approvals.Respond(id, ApprovalResponse.Approve));
            Assert.False(File.Exists(Marker));
            var restored = (await new AgentStateStore(path).LoadAsync(Token)).State;
            Assert.Equal("調査", restored.ActiveFramework?.Goal.Title);
        }
        finally
        {
            await engine.StopLoopAsync();
            await desk.StopAsync();
        }
    }

    private sealed class CliRegistry(IFrameworkRunnerRegistry inner, CliToolFunction function, string[] args)
        : IFrameworkRunnerRegistry
    {
        public IPlannerRunner PlannerFor(GoalFramework framework) => inner.PlannerFor(framework);
        public IWorkerRunner WorkerFor(GoalFramework framework) => new Worker(framework.Id, function, args);
        public Task DiscardFrameworkAsync(GoalFramework framework, CancellationToken cancellationToken) =>
            inner.DiscardFrameworkAsync(framework, cancellationToken);
    }

    private sealed class Worker(string id, CliToolFunction function, string[] args) : IWorkerRunner
    {
        public string FrameworkId => id;
        public async Task<ExecutionResult> ExecuteAsync(ShortTermGoal goal, string? directive, CancellationToken cancellationToken)
        {
            await function.RunAsync(args, cancellationToken);
            throw new InvalidOperationException("CLI が中止されませんでした");
        }
    }

    public void Dispose() => _root.Delete(true);
}
