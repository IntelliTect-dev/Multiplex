using Multiplex.Server.SignIn;

namespace Multiplex.Tests.SignIn;

/// <summary>
/// How the server turns what the page's box holds into the phone's whole text with as few key
/// presses as it can (#224): ArrowLeft past the shared end, Backspaces, the new text, End. Text the
/// browser's caret and Backspace treat as one character but the server cannot count the same way
/// (an emoji, an accent typed as its own mark) is never stepped over or deleted key by key: the box
/// is cleared and typed again.
/// </summary>
public sealed class EditKeysTests
{
    [Theory]
    [InlineData("", "abc", 0, 0, "abc")]
    [InlineData("abc", "", 0, 3, "")]
    [InlineData("abc", "abc", 0, 0, "")]
    [InlineData("abc", "abd", 0, 1, "d")]
    [InlineData("tester@exmple.test", "tester@example.test", 9, 0, "a")]
    [InlineData("tester@example.test", "tester@example.tes", 0, 1, "")]
    // Where the shared start and end overlap, each character is counted once.
    [InlineData("aa", "aaa", 0, 0, "a")]
    [InlineData("aba", "aa", 1, 1, "")]
    // Typing an emoji or an accent at the end, or in front of plain text, is still only that.
    [InlineData("ab", "ab\U0001F44D", 0, 0, "\U0001F44D")]
    [InlineData("e", "é", 0, 0, "́")]
    [InlineData("ac", "a\U0001F44Dc", 1, 0, "\U0001F44D")]
    public void Types_only_the_edit(string previous, string next, int left, int back, string insert)
    {
        Assert.Equal(new LiveSignInAttempt.KeyEdit(Clear: false, left, back, insert), LiveSignInAttempt.EditKeys(previous, next));
    }

    [Theory]
    // A flag deleted: Backspace takes the pair the browser draws as one flag, and counting it as two would take a letter too.
    [InlineData("ab\U0001F1FA\U0001F1F8", "ab")]
    // An accent mark deleted on its own.
    [InlineData("café", "cafe")]
    // A thumbs-up whose skin tone is removed.
    [InlineData("\U0001F44D\U0001F3FD", "\U0001F44D")]
    // ArrowLeft past an emoji or a joined sequence: the caret steps over the whole of it.
    [InlineData("a\U0001F44D", "xa\U0001F44D")]
    [InlineData("1\U0001F468‍\U0001F469x", "21\U0001F468‍\U0001F469x")]
    public void Clears_and_types_again_rather_than_step_over_or_delete_what_the_browser_treats_as_one(string previous, string next)
    {
        Assert.Equal(new LiveSignInAttempt.KeyEdit(Clear: true, 0, 0, next), LiveSignInAttempt.EditKeys(previous, next));
    }
}
