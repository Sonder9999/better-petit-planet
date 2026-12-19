using BetterPetitPlanet.GameTask.Common;

namespace BetterPetitPlanet.Test;

public class DirectMlSessionFactoryTest
{
    [Theory]
    [InlineData(2, "2,0,1")]
    [InlineData(0, "0,1")]
    public void FailedSessionCreationTriesNextAdapterAndStopsOnSuccess(int preferred, string order)
    {
        var attempts = new List<int>();
        var result = DirectMlSessionFactory.TryAdapters(preferred, device =>
        {
            attempts.Add(device);
            return device == 1 ? "session" : throw new InvalidOperationException();
        }, null, out int selected);
        Assert.Equal("session", result);
        Assert.Equal(1, selected);
        Assert.Equal(order, string.Join(",", attempts));
    }

    [Fact]
    public void ExhaustedAdaptersSignalCpuFallbackWithoutRepeatingPreferred()
    {
        var attempts = new List<int>();
        var result = DirectMlSessionFactory.TryAdapters<object>(1, device =>
        {
            attempts.Add(device);
            throw new InvalidOperationException();
        }, null, out int selected);
        Assert.Null(result);
        Assert.Equal(-1, selected);
        Assert.Equal(new[] { 1, 0, 2, 3 }, attempts);
    }
}
