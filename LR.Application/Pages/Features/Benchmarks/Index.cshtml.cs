using LR.Core.Interfaces;
using LR.Core.Models.Benchmarks;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace LR.Application.Pages.Features.Benchmarks;

public class IndexModel : PageModel
{
    private readonly IBenchmarkRegistryService _benchmarkRegistry;

    public IndexModel(IBenchmarkRegistryService benchmarkRegistry)
    {
        _benchmarkRegistry = benchmarkRegistry;
    }

    public BenchmarkOverview Overview { get; set; } = default!;

    public void OnGet()
    {
        Overview = _benchmarkRegistry.GetOverview();
    }
}
