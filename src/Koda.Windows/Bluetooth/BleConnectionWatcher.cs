using System.Collections.Concurrent;
using System.Globalization;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Koda.Core.Diagnostics;

namespace Koda.Windows.Bluetooth;

/// <summary>
/// Watches paired Bluetooth LE Association Endpoints (<c>System.Devices.Aep.IsConnected</c>)
/// and Bluetooth radio power state so Koda reconnects immediately when the G9N9N wakes
/// or the Bluetooth radio is re-enabled instead of waiting for the fallback poll timer.
/// </summary>
public sealed class BleConnectionWatcher : IDisposable
{
    public const string AepIsConnectedKey = "System.Devices.Aep.IsConnected";
    public const string AepDeviceAddressKey = "System.Devices.Aep.DeviceAddress";

    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, ulong> _idToAddress = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Radio> _monitoredRadios = [];
    private DeviceWatcher? _watcher;
    private bool _radioMonitorStarted;
    private bool _radioMonitorInFlight;
    private bool _restartScheduled;
    private volatile bool _disposed;

    public event Action<ulong, string>? DeviceOsConnected;
    public event Action<ulong>? DeviceOsDisconnected;
    public event Action? BluetoothRadioRestored;

    public void EnsureStarted()
    {
        lock (_lock)
        {
            if (_disposed) return;

            bool watcherActive = _watcher != null &&
                _watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted or DeviceWatcherStatus.Created;

            if (!watcherActive)
            {
                StopWatcherLocked();

                try
                {
                    var watcher = DeviceInformation.CreateWatcher(
                        BluetoothLEDevice.GetDeviceSelectorFromPairingState(true),
                        new[] { AepIsConnectedKey, AepDeviceAddressKey },
                        DeviceInformationKind.AssociationEndpoint);

                    watcher.Added += OnDeviceAdded;
                    watcher.Updated += OnDeviceUpdated;
                    watcher.Removed += OnDeviceRemoved;
                    watcher.Stopped += OnWatcherStopped;
                    watcher.Start();
                    _watcher = watcher;
                    KodaLog.Info("BLE", "Started WinRT AEP connection watcher for paired BLE remotes");
                }
                catch (Exception ex)
                {
                    KodaLog.Warn("BLE", $"Failed to start WinRT AEP connection watcher: {ex.Message}");
                }
            }

            if ((!_radioMonitorStarted || _monitoredRadios.Count == 0) && !_radioMonitorInFlight)
            {
                _radioMonitorInFlight = true;
                _ = StartRadioMonitorAsync();
            }
        }
    }

    public static bool TryParseIsConnected(IReadOnlyDictionary<string, object>? properties, out bool isConnected)
    {
        if (properties != null && properties.TryGetValue(AepIsConnectedKey, out object? raw) && raw is bool value)
        {
            isConnected = value;
            return true;
        }

        isConnected = false;
        return false;
    }

    public static bool TryParseBluetoothAddress(
        string? deviceId,
        IReadOnlyDictionary<string, object>? properties,
        out ulong address)
    {
        if (properties != null && properties.TryGetValue(AepDeviceAddressKey, out object? rawAddr))
        {
            if (rawAddr is string addrStr && TryParseMacAddress(addrStr, out address))
                return true;
            if (rawAddr is ulong ulongAddr && ulongAddr != 0)
            {
                address = ulongAddr;
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            int dashIdx = deviceId.LastIndexOf('-');
            if (dashIdx >= 0 && dashIdx + 1 < deviceId.Length)
            {
                string tail = deviceId[(dashIdx + 1)..];
                if (TryParseMacAddress(tail, out address))
                    return true;
            }
        }

        address = 0;
        return false;
    }

    public static bool TryParseMacAddress(string? value, out ulong address)
    {
        address = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;

        Span<char> hex = stackalloc char[12];
        int count = 0;
        foreach (char ch in value.Trim())
        {
            if (ch is ':' or '-' or ' ') continue;
            if (!Uri.IsHexDigit(ch) || count >= 12) return false;
            hex[count++] = ch;
        }

        if (count != 12) return false;
        return ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out address) && address != 0;
    }

    private bool IsCurrentWatcher(DeviceWatcher sender)
    {
        lock (_lock) return !_disposed && ReferenceEquals(_watcher, sender);
    }

    private void OnDeviceAdded(DeviceWatcher sender, DeviceInformation args)
    {
        if (!IsCurrentWatcher(sender)) return;
        if (!TryParseBluetoothAddress(args.Id, args.Properties, out ulong address)) return;

        _idToAddress[args.Id] = address;
        if (TryParseIsConnected(args.Properties, out bool isConnected) && isConnected)
        {
            KodaLog.Info("BLE", $"AEP watcher observed paired remote online: 0x{address:X12}");
            DeviceOsConnected?.Invoke(address, "aep_added");
        }
    }

    private void OnDeviceUpdated(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (!IsCurrentWatcher(sender)) return;
        if (!TryParseIsConnected(args.Properties, out bool isConnected)) return;

        if (!_idToAddress.TryGetValue(args.Id, out ulong address))
        {
            if (!TryParseBluetoothAddress(args.Id, args.Properties, out address)) return;
            _idToAddress[args.Id] = address;
        }

        if (isConnected)
        {
            KodaLog.Info("BLE", $"AEP watcher observed remote wake/online: 0x{address:X12}");
            DeviceOsConnected?.Invoke(address, "aep_updated");
        }
        else
        {
            DeviceOsDisconnected?.Invoke(address);
        }
    }

    private void OnDeviceRemoved(DeviceWatcher sender, DeviceInformationUpdate args)
    {
        if (!IsCurrentWatcher(sender)) return;
        _idToAddress.TryRemove(args.Id, out _);
    }

    private void OnWatcherStopped(DeviceWatcher sender, object args)
    {
        bool shouldRestart = false;
        lock (_lock)
        {
            if (_disposed || !ReferenceEquals(_watcher, sender)) return;
            if (!_restartScheduled)
            {
                _restartScheduled = true;
                shouldRestart = true;
            }
        }

        KodaLog.Info("BLE", $"WinRT AEP connection watcher stopped (Status={sender.Status})");
        if (shouldRestart)
        {
            _ = RestartWatcherAfterDelayAsync();
        }
    }

    private async Task RestartWatcherAfterDelayAsync()
    {
        try
        {
            await Task.Delay(1500).ConfigureAwait(false);
            if (_disposed) return;
            EnsureStarted();
        }
        catch { }
        finally
        {
            lock (_lock) _restartScheduled = false;
        }
    }

    private async Task StartRadioMonitorAsync()
    {
        try
        {
            var radios = await Radio.GetRadiosAsync().AsTask().ConfigureAwait(false);
            lock (_lock)
            {
                if (_disposed) return;
                foreach (var radio in radios)
                {
                    if (radio.Kind != RadioKind.Bluetooth) continue;
                    bool exists = false;
                    for (int i = 0; i < _monitoredRadios.Count; i++)
                    {
                        if (string.Equals(_monitoredRadios[i].Name, radio.Name, StringComparison.OrdinalIgnoreCase) &&
                            ReferenceEquals(_monitoredRadios[i], radio))
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (exists) continue;
                    radio.StateChanged += OnRadioStateChanged;
                    _monitoredRadios.Add(radio);
                }
                if (_monitoredRadios.Count > 0)
                {
                    _radioMonitorStarted = true;
                }
            }
        }
        catch (Exception ex)
        {
            KodaLog.Info("BLE", $"Bluetooth radio monitor unavailable: {ex.Message}");
        }
        finally
        {
            lock (_lock) _radioMonitorInFlight = false;
        }
    }

    private void OnRadioStateChanged(Radio sender, object args)
    {
        if (_disposed) return;
        if (sender.State == RadioState.On)
        {
            KodaLog.Info("BLE", "Bluetooth radio turned On; refreshing paired remote connection");
            EnsureStarted();
            BluetoothRadioRestored?.Invoke();
        }
    }

    private void StopWatcherLocked()
    {
        if (_watcher == null) return;
        var watcher = _watcher;
        _watcher = null;

        watcher.Added -= OnDeviceAdded;
        watcher.Updated -= OnDeviceUpdated;
        watcher.Removed -= OnDeviceRemoved;
        watcher.Stopped -= OnWatcherStopped;

        try
        {
            if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted)
                watcher.Stop();
        }
        catch { }
    }

    public void Dispose()
    {
        Radio[] radios;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            StopWatcherLocked();
            radios = _monitoredRadios.ToArray();
            _monitoredRadios.Clear();
        }

        foreach (var radio in radios)
        {
            try { radio.StateChanged -= OnRadioStateChanged; } catch { }
        }
        _idToAddress.Clear();
    }
}
