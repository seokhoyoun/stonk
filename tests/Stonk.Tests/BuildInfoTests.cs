using Stonk.Worker;

namespace Stonk.Tests;

public sealed class BuildInfoTests
{
    [Theory]
    [InlineData("1.2.3+0bcae53f00d", "1.2.3", "0bcae53f00d")]
    [InlineData("1.2.3-rc.1+abc", "1.2.3-rc.1", "abc")]
    [InlineData("1.2.3", "1.2.3", BuildInfo.UnknownCommit)]
    [InlineData("1.2.3+", "1.2.3", BuildInfo.UnknownCommit)]
    [InlineData("", "0.0.0", BuildInfo.UnknownCommit)]
    [InlineData(null, "0.0.0", BuildInfo.UnknownCommit)]
    public void Parse_SplitsVersionAndCommit(string? informational, string expectedVersion, string expectedCommit)
    {
        var info = BuildInfo.Parse(informational);

        Assert.Equal(expectedVersion, info.Version);
        Assert.Equal(expectedCommit, info.Commit);
    }

    [Fact]
    public void InformationalVersion_RoundTrips()
    {
        Assert.Equal("1.2.3+abc", BuildInfo.Parse("1.2.3+abc").InformationalVersion);
        Assert.Equal("1.2.3", BuildInfo.Parse("1.2.3").InformationalVersion);
    }

    [Fact]
    public void Current_ReadsWorkerAssemblyVersion()
    {
        var info = BuildInfo.Current;

        Assert.False(string.IsNullOrWhiteSpace(info.Version));
        Assert.False(string.IsNullOrWhiteSpace(info.Commit));
        Assert.Equal(BuildInfo.FromAssembly(typeof(BuildInfo).Assembly), info);
    }
}
