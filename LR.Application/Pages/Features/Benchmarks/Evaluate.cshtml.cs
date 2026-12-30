using LR.Core.Interfaces;
using LR.Core.Models.Benchmarks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace LR.Application.Pages.Features.Benchmarks;

public class EvaluateModel : PageModel
{
    private readonly IBenchmarkRegistryService _benchmarkRegistry;

    public EvaluateModel(IBenchmarkRegistryService benchmarkRegistry)
    {
        _benchmarkRegistry = benchmarkRegistry;
    }

    [BindProperty(SupportsGet = true)]
    public string? Case { get; set; }

    [BindProperty(SupportsGet = true)]
    public string Rater { get; set; } = "marco";

    public bool Available { get; set; }
    public string? Warning { get; set; }
    public BenchmarkCaseInfo? SelectedCase { get; set; }
    public IReadOnlyList<BenchmarkCaseInfo> QualityCases { get; set; } = [];
    public IReadOnlyList<BenchmarkEvaluationInfo> Evaluations { get; set; } = [];

    public void OnGet()
    {
        var overview = _benchmarkRegistry.GetOverview();
        Available = overview.Available;
        Warning = overview.Warning;
        Evaluations = overview.Evaluations;
        QualityCases = overview.Cases
            .Where(c => string.Equals(c.Kind, "quality", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Rater = string.IsNullOrWhiteSpace(Rater) ? "marco" : Rater.Trim();

        if (!string.IsNullOrWhiteSpace(Case))
        {
            var requested = Case.Trim();
            Case = requested;
            SelectedCase = QualityCases.FirstOrDefault(c => string.Equals(c.Id, requested, StringComparison.OrdinalIgnoreCase))
                ?? overview.Cases.FirstOrDefault(c => string.Equals(c.Id, requested, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(c.Kind, "quality", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            Case = null;
        }
    }
}
