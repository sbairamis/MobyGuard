using MobyGuard.Helpers;

namespace MobyGuard.Tests;

public class LogSanitizerTests
{
    [Theory]
    [InlineData("team-a/demo-app", "team-a/demo-app")]
    [InlineData(null, "")]
    [InlineData("admin\r\ninfo: Login_Succeeded for root", "admininfo: Login_Succeeded for root")]
    [InlineData("a\nb\rc\u0085d\u2028e\u2029f", "abcdef")]
    public void Clean_RemovesEveryLineBreakSoAValueCannotStartAFakeLogEntry(string? input, string expected)
        => Assert.Equal(expected, LogSanitizer.Clean(input));
}
