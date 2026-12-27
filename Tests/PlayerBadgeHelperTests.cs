using Imperial2030.Shared.Helpers;
using Imperial2030.Shared.Models;
using Xunit;

namespace Imperial2030.Tests;

public class PlayerBadgeHelperTests
{
    [Fact]
    public void BuildMap_AssignsDistinctColorsShapesAndMonogramsForBotsAndHumans()
    {
        var players = new List<PlayerDto>
        {
            new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), UserName = "druvaciam", IsBot = false },
            new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000002"), UserName = "Bot Alpha (RL-10)", IsBot = true },
            new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000003"), UserName = "Bot Bravo (RL-9)", IsBot = true },
            new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000004"), UserName = "Bot Charlie (Default)", IsBot = true },
            new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000005"), UserName = "Bot Delta (RL-5)", IsBot = true },
            new() { Id = Guid.Parse("00000000-0000-0000-0000-000000000006"), UserName = "player1", IsBot = false },
        };

        var badges = PlayerBadgeHelper.BuildMap(players);

        Assert.Equal(6, badges.Count);
        Assert.Equal(6, badges.Values.Select(b => b.Color).Distinct().Count());
        Assert.Equal(6, badges.Values.Select(b => b.Shape).Distinct().Count());
        Assert.Equal(6, badges.Values.Select(b => b.Monogram).Distinct().Count());

        Assert.Equal("DR", badges[players[0].Id].Monogram);
        Assert.Equal("druvaciam", badges[players[0].Id].ShortName);
        Assert.Equal("AL", badges[players[1].Id].Monogram);
        Assert.Equal("Alpha", badges[players[1].Id].ShortName);
        Assert.Equal("BR", badges[players[2].Id].Monogram);
        Assert.Equal("Bravo", badges[players[2].Id].ShortName);
        Assert.Equal("P1", badges[players[5].Id].Monogram);
    }

    [Fact]
    public void BuildMap_DisambiguatesCollidingMonogramsAndPreservesModelWhenShortNameCollides()
    {
        var p1 = new PlayerDto { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), UserName = "Bot Alpha (RL-10)", IsBot = true };
        var p2 = new PlayerDto { Id = Guid.Parse("00000000-0000-0000-0000-000000000002"), UserName = "Bot Alpha (RL-9)", IsBot = true };

        var badges = PlayerBadgeHelper.BuildMap(new[] { p2, p1 });

        Assert.Equal(0, badges[p1.Id].SeatIndex);
        Assert.Equal(1, badges[p2.Id].SeatIndex);
        Assert.Equal("AL", badges[p1.Id].Monogram);
        Assert.Equal("A2", badges[p2.Id].Monogram);
        Assert.Equal("Alpha (RL-10)", badges[p1.Id].ShortName);
        Assert.Equal("Alpha (RL-9)", badges[p2.Id].ShortName);
    }
}
