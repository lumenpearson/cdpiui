using CDPIUI.Core.Store;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreItemMutationGateTests
{
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AnInstallationRefusesRemovalOfItsItemButLeavesOtherItemsAvailable()
    {
        var gate = new StoreItemMutationGate();
        using var install = await gate.WaitToEnterAsync("ITEM01", CancellationToken.None).WaitAsync(TestLimit);

        Assert.NotNull(install);
        Assert.Null(gate.TryEnter("item01"));

        using var otherItem = gate.TryEnter("ITEM02");
        Assert.NotNull(otherItem);
    }

    [Fact]
    public async Task AnInstallationCanCancelItsWaitForRemovalAndRetryAfterRelease()
    {
        var gate = new StoreItemMutationGate();
        using var removal = Assert.IsAssignableFrom<IDisposable>(gate.TryEnter("ITEM01"));
        using var cancellation = new CancellationTokenSource();

        Task<IDisposable?> canceled = gate.WaitToEnterAsync("ITEM01", cancellation.Token);
        Assert.False(canceled.IsCompleted);
        cancellation.Cancel();
        Assert.Null(await canceled.WaitAsync(TestLimit));
        Assert.Null(gate.TryEnter("ITEM01"));

        Task<IDisposable?> retry = gate.WaitToEnterAsync("item01", CancellationToken.None);
        Assert.False(retry.IsCompleted);
        removal.Dispose();

        using var install = await retry.WaitAsync(TestLimit);
        Assert.NotNull(install);
        Assert.Null(gate.TryEnter("ITEM01"));
    }

    [Fact]
    public void AnEarlierOwnerCannotReleaseTheNextOwner()
    {
        var gate = new StoreItemMutationGate();
        using var firstOwner = Assert.IsAssignableFrom<IDisposable>(gate.TryEnter("ITEM01"));
        firstOwner.Dispose();

        using var secondOwner = gate.TryEnter("item01");
        Assert.NotNull(secondOwner);
        firstOwner.Dispose();

        Assert.Null(gate.TryEnter("ITEM01"));
    }
}
