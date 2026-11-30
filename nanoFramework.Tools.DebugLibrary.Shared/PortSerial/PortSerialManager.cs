// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using nanoFramework.Tools.Debugger.Mcumgr;
using nanoFramework.Tools.Debugger.WireProtocol;

namespace nanoFramework.Tools.Debugger.PortSerial
{
    public partial class PortSerialManager : PortBase
    {
        private readonly DeviceWatcher _deviceWatcher;

        // Serial device watchers started flag
        private bool _watchersStarted = false;

        // the device watcher auto start (requested in the constructor) no longer applies
        private bool _autoStartCancelled = false;
        private readonly object _autoStartLock = new object();

        private volatile bool _disposed = false;

        // cancels the validation of the devices reported by the device watcher, when the watcher is stopped
        private volatile CancellationTokenSource _validationCancellation = new CancellationTokenSource();

        private readonly Random _delay = new Random(DateTime.Now.Millisecond);

        private readonly ConcurrentDictionary<string, CachedDeviceInfo> _devicesCache = new ConcurrentDictionary<string, CachedDeviceInfo>();

        // cancels the validation of the device on a port, when that port departs (or the watcher is stopped)
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _portValidations = new ConcurrentDictionary<string, CancellationTokenSource>();

        public int BootTime { get; set; }

        /// <summary>
        /// Gets or sets whether serial ports that don't answer as a nanoFramework device are probed for the MCUboot SMP
        /// (serial recovery) client. Devices found that way are added to the list of devices with
        /// <see cref="NanoDeviceBase.IsMcubootSmp"/> set. Default is <see langword="true"/>.
        /// </summary>
        /// <remarks>
        /// Probing writes an SMP request to the port, so it can be disabled if that is a concern for the devices connected.
        /// </remarks>
        public bool EnableMcubootSmpProbe { get; set; } = true;

        /// <summary>
        /// Creates an Serial debug client
        /// </summary>
        /// <param name="startDeviceWatchers">Indicates whether to start the device watcher.</param>
        /// <param name="portExclusionList">The collection of serial ports to ignore when searching for devices.
        /// Changes in the collection after the start of the device watcher are taken into account.</param>
        /// <param name="bootTime"></param>
        /// <param name="enableMcubootSmpProbe">Indicates whether to look for devices running the MCUboot SMP client on the ports that don't answer as nanoFramework devices.</param>
        public PortSerialManager(bool startDeviceWatchers = true, List<string> portExclusionList = null, int bootTime = 3000, bool enableMcubootSmpProbe = true)
        {
            _deviceWatcher = new(this);

            BootTime = bootTime;
            EnableMcubootSmpProbe = enableMcubootSmpProbe;

            if (portExclusionList != null)
            {
                PortExclusionList = portExclusionList;
            }

            // subscribe before anything can start the watcher, so no event is missed
            InitializeDeviceWatchers();

            if (startDeviceWatchers)
            {
                Task.Factory.StartNew(() =>
                {
                    lock (_autoStartLock)
                    {
                        // don't start if the caller has already taken control of the watchers
                        // (e.g. called StopDeviceWatchers() before this task got to run)
                        if (!_autoStartCancelled)
                        {
                            StartSerialDeviceWatchers();
                        }
                    }
                });
            }
        }

        public override void ReScanDevices()
        {
            ThrowIfDisposed();

            CancelAutoStart();

            // need to reset this here to have intimidate effect
            IsDevicesEnumerationComplete = false;

            Task.Run(delegate
            {
                StopDeviceWatchersInternal();

                StartDeviceWatchersInternal();
            });
        }

        public override void StartDeviceWatchers()
        {
            ThrowIfDisposed();

            CancelAutoStart();

            if (!_watchersStarted)
            {
                StartDeviceWatchersInternal();
            }
        }

        public override void StopDeviceWatchers()
        {
            if (_disposed)
            {
                // already stopped when disposing
                return;
            }

            CancelAutoStart();

            StopDeviceWatchersInternal();
        }

        private void CancelAutoStart()
        {
            lock (_autoStartLock)
            {
                _autoStartCancelled = true;
            }
        }

        private void ThrowIfDisposed()
        {
#if NET10_0_OR_GREATER
            ObjectDisposedException.ThrowIf(_disposed, this);
#else
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(PortSerialManager));
            }
#endif
        }

        /// <inheritdoc/>
        protected override void Dispose(bool disposing)
        {
            lock (_autoStartLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;

                // in case the constructor task hasn't started the watcher yet
                _autoStartCancelled = true;
            }

            if (disposing)
            {
                // abort the device validations in progress, so that disposing doesn't wait for them to run their course
                _validationCancellation.Cancel();

                // dispose the watcher first: it can't be started again
                _deviceWatcher.Dispose();

                StopDeviceWatchersInternal();

                _deviceWatcher.Added -= OnDeviceAdded;
                _deviceWatcher.Removed -= OnDeviceRemoved;
                _deviceWatcher.AllNewDevicesAdded -= ProcessDeviceEnumerationComplete;

                // the watcher can't run again: nothing uses this one
                _validationCancellation.Dispose();
            }

            base.Dispose(disposing);
        }

        #region Device watcher management and host app status handling

        /// <summary>
        /// Initialize device watchers. Must call here the initialization methods for all devices that we want to set watch.
        /// </summary>
        private void InitializeDeviceWatchers()
        {
            _deviceWatcher.Added += OnDeviceAdded;
            _deviceWatcher.Removed += OnDeviceRemoved;
            _deviceWatcher.AllNewDevicesAdded += ProcessDeviceEnumerationComplete;
        }

        public void StartSerialDeviceWatchers()
        {
            ThrowIfDisposed();

            // Initialize the Serial device watchers to be notified when devices are connected/removed
            StartDeviceWatchersInternal();
        }

        /// <summary>
        /// Starts all device watchers including ones that have been individually stopped.
        /// </summary>
        private void StartDeviceWatchersInternal()
        {
            if (_disposed)
            {
                // e.g. a pending ReScanDevices() task
                return;
            }

            // Reset flag before starting the watcher so it is already false
            // when the new watcher thread begins.
            IsDevicesEnumerationComplete = false;

            _deviceWatcher.Start(PortExclusionList);

            _watchersStarted = true;
        }

        /// <summary>
        /// Stops all device watchers.
        /// </summary>
        private void StopDeviceWatchersInternal()
        {
            // abort the device validations in progress, so that stopping doesn't wait for them to run their course
            var validationCancellation = _validationCancellation;
            validationCancellation.Cancel();

            // stop the watcher (even if it's still starting) and wait for it to exit
            // (no wait if called from the watcher thread, e.g. from an event handler)
            bool stopped = _deviceWatcher.StopAndWait(Timeout.Infinite);

            // the validations of the next watcher run must not be cancelled
            _validationCancellation = new CancellationTokenSource();

            if (stopped)
            {
                // no validation can be using it anymore
                // (otherwise, e.g. stopping from an event handler, it's left for the GC)
                validationCancellation.Dispose();
            }

            NanoFrameworkDevicesRemoveAllSerial();

            _watchersStarted = false;
        }

        private void NanoFrameworkDevicesRemoveAllSerial()
        {
            List<string> devicesToRemove;

            // also clear nanoFramework devices list
            using (NanoFrameworkDevices.Lock())
            {
                devicesToRemove = NanoFrameworkDevices.OfType<NanoDevice<NanoSerialDevice>>().Select(nanoDevice => nanoDevice.DeviceId).ToList();
            }

            foreach (var deviceId in devicesToRemove)
            {
                RemoveDeviceFromList(deviceId);
            }
        }

        #endregion

        #region Methods to manage device list add, remove, etc
        /// <summary>
        /// Get the device that communicates via the serial port, provided it has been added to the
        /// list of known devices.
        /// </summary>
        /// <param name="portName">The port name of the device to get.</param>
        /// <returns>The <see cref="NanoDeviceBase"/> that communicates via the serial port, or <see langword="null"/> if the device is not found.</returns>
        public static NanoDeviceBase GetRegisteredDevice(string portName)
        {
            if (!string.IsNullOrWhiteSpace(portName))
            {
                var devices = NanoDeviceCollection.Instance;
                using (devices.Lock())
                {
                    return devices.FirstOrDefault(d => (d as NanoDevice<NanoSerialDevice>)?.DeviceId == portName);
                }
            }
            return null;
        }

        /// <summary>
        /// Adds a new <see cref="PortSerial"/> device to list of NanoFrameworkDevices.
        /// </summary>
        /// <param name="deviceId">The serial port name where the device is connected.</param>
        /// <returns>The device with the unique ID that is added or (if it was already discovered before) retrieved
        /// from the list of devices. Returns <see langword="null"/> if no device has been added.</returns>
        public override NanoDeviceBase AddDevice(string deviceId)
        {
            ThrowIfDisposed();

            return AddDeviceToListAsync(deviceId, CancellationToken.None);
        }

        /// <summary>
        /// Creates a <see cref="NanoDevice{NanoSerialDevice}"/> and adds it to the list of devices.
        /// </summary>
        /// <param name="deviceId">The AQS used to find this device</param>
        /// <param name="cancellationToken">Aborts the validation of the device.</param>
        private NanoDeviceBase AddDeviceToListAsync(
            string deviceId,
            CancellationToken cancellationToken)
        {
            // search the nanoFramework device list for a device with a matching interface ID
            var nanoFrameworkDeviceMatch = FindNanoFrameworkDevice(deviceId);

            // Add the device if it's new
            if (nanoFrameworkDeviceMatch is null)
            {
                OnLogMessageAvailable(NanoDevicesEventSource.Log.CandidateDevice(deviceId));

                // Create a new element for this device and...
                var newNanoFrameworkDevice = new NanoDevice<NanoSerialDevice>();
                newNanoFrameworkDevice.DeviceId = deviceId;
                var serialPort = new PortSerial(this, newNanoFrameworkDevice);
                newNanoFrameworkDevice.ConnectionPort = serialPort;
                newNanoFrameworkDevice.Transport = TransportType.Serial;

                var connectResult = serialPort.ConnectDevice(cancellationToken);

                if (connectResult == ConnectPortResult.Unauthorized)
                {
                    OnLogMessageAvailable(NanoDevicesEventSource.Log.UnauthorizedAccessToDevice(deviceId));
                }
                else if (connectResult == ConnectPortResult.Connected)
                {
                    if (CheckValidNanoFrameworkSerialDevice(newNanoFrameworkDevice, false, cancellationToken))
                    {
                        //add device to the collection
                        if (NanoFrameworkDeviceAdd(newNanoFrameworkDevice, cancellationToken))
                        {
                            OnLogMessageAvailable(NanoDevicesEventSource.Log.ValidDevice($"{newNanoFrameworkDevice.Description}"));
                            nanoFrameworkDeviceMatch = newNanoFrameworkDevice;
                        }
                    }
                    else
                    {
                        // disconnect
                        newNanoFrameworkDevice.Disconnect();

                        // devices powered by the USB cable and that feature a serial converter (like an FTDI chip) 
                        // are still booting when the USB enumeration event raises
                        // so need to give them enough time for the boot sequence to complete before trying to communicate with them

                        // Failing to connect to debugger engine on first attempt occurs frequently on dual USB devices like ESP32 WROVER KIT.
                        // Seems to be something related with both devices using the same USB endpoint
                        // Another reason is that an ESP32 takes around 3 seconds to complete the boot sequence and launch the CLR.
                        // Until then the device will look non responsive or invalid to the detection mechanism that we're using.
                        // A nice workaround for this seems to be adding an extra random wait so the comms are not simultaneous.

                        int delay;
                        lock (_delay)
                        {
                            delay = _delay.Next(200, 600);
                        }

                        if (cancellationToken.WaitHandle.WaitOne(BootTime + delay))
                        {
                            // validation aborted (the device watcher is being stopped): no 2nd attempt
                            OnLogMessageAvailable(NanoDevicesEventSource.Log.QuitDevice(deviceId));

                            return nanoFrameworkDeviceMatch;
                        }

                        OnLogMessageAvailable(NanoDevicesEventSource.Log.CheckingValidDevice($" {newNanoFrameworkDevice.DeviceId} *** 2nd attempt ***"));

                        connectResult = serialPort.ConnectDevice(cancellationToken);

                        if (connectResult == ConnectPortResult.Unauthorized)
                        {
                            OnLogMessageAvailable(NanoDevicesEventSource.Log.UnauthorizedAccessToDevice(deviceId));
                        }
                        else if (connectResult == ConnectPortResult.Connected)
                        {
                            if (CheckValidNanoFrameworkSerialDevice(newNanoFrameworkDevice, true, cancellationToken))
                            {
                                if (NanoFrameworkDeviceAdd(newNanoFrameworkDevice, cancellationToken))
                                {
                                    OnLogMessageAvailable(NanoDevicesEventSource.Log.ValidDevice($"{newNanoFrameworkDevice.Description}"));
                                }
                            }
                            else if (TryAddMcubootSmpDevice(newNanoFrameworkDevice, cancellationToken))
                            {
                                nanoFrameworkDeviceMatch = newNanoFrameworkDevice;
                            }
                            else
                            {
                                OnLogMessageAvailable(NanoDevicesEventSource.Log.QuitDevice(deviceId));
                            }
                        }
                        else
                        {
                            OnLogMessageAvailable(NanoDevicesEventSource.Log.QuitDevice(deviceId));
                        }
                    }
                }
                else
                {
                    OnLogMessageAvailable(NanoDevicesEventSource.Log.QuitDevice(deviceId));
                }
            }
            return nanoFrameworkDeviceMatch;
        }

        /// <summary>
        /// Looks for an MCUboot SMP client on the port of a device that failed the nanoFramework validation and, if found,
        /// adds it to the collection.
        /// </summary>
        /// <returns><see langword="true"/> if the device was added.</returns>
        private bool TryAddMcubootSmpDevice(
            NanoDevice<NanoSerialDevice> device,
            CancellationToken cancellationToken)
        {
            if (!EnableMcubootSmpProbe
                || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            string deviceId = device.DeviceId;

            // free the port: the SMP client opens it on its own
            device.Disconnect();

            OnLogMessageAvailable(NanoDevicesEventSource.Log.CheckingValidDevice($" {deviceId} *** MCUboot SMP ***"));

            McubootSmpInfo smpInfo = McubootSmpProbe.Probe(deviceId, cancellationToken);

            if (smpInfo == null)
            {
                return false;
            }

            device.IsMcubootSmp = true;
            device.McubootSmpInfo = smpInfo;
            device.TargetName = smpInfo.DeviceInfo?.TargetName ?? "MCUboot";
            device.Platform = "MCUboot SMP";
            device.SerialNumber = GetSerialNumber(deviceId);
            device.ConnectionId = deviceId;
            ((PortSerial)device.ConnectionPort).BaudRate = McubootSmpProbe.BaudRate;

            // never connected: it's there for the calls that go through it, like the reboot
            device.CreateDebugEngine();

            if (NanoFrameworkDeviceAdd(device, cancellationToken))
            {
                OnLogMessageAvailable(NanoDevicesEventSource.Log.ValidDevice($"{device.Description}"));

                return true;
            }

            return false;
        }

        /// <summary>
        /// Adds a device to the collection (if new).
        /// </summary>
        /// <param name="newNanoFrameworkDevice">The new <see cref="NanoSerialDevice"/></param>
        /// <param name="cancellationToken">Cancelled if the validation of the device has been aborted (e.g. its port has departed).</param>
        /// <returns><see langword="false"/> if the device was discarded because this manager has been disposed
        /// or the validation has been aborted.</returns>
        private bool NanoFrameworkDeviceAdd(
            NanoDevice<NanoSerialDevice> newNanoFrameworkDevice,
            CancellationToken cancellationToken)
        {
            using (NanoFrameworkDevices.Lock())
            {
                // checked inside the lock: Dispose() and RemoveDeviceFromList() remove the devices under this same lock,
                // so a validation that completes after that can't bring a device back into the list
                if (!_disposed
                    && !cancellationToken.IsCancellationRequested)
                {
                    if (newNanoFrameworkDevice != null && NanoFrameworkDevices.OfType<NanoDevice<NanoSerialDevice>>().Count(i => i.DeviceId == newNanoFrameworkDevice.DeviceId) == 0)
                    {
                        //add device to the collection
                        NanoFrameworkDevices.Add(newNanoFrameworkDevice);
                    }

                    return true;
                }
            }

            // manager disposed or port departed while the device was being validated: release it
            OnLogMessageAvailable(NanoDevicesEventSource.Log.QuitDevice(newNanoFrameworkDevice.DeviceId));
            RemoveNanoFrameworkDevices(newNanoFrameworkDevice);

            return false;
        }

        public override void DisposeDevice(string instanceId)
        {
            NanoDevice<NanoSerialDevice> deviceToDispose;
            using (NanoFrameworkDevices.Lock())
            {
                // NanoFrameworkDevices is global and can hold devices of other transports
                deviceToDispose = NanoFrameworkDevices.OfType<NanoDevice<NanoSerialDevice>>().FirstOrDefault(nanoDevice => nanoDevice.DeviceId == instanceId);
            }

            if (deviceToDispose != null)
            {
                Task.Run(() =>
                {
                    deviceToDispose.Dispose();
                });
            }
        }

        private void RemoveDeviceFromList(string deviceId)
        {
            OnLogMessageAvailable(NanoDevicesEventSource.Log.DeviceDeparture(deviceId));

            // abort the validation of a device on this port, if one is in progress.
            // Cancelled before looking for the device in the list: a validation that completes after this
            // won't add the device (see NanoFrameworkDeviceAdd), one that completed before has added it and it's removed below
            if (_portValidations.TryGetValue(deviceId, out var portValidation))
            {
                try
                {
                    portValidation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // that validation has just completed
                }
            }

            List<NanoDevice<NanoSerialDevice>> devices;
            using (NanoFrameworkDevices.Lock())
            {
                // get devices
                devices = NanoFrameworkDevices.OfType<NanoDevice<NanoSerialDevice>>()
                    .Where(i => i.DeviceId == deviceId).ToList();
            }

            // remove them from collection
            devices.ForEach(RemoveNanoFrameworkDevices);
        }

        private void RemoveNanoFrameworkDevices(NanoDevice<NanoSerialDevice> device)
        {
            if (device is null)
            {
                return;
            }

            using (NanoFrameworkDevices.Lock())
            {
                NanoFrameworkDevices.Remove(device);
            }

            // get rid of debug engine, if that was created
            device.DebugEngine?.StopProcessing();
            device.DebugEngine?.Dispose();

            // disconnect device in order to free port
            device.Disconnect(true);
        }

        private NanoDeviceBase FindNanoFrameworkDevice(string deviceId)
        {
            if (deviceId != null)
            {
                using (NanoFrameworkDevices.Lock())
                {
                    return NanoFrameworkDevices.FirstOrDefault(d => (d as NanoDevice<NanoSerialDevice>)?.DeviceId == deviceId);
                }
            }

            return null;
        }

        /// <summary>
        /// Remove the device from the device list 
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="serialPort"></param>
        private void OnDeviceRemoved(object sender, string serialPort)
        {
            RemoveDeviceFromList(serialPort);
        }

        // TODO
        /// <summary>
        /// This function will add the device to the listOfDevices
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="serialPort"></param>
        private void OnDeviceAdded(object sender, string serialPort)
        {
            // check against exclusion list
            bool exclude;
            lock (PortExclusionList)
            {
                exclude = PortExclusionList.Contains(serialPort);
            }
            if (exclude)
            {
                OnLogMessageAvailable(NanoDevicesEventSource.Log.DroppingDeviceToExclude(serialPort));
                return;
            }

            OnLogMessageAvailable(NanoDevicesEventSource.Log.DeviceArrival(serialPort));

            if (_disposed)
            {
                // late notification
                return;
            }

            // taken now: the watcher waits for this handler before a restart can replace it
            var validationCancellation = _validationCancellation.Token;

            // also cancelled if the port departs while the device is being validated (see RemoveDeviceFromList),
            // so that the device isn't added after its departure has been processed
            using var portValidation = CancellationTokenSource.CreateLinkedTokenSource(validationCancellation);
            _portValidations[serialPort] = portValidation;

            try
            {
                RetryHelper.Execute(
                    cancellationToken => AddDeviceToListAsync(serialPort, cancellationToken),
                    retryCount: 10,
                    delayProvider: retry => TimeSpan.FromMilliseconds((retry * retry) * 25),
                    shouldRetryOnException: ex => ex is InvalidOperationException,
                    shouldRetryOnResult: null,
                    onRetry: LogRetry,
                    portValidation.Token);
            }
            catch (OperationCanceledException)
            {
                // the device watcher is being stopped or the port has departed
                OnLogMessageAvailable(NanoDevicesEventSource.Log.QuitDevice(serialPort));
            }
            finally
            {
                // only if it's still this validation's
                ((ICollection<KeyValuePair<string, CancellationTokenSource>>)_portValidations).Remove(
                    new KeyValuePair<string, CancellationTokenSource>(serialPort, portValidation));
            }
        }

        private void LogRetry(Exception exception, TimeSpan delay, int retryCount)
        {
            string logMsg = $"Error in AddDeviceToListAsync: {exception.Message} retryCount: {retryCount}, delay msec: {delay.TotalMilliseconds}";

            Debug.WriteLine(logMsg);
            OnLogMessageAvailable(NanoDevicesEventSource.Log.CriticalError(logMsg));
        }

        #endregion

        #region Handlers and events for Device Enumeration Complete 

        private void ProcessDeviceEnumerationComplete(object sender)
        {
            int count;
            using (NanoFrameworkDevices.Lock())
            {
                if (IsDevicesEnumerationComplete)
                {
                    // Nothing has changed
                    return;
                }
                // all watchers have completed enumeration
                IsDevicesEnumerationComplete = true;

                count = NanoFrameworkDevices.OfType<NanoDevice<NanoSerialDevice>>().Count();
            }

            OnLogMessageAvailable(NanoDevicesEventSource.Log.SerialDeviceEnumerationCompleted(count));

            // fire event that Serial enumeration is complete 
            OnDeviceEnumerationCompleted();
        }

        private bool CheckValidNanoFrameworkSerialDevice(
            NanoDevice<NanoSerialDevice> device,
            bool longDelay,
            CancellationToken cancellationToken)
        {
            bool validDevice = false;
            bool isKnownDevice = false;

            // store device ID
            string deviceId = device.DeviceId;

            try
            {
                // sanity check for invalid or null device base
                if ((SerialPort)device.DeviceBase != null)
                {
                    // check if this device is on cache
                    isKnownDevice = _devicesCache.TryGetValue(deviceId, out var cachedDevice);

                    // need to go through all the valid baud rates: 921600, 460800 and 115200.
                    foreach (int baudRate in PortSerial.ValidBaudRates)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            // validation aborted (the device watcher is being stopped)
                            break;
                        }

                        if (device.DebugEngine == null)
                        {
                            device.CreateDebugEngine();
                        }

                        if (isKnownDevice)
                        {
                            // OK to go with stored cache
                            ((SerialPort)device.DeviceBase).BaudRate = cachedDevice.BaudRate;
                        }
                        else
                        {
                            ((SerialPort)device.DeviceBase).BaudRate = baudRate;
                        }

                        // better flush the UART FIFOs
                        ((SerialPort)device.DeviceBase).DiscardInBuffer();
                        ((SerialPort)device.DeviceBase).DiscardOutBuffer();

                        OnLogMessageAvailable(NanoDevicesEventSource.Log.CheckingValidDevice($" {deviceId} @ {baudRate}"));

                        // try to "just" connect to the device meaning...
                        // ... don't request capabilities or force anything except the absolute minimum required, plus...
                        // ... it's OK to use a very short timeout as we'll be exchanging really short packets with the device
                        if (device.DebugEngine.Connect(
                            longDelay ? 2 * NanoSerialDevice.SafeDefaultTimeout : NanoSerialDevice.SafeDefaultTimeout))
                        {
                            if (isKnownDevice)
                            {
                                // skip getting properties from device
                                device.TargetName = cachedDevice.TargetName;
                                device.Platform = cachedDevice.PlatformName;

                                validDevice = true;
                                break;
                            }

                            // retry settings for getting the target details
                            const int targetInfoRetryCount = 2;
                            static TimeSpan TargetInfoRetryDelay(int retry) => TimeSpan.FromMilliseconds((retry + 1) * 200);
                            static bool IsNullReference(Exception ex) => ex is NullReferenceException;

                            if (device.DebugEngine.IsConnectedTonanoBooter)
                            {
                                // try first with new command
                                var targetInfo = RetryHelper.Execute(
                                    () => device.DebugEngine.GetMonitorTargetInfo(),
                                    targetInfoRetryCount,
                                    TargetInfoRetryDelay,
                                    shouldRetryOnException: IsNullReference,
                                    // no reply (null) is retried too, then falls back to the deprecated command below
                                    shouldRetryOnResult: r => r?.TargetName == null);

                                if (targetInfo != null)
                                {
                                    device.TargetName = targetInfo.TargetName;
                                    device.Platform = targetInfo.PlatformName;
                                }
                                else
                                {
                                    // try again with deprecated command
                                    var deviceInfo = RetryHelper.Execute(
                                        () => device.DebugEngine.GetMonitorOemInfo(),
                                        targetInfoRetryCount,
                                        TargetInfoRetryDelay,
                                        shouldRetryOnException: IsNullReference,
                                        shouldRetryOnResult: r => r == null);

                                    if (deviceInfo != null)
                                    {
                                        device.TargetName = deviceInfo.TargetName;
                                        device.Platform = deviceInfo.PlatformName;
                                    }
                                }
                            }
                            else
                            {
                                var deviceInfo = RetryHelper.Execute(
                                    () =>
                                    {
                                        if (device.DebugEngine != null)
                                        {
                                            return device.DebugEngine.GetTargetInfo();
                                        }
                                        else
                                        {
                                            return new CLRCapabilities.TargetInfoProperties();
                                        }
                                    },
                                    targetInfoRetryCount,
                                    TargetInfoRetryDelay,
                                    shouldRetryOnException: IsNullReference,
                                    shouldRetryOnResult: r => r.TargetName == null);

                                if (!string.IsNullOrEmpty(deviceInfo.TargetName))
                                {
                                    device.TargetName = deviceInfo.TargetName;
                                    device.Platform = deviceInfo.Platform;
                                }
                            }

                            if (string.IsNullOrEmpty(device.TargetName)
                                || string.IsNullOrEmpty(device.Platform))
                            {
                                OnLogMessageAvailable(NanoDevicesEventSource.Log.CriticalError($"ERROR: {device.DeviceId} failed to get target information"));

                                validDevice = false;
                                break;
                            }
                            else
                            {
                                validDevice = true;
                                break;
                            }
                        }
                    }
                }

                if (validDevice)
                {
                    // there should be a valid nanoFramework device at the other end

                    device.SerialNumber = GetSerialNumber(deviceId);

                    // store valid baud rate from device detection
                    ((PortSerial)device.ConnectionPort).BaudRate = ((SerialPort)device.DeviceBase).BaudRate;

                    // store connection ID
                    device.ConnectionId = deviceId;

                    // store device in cache
                    var cachedDevice = new CachedDeviceInfo(
                        device.TargetName,
                        device.Platform,
                        ((SerialPort)device.DeviceBase).BaudRate);

                    _devicesCache.TryAdd(
                        deviceId,
                        cachedDevice);

                    // disconnect device
                    device.DebugEngine.Stop(true);
                }
                else
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        // not a valid device: remove from cache (unless the validation was just aborted)
                        _devicesCache.TryRemove(deviceId, out var dummy);
                    }

                    device.DebugEngine?.Stop();
                    device.DebugEngine?.Dispose();
                    device.DebugEngine = null;

                    if (device.DeviceBase != null)
                    {
                        ((SerialPort)device.DeviceBase).Close();
                        ((SerialPort)device.DeviceBase).Dispose();

                        device.DeviceBase = null;
                    }
                }
            }
            catch (Exception /* ex */)   // we could eat simple programming errors here - like a bad cast or other problem when changing code
            {
                // "catch all" required because the device open & check calls might fail for a number of reasons
                // if there is a deviceID, remove it from cache, just in case
                if (deviceId != null)
                {
                    _devicesCache.TryRemove(deviceId, out var dummy);
                }

                try
                {
                    device.DebugEngine?.Stop();
                    device.DebugEngine?.Dispose();
                    device.DebugEngine = null;

                    if (device.DeviceBase != null)
                    {
                        ((SerialPort)device.DeviceBase).Close();
                        ((SerialPort)device.DeviceBase).Dispose();

                        device.DeviceBase = null;
                    }
                }
                catch
                {
                    // catch all trying to get rid of the device
                }
            }

            return validDevice;
        }

        protected virtual void OnDeviceEnumerationCompleted()
        {
            DeviceEnumerationCompleted?.Invoke(this, new EventArgs());
        }

        /// <summary>
        /// Event that is raised when enumeration of all watched devices is complete.
        /// </summary>
        public override event EventHandler DeviceEnumerationCompleted;
        public override event EventHandler<StringEventArgs> LogMessageAvailable;

        #endregion

        public static string GetSerialNumber(string value)
        {
            int startIndex = value.IndexOf("USB");

            int endIndex = value.LastIndexOf("#");

            // sanity check
            if (startIndex < 0 || endIndex < 0)
            {
                return null;
            }

            // get device ID portion
            var deviceIDCollection = value.Substring(startIndex, endIndex - startIndex).Split('#');

            return deviceIDCollection?.GetValue(2) as string;
        }

        internal void OnLogMessageAvailable(string message)
        {
            LogMessageAvailable?.Invoke(this, new StringEventArgs(message));
        }
    }
}
