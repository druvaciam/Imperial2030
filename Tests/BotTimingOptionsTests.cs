using System.Collections.Generic;
using Imperial2030.Server.Configuration;
using Imperial2030.Server.Hubs;
using Imperial2030.Server.Services;
using Imperial2030.Server.Services.Bots;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Imperial2030.Tests;

public class BotTimingOptionsTests
{
    [Fact]
    public void FromConfiguration_UsesDefaultsWhenUnset()
    {
        var config = new ConfigurationBuilder().Build();
        var options = BotTimingOptions.FromConfiguration(config);

        Assert.Equal(BotTimingOptions.DefaultTurnDelayMs, options.TurnDelayMs);
        Assert.Equal(BotTimingOptions.DefaultUnitActionDelayMs, options.UnitActionDelayMs);
    }

    [Fact]
    public void FromConfiguration_BindsOverridesAndClampsNegativesToZero()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BotTiming:TurnDelayMs"] = "250",
                ["BotTiming:UnitActionDelayMs"] = "0"
            })
            .Build();
        var options = BotTimingOptions.FromConfiguration(config);

        Assert.Equal(250, options.TurnDelayMs);
        Assert.Equal(0, options.UnitActionDelayMs);

        var clamped = new BotTimingOptions(turnDelayMs: -100, unitActionDelayMs: -50);
        Assert.Equal(0, clamped.TurnDelayMs);
        Assert.Equal(0, clamped.UnitActionDelayMs);
    }

    [Fact]
    public void BotService_InheritsConfiguredTimingOptions()
    {
        var timing = new BotTimingOptions(turnDelayMs: 100, unitActionDelayMs: 50);
        var service = new BotService(
            new Mock<IServiceScopeFactory>().Object,
            new Mock<IHubContext<GameHub>>().Object,
            new List<IBotStrategy>(),
            new Mock<ILogger<BotService>>().Object,
            timingOptions: timing);

        Assert.Equal(100, service.TurnDelayMs);
        Assert.Equal(50, service.UnitActionDelayMs);
    }
}
