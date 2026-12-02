using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Saku_Overclock.Core.Adaptive.Contracts;
using Saku_Overclock.Core.Adaptive.Features.BoostDuration;
using Saku_Overclock.Core.Contracts;
using Saku_Overclock.Core.Helpers;
using Saku_Overclock.Shared.Models;

namespace Saku_Overclock.Core.Services;

public sealed unsafe class AdaptiveMetricsWriterService : IAdaptiveMetricsWriterService, IDisposable
{
    private readonly IAdaptiveFeatureHost _host;
    private readonly ILogger<AdaptiveMetricsWriterService> _logger;
    private IntPtr _mappingHandle;
    private IntPtr _viewPtr;
    private AdaptiveMetricsShared* _data;
    private bool _failed;

    public AdaptiveMetricsWriterService(IAdaptiveFeatureHost host, ILogger<AdaptiveMetricsWriterService> logger)
    {
        _host = host;
        _logger = logger;
    }

    public void Update()
    {
        if (_data == null && !TryCreate())
        {
            return;
        }

        var d = _data;
        var power = _host.Power;
        var temperature = _host.Temperature;

        d->Iteration++; // Odd: write in progress
        Thread.MemoryBarrier();

        d->Version = AdaptiveMetricsShared.CurrentVersion;
        d->Timestamp = DateTime.UtcNow.Ticks;

        d->PowerActive = power.IsActive;
        if (power.IsActive)
        {
            var m = power.GetMetrics();
            Write(m.State, d->PowerState);
            Write(m.Source, d->PowerSource);
            Write(m.DeviceClass.ToString(), d->PowerDeviceClass);
            Write(m.Reason.ToString(), d->PowerReason);
            Write(m.Throttle.ToString().Replace(", ", "|"), d->PowerThrottle);
            d->PowerTarget = m.Target;
            d->PowerFloor = m.Floor;
            d->PowerCeiling = m.Ceiling;
            d->PowerValue = m.Power;
            d->PowerAverage = m.AveragePower;
            d->PowerLimitSustained = m.LimitSustained;
            d->PowerLimitAverage = m.LimitAverage;
            d->PowerLimitFast = m.LimitFast;
            d->PowerLimitStt = m.LimitStt;
            d->SweetSpot = m.SweetSpot;
            d->SweetSpotOpen = m.SweetSpotOpen;
            d->BoostUsed = m.BoostUsed;
            d->BoostBudget = m.BoostBudget;
            d->CalibrationLevel = m.CalibrationLevel;
            d->ThermalResistance = m.ThermalResistance;
            d->ThermalTimeConstant = m.ThermalTimeConstant;
            d->SustainablePower = m.SustainablePower;
            d->BurstPower = m.BurstPower;
            d->IdlePower = m.IdlePower;
        }

        d->TemperatureActive = temperature.IsActive;
        if (temperature.IsActive)
        {
            Write(temperature.StateName, d->TemperatureState);
            Write(temperature.LastReason.ToString(), d->TemperatureReason);
            d->TemperatureLimit = temperature.CurrentLimit;
            d->TemperatureIntensity = temperature.Intensity;
        }

        var turbo = _host.Turbo;
        d->TurboActive = turbo.IsActive;
        if (turbo.IsActive)
        {
            Write(turbo.Stage.ToString(), d->TurboStage);
            d->TurboSlowTime = turbo.Stage is AdaptiveTurboFeature.TurboStage.Observing
                or AdaptiveTurboFeature.TurboStage.WaitingPlatform ? double.NaN : turbo.SlowTime;
            d->TurboFastTime = turbo.Stage is AdaptiveTurboFeature.TurboStage.Observing
                or AdaptiveTurboFeature.TurboStage.WaitingPlatform ? double.NaN : turbo.FastTime;
            d->TurboVendorSlowTime = turbo.VendorSlowTime;
            d->TurboVendorFastTime = turbo.VendorFastTime;
        }

        var undervolt = _host.Undervolt.GetMetrics();
        d->UndervoltActive = undervolt.IsActive;
        if (undervolt.IsActive)
        {
            Write(undervolt.Stage, d->UndervoltStage);
            Write(undervolt.Phase, d->UndervoltPhase);
            Write(undervolt.Mode, d->UndervoltMode);
            Write(undervolt.Status, d->UndervoltStatus);

            // The stats come from the feature (they include the all-core pseudo slot), the array is per slot
            d->UndervoltAppliedMin = undervolt.AppliedMin;
            d->UndervoltAppliedMax = undervolt.AppliedMax;
            d->UndervoltAppliedAvg = undervolt.AppliedAvg;
            d->UndervoltAppliedCount = undervolt.AppliedCount;
            for (var i = 0; i < undervolt.Slots.Length && i < 16; i++)
            {
                d->UndervoltSlots[i] = undervolt.Slots[i];
            }

            d->UndervoltTestedSlot = undervolt.TestedSlot;
            d->UndervoltTestedLevel = undervolt.TestedLevel;
            d->UndervoltConfirmSeconds = undervolt.ConfirmSeconds;
            d->UndervoltConfirmProgress = undervolt.ConfirmProgress;
            d->UndervoltFailures = undervolt.Failures;
            d->UndervoltWheaErrors = undervolt.WheaErrors;
            d->UndervoltCrashes = undervolt.Crashes;
            d->UndervoltVerified = undervolt.Verified;
            d->UndervoltOcCapsRaw = undervolt.OcCapsRaw;
        }

        Thread.MemoryBarrier();
        d->Iteration++; // Even: consistent
        d->IterationEnd = d->Iteration;
    }

    private static void Write(string text, Span<char> target)
    {
        var length = Math.Min(text.Length, target.Length);
        text.AsSpan(0, length).CopyTo(target);
        if (length < target.Length)
        {
            target[length] = '\0';
        }
    }

    private bool TryCreate()
    {
        if (_failed)
        {
            return false;
        }

        try
        {
            var size = Unsafe.SizeOf<AdaptiveMetricsShared>();

            // SY = SYSTEM (rw access), BA = Administrators (rw access), AU = Authenticated Users (r access)
            const string sddl = "D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;AU)";
            if (!NativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptor(
                    sddl, 1, out var pSecurityDescriptor, out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                var sa = new NativeMethods.SecurityAttributes
                {
                    nLength = Marshal.SizeOf<NativeMethods.SecurityAttributes>(),
                    lpSecurityDescriptor = pSecurityDescriptor,
                    bInheritHandle = 0
                };

                _mappingHandle = NativeMethods.CreateFileMapping(new IntPtr(-1), ref sa, NativeMethods.PageReadwrite,
                    0, (uint)size, AdaptiveMetricsShared.MapName);
                if (_mappingHandle == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            finally
            {
                NativeMethods.LocalFree(pSecurityDescriptor);
            }

            _viewPtr = NativeMethods.MapViewOfFile(_mappingHandle, NativeMethods.FileMapAllAccess, 0, 0, (nuint)size);
            if (_viewPtr == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            _data = (AdaptiveMetricsShared*)_viewPtr;
            return true;
        }
        catch (Exception ex)
        {
            _failed = true; // Metrics are optional, never break the sensors loop
            _logger.LogError(ex, "Adaptive metrics shared memory is unavailable");
            Dispose();
            return false;
        }
    }

    public void Dispose()
    {
        if (_viewPtr != IntPtr.Zero)
        {
            NativeMethods.UnmapViewOfFile(_viewPtr);
            _viewPtr = IntPtr.Zero;
        }

        if (_mappingHandle != IntPtr.Zero)
        {
            NativeMethods.CloseHandle(_mappingHandle);
            _mappingHandle = IntPtr.Zero;
        }

        _data = null;
    }
}
