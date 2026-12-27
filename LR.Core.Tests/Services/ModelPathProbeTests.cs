using LR.Core.Services;

namespace LR.Core.Tests.Services;

public sealed class ModelPathProbeTests
{
    [Fact]
    public void ProbeReportsExistingFileAndDirectoryAvailable()
    {
        var dir = Directory.CreateTempSubdirectory("lr-probe-");
        try
        {
            var file = Path.Combine(dir.FullName, "model.gguf");
            File.WriteAllBytes(file, [1, 2, 3]);

            Assert.True(ModelPathProbe.Probe(file).Available);
            Assert.True(ModelPathProbe.Probe(dir.FullName).Available);
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void ProbeReportsMissingFileUnavailableWithReason()
    {
        var missing = Path.Combine(Path.GetTempPath(), "lr-probe-missing-" + Guid.NewGuid().ToString("N"), "model.gguf");
        var result = ModelPathProbe.Probe(missing);
        Assert.False(result.Available);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    public void ProbeExpandsSplitGgufShards()
    {
        var dir = Directory.CreateTempSubdirectory("lr-probe-split-");
        try
        {
            var first = Path.Combine(dir.FullName, "Model-00001-of-00002.gguf");
            var second = Path.Combine(dir.FullName, "Model-00002-of-00002.gguf");
            File.WriteAllBytes(first, [1]);

            Assert.False(ModelPathProbe.Probe(first).Available);

            File.WriteAllBytes(second, [2]);
            Assert.True(ModelPathProbe.Probe(first).Available);
            Assert.Equal(2, ModelPathProbe.ExpandPaths(first).Count);
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void RemoteUrlsAreSkippedByExpansionAndConsideredAvailable()
    {
        Assert.Empty(ModelPathProbe.ExpandPaths("https://example.test/model.gguf"));
        Assert.True(ModelPathProbe.Probe("https://example.test/model.gguf").Available);
    }
}
