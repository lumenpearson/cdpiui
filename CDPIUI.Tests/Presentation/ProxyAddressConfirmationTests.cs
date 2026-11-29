using CDPIUI.Helper.Basic;

namespace CDPIUI.Tests.Presentation;

public class ProxyAddressConfirmationTests
{
    [Fact]
    public async Task RefusingTheAddressDoesNotApplySettings()
    {
        var recorder = new Recorder { Confirmation = Task.FromResult(false) };

        Assert.False(await recorder.RunAsync());

        Assert.Equal(recorder.Address, Assert.Single(recorder.ConfirmedAddresses));
        Assert.Empty(recorder.AppliedSelections);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.0.2.10", true)]
    [InlineData("192.0.2.10", false)]
    public async Task ApprovedSelectionReturnsTheResultOfApplyingIt(string address, bool applyResult)
    {
        var recorder = new Recorder { Address = address, ApplyResult = applyResult };

        Assert.Equal(applyResult, await recorder.RunAsync());

        Assert.Equal(address, Assert.Single(recorder.ConfirmedAddresses));
        Assert.Equal((address, false), Assert.Single(recorder.AppliedSelections));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingTheSelectionDuringConfirmationDoesNotApplySettings(bool changeAddressSource)
    {
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new Recorder { Confirmation = response.Task };
        string originalAddress = recorder.Address;
        Task<bool> pending = recorder.RunAsync();

        Assert.False(pending.IsCompleted);
        Assert.Equal(originalAddress, Assert.Single(recorder.ConfirmedAddresses));
        Assert.Empty(recorder.AppliedSelections);

        if (changeAddressSource)
            recorder.UsesPresetAddress = true;
        else
            recorder.Address = "192.0.2.11";
        response.SetResult(true);

        Assert.False(await pending);
        Assert.Empty(recorder.AppliedSelections);
    }

    [Fact]
    public async Task PresetProvidedAddressAppliesWithoutAddressConfirmation()
    {
        var recorder = new Recorder { UsesPresetAddress = true, Confirmation = Task.FromResult(false) };

        Assert.True(await recorder.RunAsync());

        Assert.Empty(recorder.ConfirmedAddresses);
        Assert.Equal((recorder.Address, true), Assert.Single(recorder.AppliedSelections));
    }

    private sealed class Recorder
    {
        public string Address { get; set; } = "192.0.2.10";
        public bool UsesPresetAddress { get; set; }
        public bool ApplyResult { get; init; } = true;
        public Task<bool> Confirmation { get; init; } = Task.FromResult(true);
        public List<string> ConfirmedAddresses { get; } = [];
        public List<(string Address, bool UsesPresetAddress)> AppliedSelections { get; } = [];

        public Task<bool> RunAsync() => ProxyAddressConfirmation.ConfirmAndApplyAsync(
            () => (Address, UsesPresetAddress), Confirm, Apply);

        private Task<bool> Confirm(string address)
        {
            ConfirmedAddresses.Add(address);
            return Confirmation;
        }

        private bool Apply()
        {
            AppliedSelections.Add((Address, UsesPresetAddress));
            return ApplyResult;
        }
    }
}
