// Mono Start
using NUnit.Framework;
using Robust.Packaging.AssetProcessing;

namespace Robust.Packaging.Tests;

[TestFixture]
internal sealed class ServerResourcePathsTest
{
    [Test]
    public async Task PreserveClientRsiPaths()
    {
        var directory = Path.GetFullPath("../../../../Resources/Textures/error.rsi", TestContext.CurrentContext.TestDirectory);
        var graph = new RobustClientAssetGraph();
        var collector = new AssetPassTestCollector();
        collector.AddDependency(graph.Output);
        AssetGraph.CalculateGraph([..graph.AllPasses, collector], new PackageLoggerNUnit(TestContext.Out));

        await RobustSharedPackaging.DoResourceCopy(directory, graph.Input, RobustSharedPackaging.SharedIgnoredResources,
            "Textures/error.rsi");
        graph.Input.InjectFinished();
        await collector.FinishedTask;

        Assert.That(collector.Files.Select(file => file.Path), Is.EquivalentTo(new[]
        {
            "Textures/error.rsi/meta.json",
            "Textures/error.rsi/error.png",
        }));
    }

    [Test]
    public void RejectMissingStateFile()
    {
        var graph = new RobustServerAssetGraph(parallel: false);
        AssetGraph.CalculateGraph(graph.AllPasses);
        graph.InputResources.InjectFileFromText("Textures/test.rsi/meta.json", """
            {"version":1,"size":{"x":32,"y":32},"states":[{"name":"missing"}]}
            """);
        graph.InputCore.InjectFinished();
        Assert.That(graph.InputResources.InjectFinished, Throws.TypeOf<InvalidDataException>()
            .With.Message.Contains("/Textures/test.rsi/missing.png"));
    }

    [Test]
    public async Task IndexStrippedResources()
    {
        Assert.That(RobustServerPackaging.ServerIgnoresResources, Does.Not.Contain("Textures"));
        var graph = new RobustServerAssetGraph();
        var collector = new AssetPassTestCollector();
        collector.AddDependency(graph.Output);
        AssetGraph.CalculateGraph([..graph.AllPasses, collector], new PackageLoggerNUnit(TestContext.Out));

        var input = graph.InputResources;
        input.InjectFileFromText("Textures/test.rsi/meta.json", """
            {"version":1,"size":{"x":32,"y":32},"states":[{"name":"valid"}]}
            """);
        input.InjectFileFromMemory("Textures/test.rsi/valid.png", Array.Empty<byte>());
        input.InjectFileFromMemory("Textures/test.rsi/orphan.png", Array.Empty<byte>());
        input.InjectFileFromMemory("Textures/icon.png", Array.Empty<byte>());
        input.InjectFileFromMemory("Textures/source.svg", Array.Empty<byte>());
        var emptyWave = Convert.FromHexString(
            "524946462400000057415645666D74201000000001000100401F0000401F0000010008006461746100000000");
        input.InjectFileFromMemory("Audio/test.wav", emptyWave);
        input.InjectFileFromMemory("Maps/test.wav", emptyWave);
        input.InjectFileFromMemory("Textures/test.wav", emptyWave);
        input.InjectFileFromText("Audio/attributions.yml", "");
        input.InjectFinished();
        graph.InputCore.InjectFinished();
        await collector.FinishedTask;

        Assert.That(collector.Files.Select(file => file.Path), Is.EquivalentTo(new[]
        {
            "Resources/Prototypes/_audio_metadata.yml",
            "Resources/server-resource-paths.txt",
        }));
        using var paths = new StreamReader(collector.Files.Single(f => f.Path.EndsWith(".txt")).Open());
        Assert.That(paths.ReadToEnd(), Is.EqualTo(
            "/Audio/test.wav\n/Textures/icon.png\n/Textures/test.rsi/meta.json\n/Textures/test.rsi/valid.png\n/Textures/test.wav"));
        using var metadata = new StreamReader(collector.Files.Single(f => f.Path.EndsWith(".yml")).Open());
        Assert.That(metadata.ReadToEnd(), Does.Contain("/Textures/test.wav"));
    }
}
// Mono End
