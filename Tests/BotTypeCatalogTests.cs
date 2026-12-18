using System;
using System.IO;
using System.Linq;
using Imperial2030.Server.Services;
using Imperial2030.Shared.Constants;
using Xunit;

namespace Imperial2030.Tests
{
    /// <summary>
    /// Bot-type discovery scans the deployment directory for exported ONNX models. It used to do that on
    /// every call — including from the [AllowAnonymous] `available-bots` endpoint, so any anonymous caller
    /// could drive unbounded directory scans, and from every AddBot.
    /// </summary>
    public class BotTypeCatalogTests : IDisposable
    {
        private readonly string _modelDirectory;

        public BotTypeCatalogTests()
        {
            _modelDirectory = Path.Combine(Path.GetTempPath(), "imperial-bot-catalog-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_modelDirectory);
        }

        public void Dispose()
        {
            try { Directory.Delete(_modelDirectory, recursive: true); } catch { /* best effort */ }
        }

        private void WriteModel(string fileName) => File.WriteAllText(Path.Combine(_modelDirectory, fileName), "");

        [Fact]
        public void Available_AlwaysOffersTheBuiltInStrategies_AndOmitsRlBestWhenNoModelsExist()
        {
            var catalog = new BotTypeCatalog(modelDirectory: _modelDirectory);

            Assert.Equal(new[] { "Default", "Aggressive", "Friendly", "Greedy", "Random" },
                         catalog.Available.ToArray());
            Assert.DoesNotContain(GameConstants.BestRlBotType, catalog.Available);
        }

        [Theory]
        [InlineData("RL.onnx")]
        [InlineData("imperial_ppo_bot.onnx")]
        [InlineData("something-else.onnx")]
        public void Available_IgnoresLegacyPlainRlAndUnrelatedOnnxFiles(string fileName)
        {
            WriteModel(fileName);

            var catalog = new BotTypeCatalog(modelDirectory: _modelDirectory);

            Assert.Equal(BotTypeCatalog.BuiltInBotTypes, catalog.Available.ToArray());
            Assert.DoesNotContain("RL", catalog.Available);
            Assert.DoesNotContain(GameConstants.BestRlBotType, catalog.Available);
        }

        [Fact]
        public void Available_OffersRlBestAndVersionedModelsInNumericOrder()
        {
            WriteModel("RL-10.onnx");
            WriteModel("RL-2.onnx");
            WriteModel("RL-5.onnx");
            WriteModel("something-else.onnx");

            var catalog = new BotTypeCatalog(modelDirectory: _modelDirectory);

            Assert.Equal(
                new[] { "Default", "Aggressive", "Friendly", "Greedy", "Random", GameConstants.BestRlBotType, "RL-2", "RL-5", "RL-10" },
                catalog.Available.ToArray());
        }

        [Fact]
        public void ResolveBestRlModelPath_PrefersConfiguredTargetAndFallsBackToHighestGeneration()
        {
            Assert.Null(BotTypeCatalog.ResolveBestRlModelPath(_modelDirectory));

            WriteModel("RL-3.onnx");
            WriteModel("RL-8.onnx");
            Assert.Equal(Path.Combine(_modelDirectory, "RL-8.onnx"), BotTypeCatalog.ResolveBestRlModelPath(_modelDirectory));

            WriteModel($"{BotTypeCatalog.BestRlModelTarget}.onnx");
            Assert.Equal(
                Path.Combine(_modelDirectory, $"{BotTypeCatalog.BestRlModelTarget}.onnx"),
                BotTypeCatalog.ResolveBestRlModelPath(_modelDirectory));
        }

        [Fact]
        public void Available_ScansTheDirectoryOnlyOnce()
        {
            WriteModel("RL-99.onnx");

            var catalog = new BotTypeCatalog(modelDirectory: _modelDirectory);
            Assert.Contains(GameConstants.BestRlBotType, catalog.Available);
            Assert.Contains("RL-99", catalog.Available);

            // Delete the model out from under the catalog. A cached catalog still reports it; one that
            // re-scans per call would not - which is the whole point.
            File.Delete(Path.Combine(_modelDirectory, "RL-99.onnx"));

            Assert.Contains(GameConstants.BestRlBotType, catalog.Available);
            Assert.Contains("RL-99", catalog.Available);
        }

        [Fact]
        public void Available_WithAMissingDirectory_StillOffersTheBuiltInStrategies()
        {
            var catalog = new BotTypeCatalog(modelDirectory: Path.Combine(_modelDirectory, "does-not-exist"));

            Assert.Contains("Default", catalog.Available);
            Assert.DoesNotContain(GameConstants.BestRlBotType, catalog.Available);
            Assert.DoesNotContain("RL", catalog.Available);
        }
    }
}
