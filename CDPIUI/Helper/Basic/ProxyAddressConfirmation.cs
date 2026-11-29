using System;
using System.Threading.Tasks;

namespace CDPIUI.Helper.Basic;

internal static class ProxyAddressConfirmation
{
    internal static async Task<bool> ConfirmAndApplyAsync(
        Func<(string Address, bool UsesPresetAddress)> readSelection,
        Func<string, Task<bool>> confirmAddress,
        Func<bool> apply)
    {
        var selection = readSelection();
        if (selection.UsesPresetAddress)
            return apply();

        if (!await confirmAddress(selection.Address))
            return false;

        return selection == readSelection() && apply();
    }
}
