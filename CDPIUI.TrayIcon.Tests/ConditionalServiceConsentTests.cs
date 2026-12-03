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
        public bool Accept { get; init; } = true;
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
