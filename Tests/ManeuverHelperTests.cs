using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using Imperial2030.Server.Models;
using Imperial2030.Shared.Constants;
using Imperial2030.Shared.Models;
using Imperial2030.Server.Helpers;

namespace Imperial2030.Tests
{
    public class ManeuverHelperTests
    {
        [Fact]
        public void TestArmyInControlledNeutralCannotUseRailToConvoy()
        {
            var gameId = Guid.NewGuid();
            var game = new Game
            {
                Id = gameId,
                CurrentTurnNation = Nation.India,
                NationStates = new List<NationState>
                {
                    new NationState { Nation = Nation.India }
                },
                TerritoryStates = new List<TerritoryState>
                {
                    // India controls Afghanistan (neutral)
                    new TerritoryState { TerritoryId = "Afghanistan", Controller = Nation.India },
                    new TerritoryState { TerritoryId = "NewDelhi" },
                    new TerritoryState { TerritoryId = "Mumbai" },
                    new TerritoryState { TerritoryId = "Chennai" }
                },
                Units = new List<Unit>
                {
                    // Army in Afghanistan
                    new Unit { Nation = Nation.India, UnitType = UnitType.Army, TerritoryId = "Afghanistan", HasMoved = false },
                    // Fleet in Indian Ocean
                    new Unit { Nation = Nation.India, UnitType = UnitType.Fleet, TerritoryId = "IndianOcean", HasMoved = false }
                }
            };

            var destinations = ManeuverHelper.GetAllReachableArmyDestinations(game, "Afghanistan", Nation.India);
            var destIds = destinations.Select(d => d.TerritoryId).ToList();

            // Should be able to reach adjacent lands (e.g., NewDelhi, Mumbai, Iran, etc.) via regular land move.
            Assert.Contains("NewDelhi", destIds);
            
            // Should NOT be able to reach South Africa, because it would require a regular move into NewDelhi, rail to Mumbai, and convoy.
            // That combo is illegal.
            Assert.DoesNotContain("South-Africa", destIds);
        }

        [Fact]
        public void TestEuropeArmyInLondonCanRailViaParisToBerlinAndAdjacentForeignLand()
        {
            // Imperial-2030-Rules.pdf p. 14 FAQ: "Armies may move from Rome to Turkey, and from
            // Paris to London (where a rail connection exists)."
            var game = new Game
            {
                Id = Guid.NewGuid(),
                CurrentTurnNation = Nation.Europe,
                NationStates = new List<NationState> { new() { Nation = Nation.Europe } },
                TerritoryStates = new List<TerritoryState>
                {
                    new() { TerritoryId = "London" },
                    new() { TerritoryId = "Paris" },
                    new() { TerritoryId = "Berlin" },
                    new() { TerritoryId = "Rome" }
                },
                Units = new List<Unit>
                {
                    new() { Nation = Nation.Europe, UnitType = UnitType.Army, TerritoryId = "London", HasMoved = false }
                }
            };

            Assert.Contains("Paris", MapConnectivity.GetNeighbors("London", isFleet: false));
            Assert.Contains("London", MapConnectivity.GetNeighbors("Paris", isFleet: false));
            Assert.True(ManeuverHelper.CanMoveByRail(game, "London", "Berlin", Nation.Europe));
            Assert.True(ManeuverHelper.CanMoveByRail(game, "London", "Ukraine", Nation.Europe));
            Assert.Equal(new[] { "Paris" }, ManeuverHelper.GetRailPath(game, "London", "Berlin", Nation.Europe));
            Assert.Equal(ManeuverHelper.ArmyMoveMode.AdjacentStep, ManeuverHelper.DetermineArmyMoveMode(game, "London", "Paris", Nation.Europe));
            Assert.Equal(ManeuverHelper.ArmyMoveMode.Rail, ManeuverHelper.DetermineArmyMoveMode(game, "London", "Berlin", Nation.Europe));
        }

        [Fact]
        public void TestHostileArmyInParisSuspendsLondonRail()
        {
            // Imperial-2030-Rules.pdf p. 9 & p. 14 FAQ: hostile army in Paris suspends rail through
            // Paris, so London's army can still cross into Paris (1-step land move) but cannot rail
            // through Paris to Berlin or Rome.
            var game = new Game
            {
                Id = Guid.NewGuid(),
                CurrentTurnNation = Nation.Europe,
                NationStates = new List<NationState> { new() { Nation = Nation.Europe } },
                TerritoryStates = new List<TerritoryState>
                {
                    new() { TerritoryId = "London" },
                    new() { TerritoryId = "Paris" },
                    new() { TerritoryId = "Berlin" },
                    new() { TerritoryId = "Rome" }
                },
                Units = new List<Unit>
                {
                    new() { Nation = Nation.Europe, UnitType = UnitType.Army, TerritoryId = "London", HasMoved = false },
                    new() { Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Paris", IsHostile = true }
                }
            };

            var destIds = ManeuverHelper.GetAllReachableArmyDestinations(game, "London", Nation.Europe)
                .Select(d => d.TerritoryId)
                .ToList();

            Assert.Contains("Paris", destIds);
            Assert.DoesNotContain("Berlin", destIds);
            Assert.DoesNotContain("Rome", destIds);
        }

        [Fact]
        public void TestForeignArmyCanCrossParisLondonStraitWithoutConvoy()
        {
            var game = new Game
            {
                Id = Guid.NewGuid(),
                CurrentTurnNation = Nation.Russia,
                NationStates = new List<NationState> { new() { Nation = Nation.Russia } },
                TerritoryStates = new List<TerritoryState>
                {
                    new() { TerritoryId = "London" },
                    new() { TerritoryId = "Paris" }
                },
                Units = new List<Unit>
                {
                    new() { Nation = Nation.Russia, UnitType = UnitType.Army, TerritoryId = "Paris", HasMoved = false }
                }
            };

            var destIds = ManeuverHelper.GetAllReachableArmyDestinations(game, "Paris", Nation.Russia)
                .Select(d => d.TerritoryId)
                .ToList();

            Assert.Contains("London", destIds);
        }

        [Fact]
        public void TestHostileArmyInNovosibirskSuspendsRailPerRulebookFaqExample()
        {
            // Imperial-2030-Rules.pdf p. 14 FAQ ("What does it mean if a rail network is suspended?"):
            // A hostile Chinese army in Novosibirsk blocks Moscow -> Vladivostok by rail AND blocks
            // Ukraine -> Moscow -> Novosibirsk by rail.
            var game = new Game
            {
                Id = Guid.NewGuid(),
                CurrentTurnNation = Nation.Russia,
                NationStates = new List<NationState> { new() { Nation = Nation.Russia } },
                TerritoryStates = new List<TerritoryState>
                {
                    new() { TerritoryId = "Moscow" },
                    new() { TerritoryId = "Murmansk" },
                    new() { TerritoryId = "Novosibirsk" },
                    new() { TerritoryId = "Vladivostok" }
                },
                Units = new List<Unit>
                {
                    new() { Nation = Nation.China, UnitType = UnitType.Army, TerritoryId = "Novosibirsk", IsHostile = true }
                }
            };

            var fromMoscow = ManeuverHelper.GetAllReachableArmyDestinations(game, "Moscow", Nation.Russia)
                .Select(d => d.TerritoryId)
                .ToList();
            Assert.Contains("Novosibirsk", fromMoscow);
            Assert.DoesNotContain("Vladivostok", fromMoscow);

            var fromUkraine = ManeuverHelper.GetAllReachableArmyDestinations(game, "Ukraine", Nation.Russia)
                .Select(d => d.TerritoryId)
                .ToList();
            Assert.Contains("Moscow", fromUkraine);
            Assert.Contains("Murmansk", fromUkraine);
            Assert.DoesNotContain("Novosibirsk", fromUkraine);
            Assert.DoesNotContain("Vladivostok", fromUkraine);
        }
    }
}
