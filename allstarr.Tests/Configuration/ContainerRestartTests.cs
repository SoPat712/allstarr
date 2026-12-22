using System.Text;
using allstarr.Core.Operations;

namespace allstarr.Tests;

public sealed class ContainerRestartTests
{
    [Fact]
    public void TheNewProcessGetsTheSameCommand()
    {
        Assert.Equal(["dotnet", "allstarr.dll", "--name=two words"],
            ContainerRestart.Arguments(Encoding.UTF8.GetBytes("dotnet\0allstarr.dll\0--name=two words\0")));
        Assert.Empty(ContainerRestart.Arguments([]));
    }

    [Fact]
    public void AnythingButAllstarrsOwnContainerProcessIsLeftToEnd() =>
        // The test runner is still here afterwards: only Allstarr started as itself in a container is replaced.
        ContainerRestart.StartAgain();
}
