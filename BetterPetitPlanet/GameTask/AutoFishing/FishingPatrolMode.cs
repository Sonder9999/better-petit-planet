using System;
using System.Threading;
using System.Threading.Tasks;
using BetterPetitPlanet.GameTask.Navigation.V2.Runtime;

namespace BetterPetitPlanet.GameTask.AutoFishing;

// Preserve the original numeric values for existing configurations.
public enum FishingPatrolMode { Stationary = 0, Inland = 1, Coastal = 2 }

internal static class FishingPatrolModeExtensions
{
    internal static FishingPatrolMode FromConfig(string? mode) => mode switch
    {
        "Coastal" or "ShorelineCoastal" or "2" or "3" => FishingPatrolMode.Coastal,
        "Inland" or "ShorelineInland" or "1" or "4" => FishingPatrolMode.Inland,
        _ => FishingPatrolMode.Stationary
    };

    internal static string DisplayName(this FishingPatrolMode mode) => mode switch
    {
        FishingPatrolMode.Stationary => "原地钓鱼",
        FishingPatrolMode.Coastal => "海边巡岸",
        FishingPatrolMode.Inland => "内陆多池",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    internal static NavCase NavigationCase(this FishingPatrolMode mode) => mode switch
    {
        FishingPatrolMode.Coastal => NavCase.FishCoast,
        FishingPatrolMode.Inland => NavCase.FishInland,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}

public interface IFishingPatrolActions
{
    Task FishAtStopAsync(CancellationToken ct);
    void ReleaseInputs();
    void ReportPatrolStage(string stage, int? loop = null) { }
}
