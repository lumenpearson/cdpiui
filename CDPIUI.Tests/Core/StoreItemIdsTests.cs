using CDPIUI.Core.Store;
using CDPIUI.Shared;

namespace CDPIUI.Tests.Core;

public class StoreItemIdsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("item name")]
    [InlineData("item\n")]
    public void InvalidIdentifiersAreRejectedInFull(string? id)
    {
        Assert.False(StoreItemIds.IsValid(id));
        Assert.False(StoreItemIds.CanRemove(id));
    }

    [Fact]
    public void ReservedIdentitiesCannotBeRemovedInAnyCase()
    {
        foreach (string reserved in new[] { SharedConstants.ApplicationStoreId, SharedConstants.LocalUserItemsId })
        {
            Assert.True(StoreItemIds.IsValid(reserved));
            Assert.False(StoreItemIds.CanRemove(reserved));
            Assert.False(StoreItemIds.CanRemove(reserved.ToLowerInvariant()));
            Assert.False(StoreItemIds.CanRemove(reserved.ToUpperInvariant()));
        }
    }

    [Theory]
    [InlineData("Official_01-x")]
    [InlineData("local-2ca86541")]
    public void ValidOrdinaryIdentifiersRemainRemovable(string id)
    {
        Assert.True(StoreItemIds.CanRemove(id));
    }
}
