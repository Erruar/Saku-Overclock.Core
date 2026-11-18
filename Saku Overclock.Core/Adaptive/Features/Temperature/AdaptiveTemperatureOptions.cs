namespace Saku_Overclock.Core.Adaptive.Features.Temperature;

public sealed class AdaptiveTemperatureOptions
{
    /// <summary>
    ///     Idle/Burst °C temperature limit
    /// </summary>
    public double Floor { get; init; } = 80; 
    
    /// <summary>
    ///     Maximum °C temperature limit
    /// </summary>
    public double Ceiling { get; init; } = 95; 
    
    /// <summary>
    ///     Burst equire Intensity
    /// </summary>
    public double IntensityHigh { get; init; } = 0.50; 
    
    /// <summary>
    ///     Burst exit Intensity
    /// </summary>
    public double IntensityLow { get; init; } = 0.25; 
    
    /// <summary>
    ///     EMA Intensity duration
    /// </summary>
    public double SmoothingSeconds { get; init; } = 1.0;
    
    /// <summary>
    ///     Burst to sustain duration
    /// </summary>
    public double SustainedAfterSeconds { get; init; } = 5.0;
    
    /// <summary>
    ///     Burst gap duration
    /// </summary>
    public double DipToleranceSeconds { get; init; } = 1.0;
    
    /// <summary>
    ///     Sustain to Cooldown duration
    /// </summary>
    public double CooldownDebounceSeconds { get; init; } = 2.0; 
    
    /// <summary>
    ///     Power limit hold duration time
    /// </summary>
    public double CooldownHoldSeconds { get; init; } = 30.0; 
    
    /// <summary>
    ///     Rise rate °C/с
    /// </summary>
    public double RiseRate { get; init; } = 1.0;
    
    /// <summary>
    ///     Fill rate °C/с
    /// </summary>
    public double FallRate { get; init; } = 0.5;
    
    /// <summary>
    ///     Power limit bound ratio (Value >= ratio * Limit)
    /// </summary>
    public double PowerBoundRatio { get; init; } = 0.95;
    
    /// <summary>
    ///     Temperature bound ratio margin (CpuTempValue >= CpuTempLimit - margin)
    /// </summary>
    public double TempBoundMargin { get; init; } = 3.0;
    
    /// <summary>
    ///     Burst freeze margin
    /// </summary>
    public double FreezeMargin { get; init; } = 1.0; 
    
    /// <summary>
    ///     Temperature hysteresis °C (adjust step)
    /// </summary>
    public double Hysteresis { get; init; } = 1.0;
    
    /// <summary>
    ///     Fallback temperature (if sensor read failed)
    /// </summary>
    public double FallbackTemperature { get; init; } = 90;
    
    /// <summary>
    ///     Temperature clamp (to avoid impossible temperature)
    /// </summary>
    public double MaxValidTemperature { get; init; } = 120;
}