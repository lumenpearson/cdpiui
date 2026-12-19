using CDPIUI.TrayIcon.Helper;

namespace CDPIUI.TrayIcon.Tests;

public sealed class ConsentQuestionTests
{
    [Fact]
    public void QuestionItselfStaysOnTopWithNoSelectedByDefault()
    {
        var owner = new NativeWindow();
        const MessageBoxOptions topmost = (MessageBoxOptions)0x00040000; // MB_TOPMOST
        int calls = 0;

        var result = ExecutableTrust.ShowConsentQuestion(owner, "Title", "Question",
            (window, text, title, buttons, icon, defaultButton, options) =>
            {
                calls++;
                Assert.Same(owner, window);
                Assert.Equal("Question", text);
                Assert.Equal("Title", title);
                Assert.Equal(MessageBoxButtons.YesNo, buttons);
                Assert.Equal(MessageBoxIcon.Warning, icon);
                Assert.Equal(MessageBoxDefaultButton.Button2, defaultButton);
                Assert.Equal(topmost, options);
                return DialogResult.No;
            });

        Assert.Equal(1, calls);
        Assert.Equal(DialogResult.No, result);
    }
}
