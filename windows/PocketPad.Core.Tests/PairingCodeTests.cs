using PocketPad.Core;
using Xunit;

namespace PocketPad.Core.Tests;

public class PairingCodeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pocketpad-test-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(_dir, "pairing-code.txt");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void NewCode_IsLong_AndKept()
    {
        var code = PairingCode.LoadOrCreate(File_);

        Assert.Equal(16, code.Length);
        Assert.All(code, c => Assert.True(Uri.IsHexDigit(c)));
        Assert.Equal(code, PairingCode.LoadOrCreate(File_));
    }

    [Fact]
    public void OldEightDigitCode_IsReplaced()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File_, "ed8df5da");

        var code = PairingCode.LoadOrCreate(File_);

        Assert.Equal(16, code.Length);
        Assert.Equal(code, File.ReadAllText(File_));
    }

    [Fact]
    public void TypedForm_MatchesTheCode()
    {
        Assert.Equal("ed8d f5da 0123 4567", PairingCode.Grouped("ed8df5da01234567"));
        Assert.Equal("ed8df5da01234567", PairingCode.Normalize(" ED8D f5da-0123 4567 "));
        Assert.Equal("", PairingCode.Normalize(null));
    }
}
