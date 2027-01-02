using LR.Application.Pages.Features.Presets;
using LR.Core.Models;

namespace LR.Core.Tests.Services;

public class PresetViewModelMapperTests
{
    [Fact]
    public void SpecFleetFields_RoundTripThroughViewModel()
    {
        var preset = new ModelPreset
        {
            Name = "p",
            ModelPath = "m.gguf",
            SpecDraftSampling = "probabilistic",
            SpecDraftNUBatch = 256,
            SpecDraftThreadsBatch = 8,
            SpecDefault = true,
            SpecNgramModNMatch = 24,
            SpecNgramModNMin = 16,
            SpecNgramModNMax = 64,
        };

        var viewModel = new PresetViewModel();
        PresetViewModelMapper.ToViewModel(preset, viewModel);

        Assert.Equal("probabilistic", viewModel.SpecDraftSampling);
        Assert.Equal(256, viewModel.SpecDraftNUBatch);
        Assert.Equal(8, viewModel.SpecDraftThreadsBatch);
        Assert.True(viewModel.SpecDefault);
        Assert.Equal(24, viewModel.SpecNgramModNMatch);
        Assert.Equal(16, viewModel.SpecNgramModNMin);
        Assert.Equal(64, viewModel.SpecNgramModNMax);

        var roundTripped = new ModelPreset();
        PresetViewModelMapper.ApplyToEntity(viewModel, roundTripped);

        Assert.Equal("probabilistic", roundTripped.SpecDraftSampling);
        Assert.Equal(256, roundTripped.SpecDraftNUBatch);
        Assert.Equal(8, roundTripped.SpecDraftThreadsBatch);
        Assert.True(roundTripped.SpecDefault);
        Assert.Equal(24, roundTripped.SpecNgramModNMatch);
        Assert.Equal(16, roundTripped.SpecNgramModNMin);
        Assert.Equal(64, roundTripped.SpecNgramModNMax);
    }

    [Fact]
    public void ApplyToEntity_NormalizesSamplingAndBlankToNull()
    {
        var viewModel = new PresetViewModel
        {
            Name = "p",
            ModelPath = "m.gguf",
            SpecDraftSampling = "  PROBABILISTIC ",
        };
        var preset = new ModelPreset();
        PresetViewModelMapper.ApplyToEntity(viewModel, preset);
        Assert.Equal("probabilistic", preset.SpecDraftSampling);

        viewModel.SpecDraftSampling = "   ";
        PresetViewModelMapper.ApplyToEntity(viewModel, preset);
        Assert.Null(preset.SpecDraftSampling);
    }
}
