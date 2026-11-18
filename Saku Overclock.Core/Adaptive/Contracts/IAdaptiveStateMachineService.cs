using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Adaptive.Contracts;

public interface IAdaptiveStateMachineService
{
    /// <summary>
    ///     Update state machine, used in BackgroundDataUpdater
    /// </summary>
    void Update(in SensorsInformation sensors);
}