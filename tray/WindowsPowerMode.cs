using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Hotspot.Tray;

/// <summary>Outcome of requesting Best performance for the active power source.</summary>
internal enum PowerModeSwitchStatus
{
    Applied,
    NotApplied,
    Unavailable,
    Failed
}

/// <summary>Switch result with any user-facing status or recovery message.</summary>
internal readonly record struct PowerModeSwitchResult(PowerModeSwitchStatus Status, string? Message = null);

/// <summary>Controls Windows' user-configured power mode without changing the inactive source.</summary>
internal interface IPowerModeController
{
    /// <summary>Returns true only if Best performance is saved for the active power source.</summary>
    bool IsBestPerformanceConfigured();

    /// <summary>Requests Best performance and waits briefly for the effective mode to confirm it.</summary>
    Task<PowerModeSwitchResult> SetBestPerformanceAsync();

    /// <summary>Opens Windows Power &amp; battery settings.</summary>
    void OpenSettings();
}

/// <summary>Changes and verifies the user-configured mode for the active power source.</summary>
internal sealed class WindowsPowerModeController : IPowerModeController
{
    private const int MinimumWindows11Build = 22631;
    private const int EffectivePowerModeVersion = 2;
    private static readonly Guid BestPerformance = new("ded574b5-45a0-4f42-8737-46345c09c238");
    private static readonly TimeSpan ApplyTimeout = TimeSpan.FromSeconds(2);
    private bool _configurationReadFailureLogged;

    /// <summary>Checks the saved Windows setting, not the effective mode reported by the collector.</summary>
    public bool IsBestPerformanceConfigured()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumWindows11Build)) return false;
        if (!GetSystemPowerStatus(out SystemPowerStatus powerStatus))
            return ConfigurationReadFailed($"Couldn't read the power source (error {Marshal.GetLastWin32Error()}).");
        if (powerStatus.AcLineStatus is not (AcOnline or AcOffline))
            return ConfigurationReadFailed("Windows couldn't identify the active power source.");

        try
        {
            uint error = powerStatus.AcLineStatus == AcOnline
                ? PowerGetUserConfiguredACPowerMode(out Guid mode)
                : PowerGetUserConfiguredDCPowerMode(out mode);
            return error == 0 ? mode == BestPerformance
                : ConfigurationReadFailed($"Couldn't read the saved power mode (error {error}).");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            return ConfigurationReadFailed(error.Message);
        }
    }

    /// <summary>Logs a failed live read once per controller without assuming which mode is saved.</summary>
    private bool ConfigurationReadFailed(string message)
    {
        if (!_configurationReadFailureLogged) TrayLog.Write($"power mode: {message}");
        _configurationReadFailureLogged = true;
        return false;
    }

    /// <summary>Sets Best performance for AC or battery, without changing the other source's setting.</summary>
    public async Task<PowerModeSwitchResult> SetBestPerformanceAsync()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumWindows11Build))
            return new(PowerModeSwitchStatus.Unavailable, "Switching needs Windows 11 version 23H2 or newer.");

        if (!GetSystemPowerStatus(out SystemPowerStatus powerStatus))
            return new(PowerModeSwitchStatus.Failed,
                $"Windows couldn't read the power source (error {Marshal.GetLastWin32Error()}).");

        if (powerStatus.AcLineStatus is not (AcOnline or AcOffline))
            return new(PowerModeSwitchStatus.Unavailable, "Windows couldn't tell whether the PC is plugged in or on battery.");

        EffectivePowerModeObserver? observer = EffectivePowerModeObserver.Register(out int registrationError);
        if (observer is null)
            return new(PowerModeSwitchStatus.Failed,
                $"Windows couldn't check the active power mode (error 0x{unchecked((uint)registrationError):X8}).");

        using (observer)
        {
            uint error = SetForPowerSource(
                powerStatus.AcLineStatus == AcOnline,
                guid => PowerSetUserConfiguredACPowerMode(ref guid),
                guid => PowerSetUserConfiguredDCPowerMode(ref guid));
            if (error != 0)
                return new(PowerModeSwitchStatus.Failed, $"Windows couldn't switch power modes (error {error}).");

            return await observer.WaitForBestPerformanceAsync(ApplyTimeout)
                ? new(PowerModeSwitchStatus.Applied)
                : new(PowerModeSwitchStatus.NotApplied, "Windows kept a slower mode.");
        }
    }

    /// <summary>Opens Windows Power &amp; battery settings for unsupported or blocked changes.</summary>
    public void OpenSettings()
    {
        using Process? settings = Process.Start(new ProcessStartInfo("ms-settings:powersleep") { UseShellExecute = true });
    }

    /// <summary>Calls only the setter for the currently active power source.</summary>
    internal static uint SetForPowerSource(bool acOnline, Func<Guid, uint> setAc, Func<Guid, uint> setDc) =>
        acOnline ? setAc(BestPerformance) : setDc(BestPerformance);

    private const byte AcOffline = 0;
    private const byte AcOnline = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    private enum EffectivePowerMode
    {
        BatterySaver,
        BestEfficiency,
        Balanced,
        HighPerformance,
        MaxPerformance,
        Game,
        MixedReality
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EffectivePowerModeCallback(EffectivePowerMode mode, IntPtr context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetUserConfiguredACPowerMode(out Guid powerModeGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerGetUserConfiguredDCPowerMode(out Guid powerModeGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetUserConfiguredACPowerMode(ref Guid powerModeGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern uint PowerSetUserConfiguredDCPowerMode(ref Guid powerModeGuid);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern int PowerRegisterForEffectivePowerModeNotifications(
        int version, EffectivePowerModeCallback callback, IntPtr context, out IntPtr registrationHandle);

    [DllImport("powrprof.dll", ExactSpelling = true)]
    private static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr registrationHandle);

    /// <summary>Keeps the native callback alive while awaiting an effective-mode change.</summary>
    private sealed class EffectivePowerModeObserver : IDisposable
    {
        private readonly TaskCompletionSource<bool> _bestPerformance = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly EffectivePowerModeCallback _callback;
        private IntPtr _registrationHandle;

        private EffectivePowerModeObserver() => _callback = OnPowerModeChanged;

        /// <summary>Registers a callback that immediately reports the current effective mode.</summary>
        public static EffectivePowerModeObserver? Register(out int error)
        {
            var observer = new EffectivePowerModeObserver();
            error = PowerRegisterForEffectivePowerModeNotifications(
                EffectivePowerModeVersion, observer._callback, IntPtr.Zero, out observer._registrationHandle);
            return error == 0 ? observer : null;
        }

        /// <summary>Returns true if Windows reports Best or Max performance before the timeout.</summary>
        public async Task<bool> WaitForBestPerformanceAsync(TimeSpan timeout)
        {
            try
            {
                return await _bestPerformance.Task.WaitAsync(timeout);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        /// <summary>Unregisters the native callback before releasing its delegate.</summary>
        public void Dispose()
        {
            if (_registrationHandle == IntPtr.Zero) return;
            int error = PowerUnregisterFromEffectivePowerModeNotifications(_registrationHandle);
            if (error != 0) throw new COMException("Windows couldn't unregister the power-mode callback.", error);
            _registrationHandle = IntPtr.Zero;
            GC.KeepAlive(_callback);
        }

        /// <summary>Completes the wait when the effective mode reaches a performance mode.</summary>
        private void OnPowerModeChanged(EffectivePowerMode mode, IntPtr context)
        {
            if (mode is EffectivePowerMode.HighPerformance or EffectivePowerMode.MaxPerformance)
                _bestPerformance.TrySetResult(true);
        }
    }
}
