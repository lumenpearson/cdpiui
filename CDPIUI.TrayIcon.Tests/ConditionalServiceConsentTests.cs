using CDPIUI.Shared.ConditionalLaunch;
using CDPIUI.TrayIcon.ConditionalLaunch;

namespace CDPIUI.TrayIcon.Tests;

public sealed class ConditionalServiceConsentTests
{
    [Fact]
    public async Task UnapprovedAutomaticRunDoesNotPromptOrReachTheService()
    {
        var fixture = new Fixture();

        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: false));
        Assert.Equal(0, fixture.Prompts);
        Assert.Equal(0, fixture.Stops);
    }

    [Fact]
    public async Task UnsafeOrUnavailableSnapshotDoesNotStartManualEnrollment()
    {
        var fixture = new Fixture { Current = false };

        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: true));
        Assert.Equal(0, fixture.Prompts);
        Assert.Equal(0, fixture.Stops);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task DeclineOrFailedSavePreventsServiceOperation(bool accept, bool saveWorks)
    {
        var fixture = new Fixture { Accept = accept, SaveWorks = saveWorks };

        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: true));
        Assert.Equal(1, fixture.Prompts);
        Assert.Equal(0, fixture.Stops);
    }

    [Fact]
    public async Task DeclineOrTimeoutBlocksFurtherServiceRequestsOnlyForThisRun()
    {
        var fixture = new Fixture { Accept = false };
        var between = new ConditionalAction { Type = ConditionalActionType.Wait };
        var after = new ConditionalAction { Type = ConditionalActionType.ShowNotification };
        fixture.Task.StopAfterError = false;
        fixture.Task.Actions = [fixture.Task.Actions[0], between,
            new ConditionalAction { Type = ConditionalActionType.StopNetworkService }, after];
        var consent = fixture.CreateConsent();
        var ordinary = new List<ConditionalAction>();

        Task<ConditionalActionResult> Record(ConditionalAction action, string _)
        {
            ordinary.Add(action);
            // A second prompt would receive Yes. Only a new run may ask again.
            fixture.Accept = true;
            return Task.FromResult(ConditionalActionResult.Ok());
        }

        var first = await ConditionalActionExecutor.ExecuteTaskAsync(fixture.Task, consent, true, Record);
        Assert.Equal((true, false), first);
        Assert.Equal(1, fixture.Prompts);
        Assert.Empty(fixture.Approvals);
        Assert.Equal(0, fixture.Stops);
        Assert.Equal(new[] { between, after }, ordinary);

        var retry = await ConditionalActionExecutor.ExecuteTaskAsync(fixture.Task, consent, true, Record);
        Assert.Equal((false, false), retry);
        Assert.Equal(2, fixture.Prompts);
        Assert.Single(fixture.Approvals);
        Assert.Equal(2, fixture.Stops);
    }

    [Fact]
    public async Task PersistedManualApprovalAllowsTheSameTaskToRunAutomatically()
    {
        var fixture = new Fixture();

        Assert.Equal(ConditionalServiceResult.Stopped, await fixture.RunAsync(manual: true));
        Assert.Equal(1, fixture.Stops);
        Assert.Equal(ConditionalServiceResult.Stopped, await fixture.RunAsync(manual: false));
        Assert.Equal(1, fixture.Prompts);
        Assert.Equal(2, fixture.Stops);
    }

    [Theory]
    [InlineData("action")]
    [InlineData("trigger")]
    [InlineData("enabled")]
    [InlineData("source")]
    [InlineData("identity")]
    [InlineData("user")]
    public async Task ChangedTaskOrUserRequiresAnotherApproval(string change)
    {
        var fixture = new Fixture();
        Assert.Equal(ConditionalServiceResult.Stopped, await fixture.RunAsync(manual: true));
        switch (change)
        {
            case "action":
                fixture.Task.Actions.Insert(0, new ConditionalAction { Type = ConditionalActionType.Wait });
                break;
            case "trigger":
                fixture.Task.Triggers[0].DelaySeconds++;
                break;
            case "enabled":
                fixture.Task.IsEnabled = false;
                break;
            case "source":
                fixture.Task.FilePath += ".replacement";
                break;
            case "identity":
                fixture.Task.Id = Guid.NewGuid().ToString();
                break;
            case "user":
                fixture.User = "S-1-5-21-1-2-3-1002";
                break;
        }

        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: false));
        Assert.Equal(1, fixture.Stops);
        Assert.Equal(1, fixture.Prompts);
    }

    [Fact]
    public async Task ReimportWithoutAnExistingTaskCannotReuseItsRecordedApproval()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("cdpiui-consent-");
        try
        {
            var fixture = new Fixture();
            fixture.Task.IsEnabled = false;
            string tasks = Path.Combine(directory.FullName, "tasks");
            string original = ConditionalTaskFileService.Save(fixture.Task, tasks);
            Assert.Equal(ConditionalServiceResult.Stopped, await fixture.RunAsync(manual: true));

            string exported = Path.Combine(directory.FullName, "export.cdpitask");
            File.Move(original, exported);
            Assert.Empty(ConditionalTaskFileService.LoadDirectory(tasks));
            var imported = ConditionalTaskFileService.LoadForImport(exported);
            ConditionalTaskFileService.Save(imported, tasks);

            var consent = fixture.CreateConsent();
            Assert.Equal(ConditionalServiceResult.Stopped, await consent.StopAsync(imported, manual: true));
            Assert.Equal(2, fixture.Prompts);
            Assert.Equal(2, fixture.Stops);
            Assert.NotEqual(fixture.Task.Id, imported.Id);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SnapshotThatChangesDuringPromptCannotBeSavedOrRun()
    {
        var fixture = new Fixture();
        fixture.OnPrompt = () => fixture.Task.Triggers[0].DelaySeconds++;

        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: true));
        Assert.Empty(fixture.Approvals);
        Assert.Equal(0, fixture.Stops);
    }

    [Fact]
    public async Task ApprovalIsRecheckedAtTheOperationBoundary()
    {
        var fixture = new Fixture();
        fixture.BeforeService = () => fixture.Current = false;

        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: true));
        Assert.Equal(0, fixture.Stops);
    }

    [Fact]
    public async Task DisabledManualApprovalCannotArmAnAutomaticRun()
    {
        var fixture = new Fixture();
        fixture.Task.IsEnabled = false;
        Assert.Equal(ConditionalServiceResult.Stopped, await fixture.RunAsync(manual: true));
        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: false));

        fixture.Task.IsEnabled = true;
        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: false));
        Assert.Equal(1, fixture.Stops);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("invalid")]
    public async Task OrdinaryWaitDoesNotReportServiceOutcome(string interval)
    {
        var fixture = new Fixture();
        var wait = new ConditionalAction { Type = ConditionalActionType.Wait };
        wait.SetParameter("milliseconds", interval);
        fixture.Task.Actions = [wait];

        Assert.Equal((false, false), await ConditionalActionExecutor.ExecuteTaskAsync(fixture.Task, fixture.CreateConsent(), manual: true));
        Assert.Equal(0, fixture.Prompts);
        Assert.Equal(0, fixture.Stops);
    }

    [Theory]
    [InlineData(false, false, false, true, "before")]
    [InlineData(false, false, false, false, "before,after")]
    [InlineData(true, false, false, true, "before,prompt")]
    [InlineData(true, false, false, false, "before,prompt,after")]
    [InlineData(true, true, false, true, "before,prompt,stop")]
    [InlineData(true, true, false, false, "before,prompt,stop,after")]
    [InlineData(true, true, true, true, "before,prompt,stop,after")]
    public async Task MixedActionsRespectOrderAndStopAfterError(
        bool manual, bool accept, bool stopWorks, bool stopAfterError, string expected)
    {
        var calls = new List<string>();
        var fixture = new Fixture
        {
            Accept = accept,
            StopWorks = stopWorks,
            OnPrompt = () => calls.Add("prompt"),
            BeforeService = () => calls.Add("stop"),
        };
        var before = new ConditionalAction { Type = ConditionalActionType.Wait };
        var after = new ConditionalAction { Type = ConditionalActionType.ShowNotification };
        fixture.Task.Actions = [before, new ConditionalAction { Type = ConditionalActionType.StopNetworkService }, after];
        fixture.Task.StopAfterError = stopAfterError;

        var outcome = await ConditionalActionExecutor.ExecuteTaskAsync(
            fixture.Task, fixture.CreateConsent(), manual, (action, _) =>
            {
                calls.Add(action == before ? "before" : action == after ? "after" : "unexpected");
                return Task.FromResult(ConditionalActionResult.Ok());
            });

        Assert.Equal(expected, string.Join(",", calls));
        Assert.Equal((!accept, accept && !stopWorks), outcome);
        Assert.Equal(accept ? 1 : 0, fixture.Stops);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, false, false)]
    public async Task ExecutorDistinguishesApprovalRequiredFromServiceFailure(
        bool accept, bool stopWorks, bool approvalRequired, bool serviceFailed)
    {
        var fixture = new Fixture { Accept = accept, StopWorks = stopWorks };

        Assert.Equal((approvalRequired, serviceFailed),
            await ConditionalActionExecutor.ExecuteTaskAsync(fixture.Task, fixture.CreateConsent(), manual: true));
        Assert.Equal(accept ? 1 : 0, fixture.Stops);
    }

    [Fact]
    public async Task ObservedTaskEditRevokesApprovalEvenIfTheUserRestoresThePreviousDefinition()
    {
        var fixture = new Fixture();
        Assert.Equal(ConditionalServiceResult.Stopped, await fixture.RunAsync(manual: true));
        const string otherUser = "S-1-5-21-1-2-3-1002";
        var otherApproval = ConditionalServiceConsent.CreateApproval(otherUser, fixture.Task)!;
        fixture.Approvals.Add(otherApproval);
        fixture.Task.Triggers[0].DelaySeconds++;

        Assert.Equal(1, ConditionalServiceApprovalStore.RemoveStaleApprovals(fixture.Approvals, fixture.User!, [fixture.Task]));
        Assert.Equal(otherApproval, Assert.Single(fixture.Approvals));
        fixture.Task.Triggers[0].DelaySeconds--;
        Assert.Equal(ConditionalServiceResult.ApprovalRequired, await fixture.RunAsync(manual: false));
    }

    private sealed class Fixture
    {
        public ConditionalTask Task { get; } = new()
        {
            FilePath = Path.Combine(Path.GetTempPath(), "fixture.cdpitask"),
            Actions = [new ConditionalAction { Type = ConditionalActionType.StopNetworkService }],
            Triggers = [new ConditionalTrigger { Type = ConditionalTriggerType.HotKey }],
        };
        public string? User { get; set; } = "S-1-5-21-1-2-3-1001";
        public bool Current { get; set; } = true;
        public bool Accept { get; set; } = true;
        public bool SaveWorks { get; init; } = true;
        public bool StopWorks { get; init; } = true;
        public Action? OnPrompt { get; set; }
        public Action? BeforeService { get; set; }
        public int Prompts { get; private set; }
        public int Stops { get; private set; }
        public List<ConditionalServiceApproval> Approvals { get; } = [];

        public Task<ConditionalServiceResult> RunAsync(bool manual) => CreateConsent().StopAsync(Task, manual);

        public ConditionalServiceConsent CreateConsent() =>
            new ConditionalServiceConsent(
                () => User, _ => Current,
                approval => Approvals.Contains(approval),
                (_, approval) =>
                {
                    if (SaveWorks)
                        Approvals.Add(approval);
                    return SaveWorks;
                },
                _ =>
                {
                    Prompts++;
                    OnPrompt?.Invoke();
                    return System.Threading.Tasks.Task.FromResult(Accept);
                },
                canStop =>
                {
                    BeforeService?.Invoke();
                    if (!canStop())
                        return System.Threading.Tasks.Task.FromResult(false);
                    Stops++;
                    return System.Threading.Tasks.Task.FromResult(StopWorks);
                });
    }
}
