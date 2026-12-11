// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using nanoFramework.Tools.Debugger.Extensions;
using nanoFramework.Tools.Debugger.WireProtocol;

namespace nanoFramework.Tools.Debugger
{
    public delegate void NoiseEventHandler(byte[] buffer, int offset, int count);
    public delegate void MessageEventHandler(IncomingMessage message, string text);
    public delegate void CommandEventHandler(IncomingMessage message, bool reply);

    public partial class Engine : IDisposable, IControllerHostLocal
    {
        private const int TIMEOUT_DEFAULT = 5000;

        /// <summary>
        /// This constant is to be used to pause between requests, when doing batched requests to a target.
        /// </summary>
        private const int _InterRequestSleep = 2;

        // After a pause the CLR can still be completing the current instruction or native call:
        // wait this long before erasing or writing the flash it executes from.
        internal const int ExecutionStopSettleTime = 500;

        /// <summary>
        /// This constant is to be used in progress report when performing delete operation.
        /// </summary>
        public const int StorageDeleteOperationProgressStep = 10;

        internal IPort _portDefinition;
        internal Controller _controlller { get; set; }

        DateTime m_lastNoise = DateTime.Now;

        public event EventHandler<StringEventArgs> SpuriousCharactersReceived;

        event NoiseEventHandler _eventNoise;
        event MessageEventHandler _eventMessage;
        event CommandEventHandler _eventCommand;
        event EventHandler _eventProcessExit;

        /// <summary>
        /// Notification thread is essentially the Tx thread. Other threads pump outgoing data into it, which after potential
        /// processing is sent out to destination synchronously.
        /// </summary>
        //Thread m_notificationThread;
        AutoResetEvent m_notifyEvent;
        //ArrayList m_notifyQueue;
        FifoBuffer m_notifyNoise;

        readonly CancellationTokenSource _noiseHandlingCancellation = new CancellationTokenSource();

        AutoResetEvent _rpcEvent;
        //ArrayList m_rpcQueue;
        ArrayList _rpcEndPoints;

        static ManualResetEvent _pingEvent;
        TypeSysLookup m_typeSysLookup;
        EngineState _state;

        private Thread _backgroundProcessor;

        protected readonly WireProtocolRequestsStore _requestsStore = new WireProtocolRequestsStore();
        protected readonly Timer _pendingRequestsTimer;

        internal INanoDevice Device;

        internal Engine(NanoDeviceBase device)
        {
            lock (_syncReqLockForPort)
            {
                if (!_syncReqLockForPort.TryGetValue(device.ConnectionPort.InstanceId, out _syncReqLock))
                {
                    _syncReqLockForPort[device.ConnectionPort.InstanceId] = _syncReqLock = new SemaphoreSlim(1, 1);
                }
            }

            InitializeLocal(device);

            // default to false
            IsCRC32EnabledForWireProtocol = false;
        }

        private void Initialize()
        {
            m_notifyEvent = new AutoResetEvent(false);
            _rpcEvent = new AutoResetEvent(false);
            _pingEvent = new ManualResetEvent(false);

            //m_rpcQueue = ArrayList.Synchronized(new ArrayList());
            //m_rpcEndPoints = ArrayList.Synchronized(new ArrayList());
            //m_notifyQueue = ArrayList.Synchronized(new ArrayList());

            m_notifyNoise = new FifoBuffer();
            m_typeSysLookup = new TypeSysLookup();
            _state = new EngineState(this);

            //default capabilities, used until clr can be queried.
            Capabilities = new CLRCapabilities();

            // clear maps
            FlashSectorMap = new List<Commands.Monitor_FlashSectorMap.FlashSectorData>();
            MemoryMap = new List<Commands.Monitor_MemoryMap.Range>();
        }

        private void InitializeLocal(NanoDeviceBase device)
        {
            _portDefinition = device.ConnectionPort;
            _controlller = new Controller(this);

            Device = (INanoDevice)device;

            Initialize();
        }

        public CLRCapabilities Capabilities { get; internal set; }
        public TargetInfo TargetInfo { get; private set; }

        public List<Commands.Monitor_FlashSectorMap.FlashSectorData> FlashSectorMap { get; private set; }

        public List<Commands.Monitor_MemoryMap.Range> MemoryMap { get; private set; }

        /// <summary>
        /// Default timeout value for operations (in milliseconds).
        /// </summary>
        public int DefaultTimeout { get; set; } = TIMEOUT_DEFAULT;

        public BinaryFormatter CreateBinaryFormatter()
        {
            return new BinaryFormatter(Capabilities);
        }

        /// <summary>
        /// This indicates if the device requires that the configuration block to be erased before updating it.
        /// </summary>
        public bool ConfigBlockRequiresErase { get; private set; }

        /// <summary>
        /// This indicates if the device has a proprietary bootloader.
        /// </summary>
        public bool HasProprietaryBooter { get; private set; }

        /// <summary>
        /// This indicates if the target device has nanoBooter.
        /// </summary>
        public bool HasNanoBooter { get; private set; }

        /// <summary>
        /// This indicates if the target device uses MCUboot as its bootloader.
        /// </summary>
        public bool HasMCUboot { get; private set; }

        /// <summary>
        /// The size, in bytes, of the MCUboot image header reserved at the start of each image
        /// slot on this device. Only meaningful when <see cref="HasMCUboot"/> is <see langword="true"/>.
        /// </summary>
        public uint McubootHeaderSize { get; private set; }

        // set while a reboot over network is in progress: the loss of the connection is expected
        private volatile bool _networkRebootInProgress;

        /// <summary>
        /// Maximum time, in milliseconds, to wait for a network device to come back after a reboot.
        /// </summary>
        public const int NetworkRebootTimeout = 60000;

        public bool IsConnected { get; internal set; }

        private ConnectionSource _connectionSource = ConnectionSource.Unknown;

#pragma warning disable S2292 // Need to keep this here to allow transition period before remove it for good.
        public ConnectionSource ConnectionSource { get => _connectionSource; set => _connectionSource = value; }
#pragma warning restore S2292 // Trivial properties should be auto-implemented

        public bool IsConnectedTonanoCLR => IsConnected && _connectionSource == ConnectionSource.nanoCLR;

        public bool IsConnectedTonanoBooter => IsConnected && _connectionSource == ConnectionSource.nanoBooter;

        public bool IsTargetBigEndian { get; internal set; }

        /// <summary>
        /// This flag is true when connected nanoDevice implements CRC32 in Wire Protocol packets and headers
        /// </summary>
        public bool IsCRC32EnabledForWireProtocol { get; internal set; }

        /// <summary>
        /// Wire Protocol packet size. Default is 1024.
        /// </summary>
        public uint WireProtocolPacketSize { get; internal set; } = 1024;

        public bool StopDebuggerOnConnect { get; set; }

        /// <summary>
        /// Setting for debugger output to be silent.
        /// </summary>
        public bool Silent { get; set; }

        public bool Connect()
        {
            return Connect(
                TIMEOUT_DEFAULT,
                false,
                false);
        }

        public bool Connect(
            bool force,
            bool requestCapabilities = false)
        {
            return Connect(
                TIMEOUT_DEFAULT,
                force,
                requestCapabilities);
        }

        public bool Connect(
            int millisecondsTimeout,
            bool force = false,
            bool requestCapabilities = false)
        {
            var timeout = millisecondsTimeout != TIMEOUT_DEFAULT ? millisecondsTimeout : DefaultTimeout;

            bool capabilitesRetrieved = false;

            if (force || !IsConnected)
            {
                // connect to device 
                if (Device.Connect() == ConnectPortResult.Connected)
                {
                    if (!IsRunning)
                    {
                        if (_state.GetValue() == EngineState.Value.NotStarted)
                        {
                            // background processor was never started
                            _state.SetValue(EngineState.Value.Starting, true);

                            // start task to process background messages
                            StartBackgroundProcessor();

                            _state.SetValue(EngineState.Value.Started, false);
                        }
                        else
                        {
                            // background processor is not running, start it
                            ResumeProcessing();
                        }
                    }

                    Commands.Monitor_Ping cmd = new Commands.Monitor_Ping
                    {
                        Source = Commands.Monitor_Ping.c_Ping_Source_Host,
                        Flags = (StopDebuggerOnConnect ? Commands.Monitor_Ping.c_Ping_DbgFlag_Stop : 0)
                    };

                    IncomingMessage msg = PerformSyncRequest(Commands.c_Monitor_Ping, Flags.c_NoCaching, cmd, timeout);

                    if (msg == null || msg?.Payload == null)
                    {
                        goto connect_failed;
                    }

                    if (msg.Payload is Commands.Monitor_Ping.Reply reply)
                    {
                        IsTargetBigEndian = (reply.Flags & Commands.Monitor_Ping.c_Ping_DbgFlag_BigEndian).Equals(Commands.Monitor_Ping.c_Ping_DbgFlag_BigEndian);

                        IsCRC32EnabledForWireProtocol = (reply.Flags & Commands.Monitor_Ping.c_Ping_WPFlag_SupportsCRC32).Equals(Commands.Monitor_Ping.c_Ping_WPFlag_SupportsCRC32);

                        // get Wire Protocol packet size
                        switch (reply.Flags & Commands.Monitor_Ping.Monitor_Ping_c_PacketSize_Position)
                        {
                            case Commands.Monitor_Ping.Monitor_Ping_c_PacketSize_0128:
                                WireProtocolPacketSize = 128;
                                break;
                            case Commands.Monitor_Ping.Monitor_Ping_c_PacketSize_0256:
                                WireProtocolPacketSize = 256;
                                break;
                            case Commands.Monitor_Ping.Monitor_Ping_c_PacketSize_0512:
                                WireProtocolPacketSize = 512;
                                break;
                            case Commands.Monitor_Ping.Monitor_Ping_c_PacketSize_1024:
                                WireProtocolPacketSize = 1024;
                                break;

                            default:
                                // unsupported packet size
                                throw new NotSupportedException("Wire Protocol packet size reported by target device is not supported.");
                        }

                        // get other device capabilities
                        ConfigBlockRequiresErase = (reply.Flags & Commands.Monitor_Ping.Monitor_Ping_c_ConfigBlockRequiresErase).Equals(Commands.Monitor_Ping.Monitor_Ping_c_ConfigBlockRequiresErase);

                        HasProprietaryBooter = (reply.Flags & Commands.Monitor_Ping.Monitor_Ping_c_HasProprietaryBooter).Equals(Commands.Monitor_Ping.Monitor_Ping_c_HasProprietaryBooter);

                        HasNanoBooter = (reply.Flags & Commands.Monitor_Ping.Monitor_Ping_c_HasNanoBooter).Equals(Commands.Monitor_Ping.Monitor_Ping_c_HasNanoBooter);

                        HasMCUboot = (reply.Flags & Commands.Monitor_Ping.Monitor_Ping_c_HasMCUboot).Equals(Commands.Monitor_Ping.Monitor_Ping_c_HasMCUboot);

                        if (HasMCUboot)
                        {
                            switch (reply.Flags & Commands.Monitor_Ping.Monitor_Ping_c_HeaderSize_Position)
                            {
                                case Commands.Monitor_Ping.Monitor_Ping_c_HeaderSize_0x200:
                                    McubootHeaderSize = 0x200;
                                    break;
                                case Commands.Monitor_Ping.Monitor_Ping_c_HeaderSize_0x400:
                                    McubootHeaderSize = 0x400;
                                    break;
                                case Commands.Monitor_Ping.Monitor_Ping_c_HeaderSize_0x800:
                                    McubootHeaderSize = 0x800;
                                    break;
                                case Commands.Monitor_Ping.Monitor_Ping_c_HeaderSize_0x1000:
                                    McubootHeaderSize = 0x1000;
                                    break;

                                default:
                                    // unrecognized/unreported header size: can't safely compose MCUboot images
                                    goto connect_failed;
                            }
                        }


                        // update flag
                        IsConnected = true;

                        // update field
                        switch (reply.Source)
                        {
                            case Commands.Monitor_Ping.c_Ping_Source_NanoCLR:
                                _connectionSource = ConnectionSource.nanoCLR;
                                break;

                            case Commands.Monitor_Ping.c_Ping_Source_NanoBooter:
                                _connectionSource = ConnectionSource.nanoBooter;
                                break;

                            default:
                                _connectionSource = ConnectionSource.Unknown;
                                break;
                        }

                        // always sent over network, the device accepts any token when it has none configured
                        // throws if the token is rejected
                        if ((Device as NanoDeviceBase)?.Transport == TransportType.TcpIp
                            && !Authenticate(timeout))
                        {
                            goto connect_failed;
                        }

                        if (Silent)
                        {
                            SetExecutionMode(Commands.DebuggingExecutionChangeConditions.State.DebuggerQuiet, 0);
                        }
                    }
                }
                else
                {
                    // need to reset connection source
                    _connectionSource = ConnectionSource.Unknown;

                    goto connect_failed;
                }
            }

            // retry on any error or on a missing reply
            T RetryOnFailure<T>(Func<T> request) where T : class => RetryHelper.Execute(
                request,
                retryCount: 2,
                delayProvider: retry => TimeSpan.FromMilliseconds((retry + 1) * 250),
                shouldRetryOnException: _ => true,
                shouldRetryOnResult: r => r == null);

            if (IsConnectedTonanoCLR &&
                requestCapabilities)
            {
                CancellationTokenSource cancellationTSource = new CancellationTokenSource();
                CLRCapabilities tempCapabilities = new();

                // fill flash sector map
                if (FlashSectorMap.Count == 0)
                {
                    FlashSectorMap = RetryOnFailure(GetFlashSectorMap);
                }

                if (FlashSectorMap.Count != 0)
                {
                    if (MemoryMap.Count == 0)
                    {
                        MemoryMap = RetryOnFailure(GetMemoryMap);
                    }

                    if (MemoryMap.Count != 0)
                    {
                        // get target info
                        if (TargetInfo == null)
                        {
                            TargetInfo = RetryOnFailure(GetMonitorTargetInfo);
                        }

                        if (TargetInfo != null)
                        {
                            if (Capabilities.IsUnknown)
                            {
                                tempCapabilities = DiscoverCLRCapabilities(cancellationTSource.Token);

                                if (tempCapabilities != null
                                    && !tempCapabilities.IsUnknown)
                                {
                                    Capabilities = tempCapabilities;
                                    _controlller.Capabilities = Capabilities;
                                }
                            }

                            if (!Capabilities.IsUnknown)
                            {
                                // we have everything that we need
                                capabilitesRetrieved = true;
                            }

                        }
                    }
                }

                if (requestCapabilities
                    && !capabilitesRetrieved)
                {
                    goto connect_failed;
                }
            }

            if (IsConnectedTonanoBooter &&
                requestCapabilities)
            {
                // fill flash sector map
                if (FlashSectorMap.Count == 0)
                {
                    FlashSectorMap = RetryOnFailure(GetFlashSectorMap);
                }

                if (FlashSectorMap.Count > 0)
                {
                    // flash map available
                    // get target info
                    if (TargetInfo == null)
                    {
                        TargetInfo = RetryOnFailure(GetMonitorTargetInfo);
                    }

                    if (TargetInfo != null)
                    {
                        // we have everything that we need
                        capabilitesRetrieved = true;
                    }
                }
            }

            if (requestCapabilities &&
                !capabilitesRetrieved)
            {
                goto connect_failed;
            }

            return IsConnected;

        connect_failed:

            // update flag
            IsConnected = false;

            // done here
            return false;
        }

        /// <summary>
        /// Authenticates the session with the token provided by <see cref="NanoDeviceBase.TokenProvider"/>.
        /// </summary>
        /// <returns><see langword="true"/> if the device accepted the token, <see langword="false"/> if there was no reply.</returns>
        /// <exception cref="DeviceAuthenticationFailedException">The device rejected the token.</exception>
        private bool Authenticate(int timeout)
        {
            var deviceId = _portDefinition.InstanceId;

            var device = Device as NanoDeviceBase;
            var token = device?.TokenProvider?.Invoke(deviceId) ?? string.Empty;

            if (device?.RejectedToken is not null
                && device.RejectedToken == token)
            {
                // the device already rejected this one, and drops the connection after a few failures: don't send it again
                IsConnected = false;

                throw new DeviceAuthenticationFailedException(deviceId);
            }

            IncomingMessage msg = PerformSyncRequest(
                Commands.c_Monitor_Authenticate,
                Flags.c_NoCaching,
                new Commands.Monitor_Authenticate(token),
                timeout);

            if (msg is null)
            {
                return false;
            }

            if (msg.Payload is Commands.Monitor_Authenticate.Reply reply
                && reply.Result == 0)
            {
                if (device is not null)
                {
                    device.RejectedToken = null;
                    device.AuthenticationState = DeviceAuthenticationState.Authenticated;
                }

                return true;
            }

            if (device is not null)
            {
                device.RejectedToken = token;
                device.AuthenticationState = token.Length == 0
                    ? DeviceAuthenticationState.TokenMissing
                    : DeviceAuthenticationState.TokenRejected;
            }

            // result 1: wrong token. Result 2: wrong token and the device is dropping the connection (expected, nothing
            // else to do as the engine is marked as disconnected here). A NACK means the command was gated.
            IsConnected = false;

            throw new DeviceAuthenticationFailedException(deviceId);
        }

        public bool UpdateDebugFlags()
        {
            if (IsConnected)
            {
                Commands.Monitor_Ping cmd = new Commands.Monitor_Ping
                {
                    Source = Commands.Monitor_Ping.c_Ping_Source_Host,
                    Flags = StopDebuggerOnConnect ? Commands.Monitor_Ping.c_Ping_DbgFlag_Stop : 0
                };

                IncomingMessage msg = PerformSyncRequest(Commands.c_Monitor_Ping, Flags.c_NoCaching, cmd);

                if (msg == null || msg?.Payload == null)
                {
                    // update flag
                    IsConnected = false;

                    // done here
                    return false;
                }

                Thread.Sleep(10);

                // get state flags to set
                Commands.DebuggingExecutionChangeConditions.State stateFlagsToSet = Commands.DebuggingExecutionChangeConditions.State.SourceLevelDebugging;

                if (NoStackTraceInExceptions)
                {
                    stateFlagsToSet |= Commands.DebuggingExecutionChangeConditions.State.NoStackTraceInExceptions;
                }

                if (Silent)
                {
                    stateFlagsToSet |= Commands.DebuggingExecutionChangeConditions.State.DebuggerQuiet;
                }

                return SetExecutionMode(stateFlagsToSet, 0);
            }

            // device isn't connected
            return false;
        }

        public void IncomingMessagesListener()
        {
            Debug.WriteLine(">>>> START IncomingMessagesListener <<<<");

            var reassembler = new MessageReassembler(_controlller);

            // a listener that was replaced (the engine stopped and connected again) must leave the new connection alone
            while (_state.IsRunning & ReferenceEquals(_backgroundProcessor, Thread.CurrentThread))
            {
                try
                {
                    reassembler.Process();
                }
                catch (DeviceNotConnectedException) when (!ReferenceEquals(_backgroundProcessor, Thread.CurrentThread))
                {
                    // the connection this listener was reading is gone and a newer listener owns the engine now
                    break;
                }
                catch (DeviceNotConnectedException)
                {
                    // when rebooting over network the connection is expected to drop and the device is reconnected afterwards: don't dispose it
                    // the same goes for a device that dropped the connection because of the authentication: it stays listed, waiting for the token
                    Stop(!_networkRebootInProgress
                         && !(Device is NanoDeviceBase { AuthenticationState: not DeviceAuthenticationState.Authenticated }));
                    break;
                }
                catch (ThreadAbortException)
                {
                    break;
                }
#if DEBUG
                catch (Exception ex)
                {
                    Debug.WriteLine($"IncomingMessagesListener >>>>>>> {ex.Message}");
#else
                catch (Exception)
                {
#endif
                    if (ReferenceEquals(_backgroundProcessor, Thread.CurrentThread))
                    {
                        Stop();
                    }

                    break;
                }
            }

            Debug.WriteLine("<<<< EXIT IncomingMessagesListener >>>>");
        }

        public DateTime LastActivity
        {
            get
            {
                return _controlller.LastActivity;
            }
        }

        public bool ThrowOnCommunicationFailure { get; set; } = false;

        #region Events 

        public event NoiseEventHandler OnNoise
        {
            add
            {
                _eventNoise += value;
            }

            remove
            {
                _eventNoise -= value;
            }
        }

        public event MessageEventHandler OnMessage
        {
            add
            {
                _eventMessage += value;
            }

            remove
            {
                _eventMessage -= value;
            }
        }

        public event CommandEventHandler OnCommand
        {
            add
            {
                _eventCommand += value;
            }

            remove
            {
                _eventCommand -= value;
            }
        }

        public event EventHandler OnProcessExit
        {
            add
            {
                _eventProcessExit += value;
            }

            remove
            {
                _eventProcessExit -= value;
            }
        }

        #endregion

        #region IDisposable Support

        private bool disposedValue = false; // To detect redundant calls

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                try
                {
                    Stop();

                    if (_state.SetValue(EngineState.Value.Disposing))
                    {
                        IDisposable disposable = _controlller as IDisposable;

                        if (disposable != null)
                        {
                            disposable.Dispose();
                        }

                        _state.SetValue(EngineState.Value.Disposed);
                    }
                }
                catch
                {
                    // intended use to let dispose happen even if exceptions occur
                }

                disposedValue = true;
            }
        }

        ~Engine()
        {
            Dispose(false);
        }

        public void Dispose()
        {
            Dispose(true);
        }

        #endregion

        /// <summary>
        /// Global lock object for synchronizing message request. This ensures there is only one
        /// outstanding request per device at any point of time. 
        /// </summary>
        private readonly static Dictionary<string, SemaphoreSlim> _syncReqLockForPort = [];
        private readonly SemaphoreSlim _syncReqLock;

        /// <summary>
        /// A device that is not authenticated only answers the ping and the authentication.
        /// </summary>
        /// <exception cref="DeviceAuthenticationFailedException">The device isn't authenticated.</exception>
        private void ThrowIfNotAuthenticated(uint command)
        {
            if (command != Commands.c_Monitor_Ping
                && command != Commands.c_Monitor_Authenticate
                && Device is NanoDeviceBase device
                && device.AuthenticationState != DeviceAuthenticationState.Authenticated)
            {
                throw new DeviceAuthenticationFailedException(_portDefinition.InstanceId);
            }
        }

        private IncomingMessage PerformSyncRequest(
            uint command,
            uint flags,
            object payload,
            int millisecondsTimeout = TIMEOUT_DEFAULT)
        {
            ThrowIfNotAuthenticated(command);

            OutgoingMessage message = new(
                _controlller.GetNextSequenceId(),
                CreateConverter(),
                command,
                flags,
                payload);

            return PerformSyncRequest(
                message,
                millisecondsTimeout);
        }

        private IncomingMessage PerformSyncRequest(
            OutgoingMessage message,
            int millisecondsTimeout = TIMEOUT_DEFAULT)
        {
            ThrowIfNotAuthenticated(message.Header.Cmd);

            try
            {
                _syncReqLock.Wait();

                int timeout = millisecondsTimeout != TIMEOUT_DEFAULT ? millisecondsTimeout : DefaultTimeout;

                // pausing here to artificially allow some slack in the channel
                Thread.Sleep(5);

                Task<IncomingMessage> request = PerformRequestAsync(message, timeout);

                try
                {
                    if (request != null)
                    {
                        if (!Task.WaitAll(new Task[] { request }, timeout))
                        {
                            // *** wait timed out ***

                            // remove request from store
                            _ = _requestsStore.Remove(request.AsyncState as WireProtocolRequest);

                            // return null
                            return null;
                        }
                    }
                    else
                    {
                        return null;
                    }
                }
                catch
                {
                    // catch everything, doesn't matter
                    return null;
                }

                return request.Result;
            }
            finally
            {
                _ = _syncReqLock.Release();
            }
        }

        internal Task<IncomingMessage> PerformRequestAsync(OutgoingMessage message, int millisecondsTimeout = TIMEOUT_DEFAULT)
        {
            ThrowIfNotAuthenticated(message.Header.Cmd);

            var timeout = millisecondsTimeout != TIMEOUT_DEFAULT ? millisecondsTimeout : DefaultTimeout;

            WireProtocolRequest request = new WireProtocolRequest(message, timeout);

            // only add this to store if a reply is expected/required
            if (request.NeedsReply)
            {
                _requestsStore.Add(request);
            }

            try
            {
                if (!request.PerformRequest(_controlller))
                {
                    // report failure
                    request.RequestAborted();

                    // send failed...
                    request.TaskCompletionSource.SetException(new InvalidOperationException());
                }
            }
            catch (Exception ex)
            {
                // perform request failed, remove it from store
                _requestsStore.Remove(request.OutgoingMessage.Header);

                // report failure
                request.RequestAborted();

                request.TaskCompletionSource.SetException(ex);

                return Task.FromResult<IncomingMessage>(null);
            }

            return request.TaskCompletionSource.Task;
        }

        private List<IncomingMessage> PerformRequestBatch(List<OutgoingMessage> messages)
        {
            List<IncomingMessage> replies = new List<IncomingMessage>();

            foreach (OutgoingMessage message in messages)
            {
                replies.Add(PerformSyncRequest(message));
            }

            return replies;
        }

        public ConnectionSource GetConnectionSource()
        {

            if (!IsConnected)
            {
                if (Connect(TIMEOUT_DEFAULT, true))
                {
                    return ConnectionSource;
                }
                else
                {
                    return ConnectionSource.Unknown;
                }
            }

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_Ping, Flags.c_NoCaching, new byte[0]);

            if (reply != null)
            {
                var connectionSource = reply.Payload as Commands.Monitor_Ping.Reply;

                // update field
                _connectionSource = connectionSource.Source switch
                {
                    Commands.Monitor_Ping.c_Ping_Source_NanoCLR => ConnectionSource.nanoCLR,
                    Commands.Monitor_Ping.c_Ping_Source_NanoBooter => ConnectionSource.nanoBooter,
                    _ => ConnectionSource.Unknown,
                };

                return _connectionSource;
            }

            return ConnectionSource.Unknown;
        }

        internal Converter CreateConverter()
        {
            return new Converter(Capabilities);
        }

        public int SendBuffer(byte[] buffer)
        {
            return _portDefinition.SendBuffer(buffer);
        }

        internal WireProtocolRequest FindRequest(Packet packet)
        {
            return _requestsStore.GetByReplyHeader(packet);
        }

        public bool ProcessMessage(IncomingMessage message, bool isReply)
        {
            message.Payload = Commands.ResolveCommandToPayload(message.Header.Cmd, isReply, _controlller.Capabilities);


            if (isReply)
            {
                // we are processing a message flagged as a reply
                // OR we this is a reply to an explicit request

                WireProtocolRequest reply = _requestsStore.GetByReplyHeader(message.Header);

                if (reply != null)
                {
                    // this a reply to a request: remove it from store
                    _requestsStore.Remove(reply.OutgoingMessage.Header);

                    // resolve the response
                    reply.TaskCompletionSource.TrySetResult(message);

                    return true;
                }
            }
            else
            {
                Packet bp = message.Header;

                switch (bp.Cmd)
                {
                    case Commands.c_Monitor_Ping:
                    {
                        // signal that a monitor ping was received
                        _pingEvent.Set();

                        Commands.Monitor_Ping.Reply cmdReply = new Commands.Monitor_Ping.Reply
                        {
                            Source = Commands.Monitor_Ping.c_Ping_Source_Host,
                            Flags = (StopDebuggerOnConnect ? Commands.Monitor_Ping.c_Ping_DbgFlag_Stop : 0)
                        };

                        PerformRequestAsync(
                            new OutgoingMessage(
                                _controlller.GetNextSequenceId(),
                                message,
                                _controlller.CreateConverter(),
                                Flags.c_NonCritical,
                                cmdReply)
                            );

                        return true;
                    }

                    case Commands.c_Monitor_Message:
                    {
                        Commands.Monitor_Message payload = message.Payload as Commands.Monitor_Message;

                        Debug.Assert(payload != null);

                        if (payload != null)
                        {
                            Task.Factory.StartNew(() => _eventMessage?.Invoke(message, payload.ToString()));
                        }

                        return true;
                    }

                    case Commands.c_Debugging_Messaging_Query:
                        Debug.Assert(message.Payload != null);
                        Task.Factory.StartNew(() => RpcReceiveQuery(message, (Commands.Debugging_Messaging_Query)message.Payload));
                        break;

                    case Commands.c_Debugging_Messaging_Reply:
                        Debug.Assert(message.Payload != null);
                        Task.Factory.StartNew(() => RpcReceiveReplyAsync(message, (Commands.Debugging_Messaging_Reply)message.Payload));
                        break;

                    case Commands.c_Debugging_Messaging_Send:
                        Debug.Assert(message.Payload != null);
                        Task.Factory.StartNew(() => RpcReceiveSendAsync(message, (Commands.Debugging_Messaging_Send)message.Payload));
                        break;
                }
            }

            if (_eventCommand != null)
            {
                Task.Factory.StartNew(() => _eventCommand.Invoke(message, isReply));

                return true;
            }

            return false;
        }

        public void ReplyBadPacket(uint flags)
        {
            PerformRequestAsync(
                new OutgoingMessage(
                    _controlller.GetNextSequenceId(),
                    _controlller.CreateConverter(),
                    Commands.c_Monitor_Ping,
                    flags | Flags.c_NonCritical | Flags.c_NACK,
                    null)
                );
        }

        public void SpuriousCharacters(byte[] buf, int offset, int count)
        {
            m_lastNoise = DateTime.Now;

            m_notifyNoise.Write(buf, offset, count);
        }

        public void ProcessExited()
        {
            Stop();

            _eventProcessExit?.Invoke(this, EventArgs.Empty);
        }

        public byte[] ReadBuffer(int bytesToRead)
        {
            return _portDefinition.ReadBuffer(bytesToRead);
        }

        public int AvailableBytes => _portDefinition.AvailableBytes;

        private OutgoingMessage CreateMessage(uint cmd, uint flags, object payload)
        {
            return new OutgoingMessage(_controlller.GetNextSequenceId(), CreateConverter(), cmd, flags, payload);
        }

        public void StopProcessing()
        {
            _state.SetValue(EngineState.Value.Stopping, false);

            var processor = _backgroundProcessor;

            if (processor != null)
            {
                if (ReferenceEquals(processor, Thread.CurrentThread))
                {
                    // the listener is stopping itself: there's nothing to wait for
                    _backgroundProcessor = null;

                    return;
                }

                try
                {
                    processor.Join(TimeSpan.FromSeconds(1));
                }
                catch
                {
                    // there are random issues with the cancellation tokens
                }
                finally
                {
                    Thread.Sleep(500);

                    // only if nobody started another one in the meantime
                    Interlocked.CompareExchange(ref _backgroundProcessor, null, processor);
                }
            }
        }

        public void ResumeProcessing()
        {
            _state.SetValue(EngineState.Value.Resume, false);

            if (_backgroundProcessor == null)
            {
                StartBackgroundProcessor();
            }
        }

        public void Stop(bool force = false)
        {
            if (_state.SetValue(EngineState.Value.Stopping, false))
            {
                StopProcessing();

                // need to reset flag
                _connectionSource = ConnectionSource.Unknown;

                IsConnected = false;

                Device.Disconnect(force);

                _state.SetValue(EngineState.Value.Stopped, false);
            }
        }

        public bool IsRunning => _state.IsRunning;

        /// <summary>
        ///  
        /// </summary>
        public bool NoStackTraceInExceptions { get; set; }

        #region RPC Support

        // comment from original code REVIEW: Can this be refactored out of here to a separate class dedicated to RPC?
        internal class EndPointRegistration
        {
            internal class Request
            {
                public readonly EndPointRegistration Owner;

                public Request(EndPointRegistration owner)
                {
                    Owner = owner;
                }
            }

            internal class OutboundRequest : Request
            {
                private byte[] _data;
                private readonly AutoResetEvent _wait;
                public readonly uint Sequence;
                public readonly uint Type;
                public readonly uint Id;

                public OutboundRequest(EndPointRegistration owner, uint sequence, uint type, uint id)
                    : base(owner)
                {
                    Sequence = sequence;
                    Type = type;
                    Id = id;
                    _wait = new AutoResetEvent(false);
                }

                public byte[] Reply
                {
                    get { return _data; }

                    set
                    {
                        _data = value;
                        _wait.Set();
                    }
                }
                public WaitHandle WaitHandle
                {
                    get { return _wait; }
                }
            }

            internal class InboundRequest : Request
            {
                public readonly Message m_msg;

                public InboundRequest(EndPointRegistration owner, Message msg)
                    : base(owner)
                {
                    m_msg = msg;
                }
            }

            internal EndPoint m_ep;
            internal ArrayList m_req_Outbound;

            internal EndPointRegistration(EndPoint ep)
            {
                m_ep = ep;
                m_req_Outbound = ArrayList.Synchronized(new ArrayList());
            }

            internal void Destroy()
            {
                lock (m_req_Outbound.SyncRoot)
                {
                    foreach (OutboundRequest or in m_req_Outbound)
                    {
                        or.Reply = null;
                    }
                }

                m_req_Outbound.Clear();
            }
        }

        internal void RpcRegisterEndPoint(EndPoint ep)
        {
            EndPointRegistration eep = RpcFind(ep);
            bool fSuccess = false;

            if (eep == null)
            {

                if (_controlller is IControllerRemote remote)
                {
                    fSuccess = remote.RegisterEndpoint(ep._type, ep._id);
                }
                else
                {
                    fSuccess = true;
                }

                if (fSuccess)
                {
                    lock (_rpcEndPoints.SyncRoot)
                    {
                        eep = RpcFind(ep);

                        if (eep == null)
                        {
                            _rpcEndPoints.Add(new EndPointRegistration(ep));
                        }
                        else
                        {
                            fSuccess = false;
                        }
                    }
                }
            }

            if (!fSuccess)
            {
                throw new ApplicationException("Endpoint already registered.");
            }
        }

        internal void RpcDeregisterEndPoint(EndPoint ep)
        {
            EndPointRegistration eep = RpcFind(ep);

            if (eep != null)
            {
                _rpcEndPoints.Remove(eep);

                eep.Destroy();

                if (_controlller is IControllerRemote remote)
                {
                    remote.DeregisterEndpoint(ep._type, ep._id);
                }
            }
        }

        private EndPointRegistration RpcFind(EndPoint ep)
        {
            return RpcFind(ep._type, ep._id, false);
        }

        private EndPointRegistration RpcFind(uint type, uint id, bool fOnlyServer)
        {
            lock (_rpcEndPoints.SyncRoot)
            {
                foreach (EndPointRegistration eep in _rpcEndPoints)
                {
                    EndPoint ep = eep.m_ep;

                    if (ep._type == type &&
                        ep._id == id &&
                        (!fOnlyServer ||
                        ep.IsRpcServer))
                    {
                        return eep;
                    }
                }
            }
            return null;
        }

        private void RpcReceiveQuery(IncomingMessage message, Commands.Debugging_Messaging_Query query)
        {
            Commands.Debugging_Messaging_Address addr = query.m_addr;
            EndPointRegistration eep = RpcFind(addr.m_to_Type, addr.m_to_Id, true);

            Commands.Debugging_Messaging_Query.Reply reply = new Commands.Debugging_Messaging_Query.Reply
            {
                m_found = (eep != null) ? 1u : 0u,
                m_addr = addr
            };

            PerformRequestAsync(new OutgoingMessage(_controlller.GetNextSequenceId(), message, CreateConverter(), Flags.c_NonCritical, reply));
        }

        internal bool RpcCheck(Commands.Debugging_Messaging_Address addr)
        {
            Commands.Debugging_Messaging_Query cmd = new Commands.Debugging_Messaging_Query
            {
                m_addr = addr
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Messaging_Query, 0, cmd);
            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Messaging_Query.Reply res && res.m_found != 0)
                {
                    return true;
                }
            }

            return false;
        }

        internal byte[] RpcSend(Commands.Debugging_Messaging_Address addr, int timeout, byte[] data)
        {
            EndPointRegistration.OutboundRequest or = null;
            byte[] res = null;

            try
            {
                or = RpcSend_Setup(addr, data);
                if (or != null)
                {
                    or.WaitHandle.WaitOne(timeout);

                    res = or.Reply;
                }
            }
            finally
            {
                if (or != null)
                {
                    or.Owner.m_req_Outbound.Remove(or);
                }
            }

            return res;
        }

        private EndPointRegistration.OutboundRequest RpcSend_Setup(Commands.Debugging_Messaging_Address addr, byte[] data)
        {
            EndPointRegistration eep = RpcFind(addr.m_from_Type, addr.m_from_Id, false);
            EndPointRegistration.OutboundRequest or = null;

            if (eep != null)
            {
                bool fSuccess = false;

                or = new EndPointRegistration.OutboundRequest(eep, addr.m_seq, addr.m_to_Type, addr.m_to_Id);

                eep.m_req_Outbound.Add(or);

                Commands.Debugging_Messaging_Send cmd = new Commands.Debugging_Messaging_Send
                {
                    m_addr = addr,
                    m_data = data
                };

                IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Messaging_Send, 0, cmd);
                if (reply != null)
                {

                    if (reply.Payload is Commands.Debugging_Messaging_Send.Reply res && res.m_found != 0)
                    {
                        fSuccess = true;
                    }
                }

                // FIXME
                //if (!IsRunning)
                //{
                //    fSuccess = false;
                //}

                if (!fSuccess)
                {
                    eep.m_req_Outbound.Remove(or);

                    or = null;
                }
            }

            return or;
        }

        private async Task RpcReceiveSendAsync(IncomingMessage msg, Commands.Debugging_Messaging_Send send)
        {
            Commands.Debugging_Messaging_Address addr = send.m_addr;
            EndPointRegistration eep;

            eep = RpcFind(addr.m_to_Type, addr.m_to_Id, true);

            Commands.Debugging_Messaging_Send.Reply res = new Commands.Debugging_Messaging_Send.Reply
            {
                m_found = (eep != null) ? 1u : 0u,
                m_addr = addr
            };

            await PerformRequestAsync(new OutgoingMessage(_controlller.GetNextSequenceId(), msg, CreateConverter(), Flags.c_NonCritical, res));

            if (eep != null)
            {
                Message msgNew = new Message(eep.m_ep, addr, send.m_data);

                EndPointRegistration.InboundRequest ir = new EndPointRegistration.InboundRequest(eep, msgNew);

                // FIXME
                //ThreadPool.QueueUserWorkItem(new WaitCallback(RpcReceiveSendDispatch), ir);
            }
        }

        private void RpcReceiveSendDispatch(object obj)
        {
            EndPointRegistration.InboundRequest ir = (EndPointRegistration.InboundRequest)obj;

            if (IsRunning)
            {
                ir.Owner.m_ep.DispatchMessage(ir.m_msg);
            }
        }

        internal bool RpcReply(Commands.Debugging_Messaging_Address addr, byte[] data)
        {
            Commands.Debugging_Messaging_Reply cmd = new Commands.Debugging_Messaging_Reply
            {
                m_addr = addr,
                m_data = data
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Messaging_Reply, 0, cmd);
            if (reply != null)
            {
                Commands.Debugging_Messaging_Reply.Reply res = new Commands.Debugging_Messaging_Reply.Reply();

                if (res?.m_found != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private async Task RpcReceiveReplyAsync(IncomingMessage message, Commands.Debugging_Messaging_Reply reply)
        {
            Commands.Debugging_Messaging_Address addr = reply.m_addr;
            EndPointRegistration eep;

            eep = RpcFind(addr.m_from_Type, addr.m_from_Id, false);

            Commands.Debugging_Messaging_Reply.Reply res = new Commands.Debugging_Messaging_Reply.Reply
            {
                m_found = (eep != null) ? 1u : 0u,
                m_addr = addr
            };

            await PerformRequestAsync(new OutgoingMessage(_controlller.GetNextSequenceId(), message, CreateConverter(), Flags.c_NonCritical, res));

            if (eep != null)
            {
                lock (eep.m_req_Outbound.SyncRoot)
                {
                    foreach (EndPointRegistration.OutboundRequest or in eep.m_req_Outbound)
                    {
                        if (or.Sequence == addr.m_seq && or.Type == addr.m_to_Type && or.Id == addr.m_to_Id)
                        {
                            or.Reply = reply.m_data;

                            break;
                        }
                    }
                }
            }
        }

        internal uint RpcGetUniqueEndpointId()
        {
            return _controlller.GetUniqueEndpointId();
        }

        #endregion


        internal WireProtocolRequest AsyncRequest(OutgoingMessage message, int timeout)
        {
            WireProtocolRequest request = new WireProtocolRequest(message);

            //Checking whether IsRunning and adding the request to m_requests
            //needs to be atomic to avoid adding a request after the Engine
            //has been stopped.

            if (!IsRunning)
            {
                request.TaskCompletionSource.SetException(new InvalidOperationException());
                return request;
            }

            try
            {
                if (request.PerformRequest(_controlller))
                {
                    _requestsStore.Add(request);
                }
                else
                {
                    // send failed...
                    request.TaskCompletionSource.SetException(new InvalidOperationException());
                }
            }
            catch
            {
                throw;
            }

            return request;
        }

        //private WireProtocolRequest AsyncMessage(uint command, uint flags, object payload, int timeout)
        //{
        //    OutgoingMessage msg = CreateMessage(command, flags, payload);

        //    return AsyncRequest(msg, timeout);
        //}

        //private IncomingMessage MessageAsync(uint command, uint flags, object payload, int timeout)
        //{
        //    _ = await AsyncMessage(command, flags, payload, timeout);

        //    return null;
        //}

        //private async Task<IncomingMessage> SyncMessageAsync(uint command, uint flags, object payload)
        //{
        //    return await MessageAsync(command, flags, payload, DefaultTimeout);
        //}


        #region Commands implementation

        public List<Commands.Monitor_MemoryMap.Range> GetMemoryMap()
        {
            Commands.Monitor_MemoryMap cmd = new Commands.Monitor_MemoryMap();

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_MemoryMap, 0, cmd);

            if (reply?.Payload is Commands.Monitor_MemoryMap.Reply cmdReply)
            {
                return cmdReply.m_map;
            }

            return null;
        }

        public List<Commands.Monitor_DeploymentMap.DeploymentData> GetDeploymentMap()
        {
            Commands.Monitor_DeploymentMap cmd = new Commands.Monitor_DeploymentMap();

            // TODO replace with token argument
            CancellationTokenSource cancelTSource = new CancellationTokenSource();

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_DeploymentMap, 0, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Monitor_DeploymentMap.Reply cmdReply)
                {
                    return cmdReply.m_map;
                }
            }

            return null;
        }

        public ReleaseInfo GetMonitorOemInfo()
        {
            Commands.Monitor_OemInfo cmd = new Commands.Monitor_OemInfo();

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_OemInfo, 0, cmd);

            if (reply != null)
            {
                if (reply.Payload is Commands.Monitor_OemInfo.Reply)
                {
                    Commands.Monitor_OemInfo.Reply cmdReply = reply.Payload as Commands.Monitor_OemInfo.Reply;

                    return cmdReply.m_releaseInfo;
                }
            }

            return null;
        }

        public TargetInfo GetMonitorTargetInfo()
        {
            Commands.Monitor_TargetInfo cmd = new Commands.Monitor_TargetInfo();

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_TargetInfo, 0, cmd);

            if (reply != null)
            {
                if (reply.Payload is Commands.Monitor_TargetInfo.Reply)
                {
                    Commands.Monitor_TargetInfo.Reply cmdReply = reply.Payload as Commands.Monitor_TargetInfo.Reply;

                    return cmdReply.TargetInfo;
                }
            }

            return null;
        }

        public List<Commands.Monitor_FlashSectorMap.FlashSectorData> GetFlashSectorMap()
        {
            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_FlashSectorMap, 0, null);

            if (reply != null)
            {

                if (reply.Payload is Commands.Monitor_FlashSectorMap.Reply cmdReply)
                {
                    // update property
                    FlashSectorMap = cmdReply.m_map;


                    return cmdReply.m_map;
                }
            }

            return new List<Commands.Monitor_FlashSectorMap.FlashSectorData>();
        }

        private (byte[] Buffer, uint ErrorCode, bool Success) ReadMemory(uint address, uint length, uint offset)
        {
            byte[] buffer = new byte[length];

            while (length > 0)
            {
                Commands.Monitor_ReadMemory cmd = new Commands.Monitor_ReadMemory
                {
                    m_address = address,
                    m_length = length
                };

                IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_ReadMemory, 0, cmd);

                if (reply != null)
                {
                    Commands.Monitor_ReadMemory.Reply cmdReply = reply.Payload as Commands.Monitor_ReadMemory.Reply;

                    if (!reply.IsPositiveAcknowledge() || cmdReply.ErrorCode != 0)
                    {
                        return (new byte[0], cmdReply.ErrorCode, false);
                    }

                    uint actualLength = Math.Min((uint)cmdReply.m_data.Length, length);

                    Array.Copy(cmdReply.m_data, 0, buffer, (int)offset, (int)actualLength);

                    address += actualLength;
                    length -= actualLength;
                    offset += actualLength;
                }
                else
                {
                    return (new byte[0], 0, false);
                }
            }

            return (buffer, 0, true);
        }

        public (byte[] Buffer, uint ErrorCode, bool Success) ReadMemory(uint address, uint length)
        {
            return ReadMemory(address, length, 0);
        }

        public AccessMemoryErrorCodes WriteMemory(
            uint address,
            byte[] buffer,
            int offset,
            int length,
            int programAligment = 0,
            int deploymentExecuted = 0,
            int deploymentLength = 0,
            int operationExecutedLenght = 0,
            int operationTotalLength = 0,
            IProgress<MessageWithProgress> progress = null,
            IProgress<string> log = null)
        {
            int count = length;
            int position = offset;

            while (count > 0)
            {
                Commands.Monitor_WriteMemory cmd = new Commands.Monitor_WriteMemory();

                // get packet length, either the maximum allowed size or whatever is still available to TX
                int packetLength = Math.Min(GetPacketMaxLength(cmd), count);

                if (programAligment != 0 && packetLength % programAligment != 0 && packetLength > programAligment)
                {
                    packetLength -= packetLength % programAligment;
                }

                cmd.PrepareForSend(address, buffer, position, packetLength);

                progress?.Report(new MessageWithProgress($"Deploying {deploymentExecuted + position + packetLength}/{deploymentLength} bytes...", (uint)(operationExecutedLenght + position + packetLength), (uint)operationTotalLength));
                log?.Report($"Deploying {deploymentExecuted + position + packetLength}/{deploymentLength} bytes.");

                DebuggerEventSource.Log.EngineWriteMemory(address, packetLength);

                IncomingMessage reply = PerformSyncRequest(
                    Commands.c_Monitor_WriteMemory,
                    Flags.c_NoFlags,
                    cmd,
                    4 * DefaultTimeout);

                if (reply != null)
                {
                    Commands.Monitor_WriteMemory.Reply cmdReply = reply.Payload as Commands.Monitor_WriteMemory.Reply;

                    // check for negative reply
                    if (!reply.IsPositiveAcknowledge())
                    {
                        progress?.Report(new MessageWithProgress(""));
                        log?.Report($"Error writing {packetLength} bytes to device @ 0x{address:X8}. Write operation failed.");

                        return AccessMemoryErrorCodes.Unknown;
                    }

                    // check for error code in memory access
                    if ((AccessMemoryErrorCodes)cmdReply.ErrorCode != AccessMemoryErrorCodes.NoError)
                    {
                        progress?.Report(new MessageWithProgress(""));

                        var errorMessage = new StringBuilder($"Error writing {packetLength} bytes to device @ 0x{address:X8}. ");

                        switch ((AccessMemoryErrorCodes)cmdReply.ErrorCode)
                        {
                            case AccessMemoryErrorCodes.FailedToAllocateReadBuffer:
                                errorMessage.Append("Failed to allocate read buffer.");
                                break;

                            case AccessMemoryErrorCodes.PermissionDenied:
                                errorMessage.Append("Permission denied.");
                                break;

                            case AccessMemoryErrorCodes.RequestedOperationFailed:
                                errorMessage.Append("Requested operation failed.");
                                break;

                            default:
                                errorMessage.Append("Unknown error.");
                                break;
                        }

                        log?.Report(errorMessage.ToString());

                        return (AccessMemoryErrorCodes)cmdReply.ErrorCode;
                    }

                    address += (uint)packetLength;
                    count -= packetLength;
                    position += packetLength;
                }
                else
                {
                    progress?.Report(new MessageWithProgress(""));
                    log?.Report($"Error writing {packetLength} bytes to device @ 0x{address:X8}. No reply from nanoDevice.");

                    return AccessMemoryErrorCodes.Unknown;
                }

                // pausing here to artificially allow some slack in the channel
                Thread.Sleep(10);
            }

            return AccessMemoryErrorCodes.NoError;
        }

        public AccessMemoryErrorCodes WriteMemory(
            uint address,
            byte[] buffer,
            int programAligment = 0,
            int deploymentExecuted = 0,
            int deploymentLength = 0,
            int opearationExecutedLenght = 0,
            int operationTotalLength = 0,
            IProgress<MessageWithProgress> progress = null,
            IProgress<string> log = null)
        {
            return WriteMemory(
                address,
                buffer,
                0,
                buffer.Length,
                programAligment,
                deploymentExecuted,
                deploymentLength,
                opearationExecutedLenght,
                operationTotalLength,
                progress,
                log);
        }

        public bool PerformWriteMemoryCheck(uint address, byte[] buf)
        {
            return PerformWriteMemoryCheck(address, buf, 0, buf.Length);
        }

        public bool PerformWriteMemoryCheck(uint address, byte[] buf, int offset, int length)
        {
            Commands.Monitor_CheckMemory cmd = new();

            cmd.m_address = address;
            cmd.m_length = (uint)length;

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_CheckMemory, 0, cmd);

            if (reply != null)
            {
                Commands.Monitor_CheckMemory.Reply cmdReply = reply.Payload as Commands.Monitor_CheckMemory.Reply;

                if (reply.IsPositiveAcknowledge())
                {
                    // compute CRC32 of the buffer length and compare with the return value
                    return CRC.ComputeCRC(buf, offset, length, 0) == cmdReply.m_crc;
                }
            }

            return false;
        }

        public (AccessMemoryErrorCodes ErrorCode, bool Success) EraseMemory(
            uint address,
            uint length)
        {
            DebuggerEventSource.Log.EngineEraseMemory(address, length);

            var cmd = new Commands.Monitor_EraseMemory
            {
                m_address = address,
                m_length = length
            };

            // 2kB sector:  25ms 
            const int eraseTimeout2kSector = 25;

            // typical max Flash erase times for STM32 parts with PSIZE set to 16bits are:
            // 16kB sector:  600ms  >> 38ms/kB
            const int eraseTimeout16kSector = 600;

            // 64kB sector:  1400ms >> 22ms/kB
            const int eraseTimeout64kSector = 1400;

            // 128kB sector: 2600ms >> 21ms/kB
            const int eraseTimeout128kSector = 2600;

            // this extra timeout is to account comm times and execution operation on the AccessMemory function
            const int extraTimeoutForErase = 800;

            // the erase memory command isn't aware of the sector(s) size it will end up erasing so we have to do an educated guess on how long that will take
            // considering the worst case timing which is the erase of the smallest sector.

            // default timeout is 0ms
            var timeout = 0;


            if (length <= (2 * 1024))
            {
                // timeout for 2kB sector
                timeout = eraseTimeout2kSector + extraTimeoutForErase;
            }
            else if (length <= (16 * 1024))
            {
                // timeout for 16kB sector
                timeout = eraseTimeout16kSector + extraTimeoutForErase;
            }
            else if (length <= (64 * 1024))
            {
                // timeout for 64kB sector
                timeout = eraseTimeout64kSector + extraTimeoutForErase;
            }
            else if (length <= (128 * 1024))
            {
                // timeout for 128kB sector
                timeout = eraseTimeout128kSector + extraTimeoutForErase;
            }
            else
            {
                // timeout for anything above 128kB (multiple sectors)
                timeout = (int)(length / (16 * 1024)) * eraseTimeout16kSector + 2 * extraTimeoutForErase;
            }

            // minimum timeout required for ESP32
            if (TargetInfo.PlatformName.StartsWith("ESP32"))
            {
                timeout = 10000;
            }

            // retry on any error or on a missing reply
            var reply = RetryHelper.Execute(
                () => PerformSyncRequest(Commands.c_Monitor_EraseMemory, 0, cmd, timeout),
                retryCount: 3,
                delayProvider: retry => TimeSpan.FromMilliseconds((retry + 1) * 250),
                shouldRetryOnException: _ => true,
                shouldRetryOnResult: r => r == null);

            if (reply != null)
            {
                Commands.Monitor_EraseMemory.Reply cmdReply = reply.Payload as Commands.Monitor_EraseMemory.Reply;

                return ((AccessMemoryErrorCodes)cmdReply.ErrorCode, reply.IsPositiveAcknowledge());
            }

            return (AccessMemoryErrorCodes.Unknown, false);
        }

        #region IFU (In-Field Update) commands

        /// <summary>
        /// Queries the MCUboot image/slot state for all images on the target device.
        /// Only meaningful when <see cref="HasMCUboot"/> is <see langword="true"/>.
        /// </summary>
        public List<Commands.Monitor_ImageInfo.Entry> GetImageInfo()
        {
            return QueryImageInfo() ?? new List<Commands.Monitor_ImageInfo.Entry>();
        }

        // returns null when the query failed (no reply, NACK or unexpected payload)
        private List<Commands.Monitor_ImageInfo.Entry> QueryImageInfo()
        {
            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_ImageInfo, 0, null);

            if (reply != null
                && reply.IsPositiveAcknowledge()
                && reply.Payload is Commands.Monitor_ImageInfo.Reply cmdReply)
            {
                return cmdReply.Images ?? new List<Commands.Monitor_ImageInfo.Entry>();
            }

            return null;
        }

        /// <summary>
        /// Writes an MCUboot image to the given slot on the target device, in chunks.
        /// Writing to the secondary slot schedules a one-time test-swap on the next reboot;
        /// writing to the primary slot does not (developer path).
        /// Only meaningful when <see cref="HasMCUboot"/> is <see langword="true"/>.
        /// </summary>
        public MonitorImageErrorCode WriteImage(
            byte imageIndex,
            byte slotIndex,
            byte[] imageData,
            IProgress<MessageWithProgress> progress = null,
            IProgress<string> log = null)
        {
            int count = imageData.Length;
            int position = 0;

            MonitorImageErrorCode result = MonitorImageErrorCode.Success;
            int resyncCount = 0;

            if (imageIndex == 1)
            {
                // the caller is supposed to have just stopped the execution
                // so we need to wait a bit for the CLR to settle down, as the execution may have just been stopped
                Thread.Sleep(ExecutionStopSettleTime);
            }

            while (count > 0)
            {
                Commands.Monitor_ImageWrite cmd = new Commands.Monitor_ImageWrite();

                int packetLength = Math.Min(GetPacketMaxLength(cmd), count);

                cmd.PrepareForSend(imageIndex, slotIndex, (uint)imageData.Length, imageData, position, packetLength);

                progress?.Report(new MessageWithProgress($"Writing image {position + packetLength}/{imageData.Length} bytes...", (uint)(position + packetLength), (uint)imageData.Length));
                log?.Report($"Writing {position + packetLength}/{imageData.Length} bytes to image {imageIndex}, slot {slotIndex}.");

                // the first chunk makes the device erase the whole slot before replying so it takes longer
                IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_ImageWrite, 0, cmd, position == 0 ? Math.Max(4 * DefaultTimeout, ImageEraseTimeout) : 4 * DefaultTimeout);

                if (reply != null && !reply.IsPositiveAcknowledge())
                {
                    progress?.Report(new MessageWithProgress(""));
                    log?.Report($"Error writing image data @ offset {position}. Negative acknowledgment from nanoDevice.");

                    return MonitorImageErrorCode.NotAcknowledged;
                }

                if (reply == null || !(reply.Payload is Commands.Monitor_ImageWrite.Reply cmdReply))
                {
                    progress?.Report(new MessageWithProgress(""));
                    log?.Report($"Error writing image data @ offset {position}. No reply from nanoDevice.");

                    return MonitorImageErrorCode.NoReply;
                }

                result = (MonitorImageErrorCode)cmdReply.ErrorCode;

                // the device expects a different offset (reply carries it): resume from there, a few times at most
                if (result == MonitorImageErrorCode.BadOffset
                    && resyncCount < MaxImageWriteResyncs
                    && cmdReply.NextOffset < (uint)imageData.Length
                    && (int)cmdReply.NextOffset != position)
                {
                    resyncCount++;
                    log?.Report($"Device expects offset {cmdReply.NextOffset} instead of {position}. Resuming from there.");

                    position = (int)cmdReply.NextOffset;
                    count = imageData.Length - position;
                    result = MonitorImageErrorCode.Success;

                    continue;
                }

                if (result != MonitorImageErrorCode.Success)
                {
                    progress?.Report(new MessageWithProgress(""));
                    log?.Report($"Error writing image data @ offset {position}: {result}.");

                    return result;
                }

                int nextPosition = (int)cmdReply.NextOffset;

                if (nextPosition <= position || nextPosition > imageData.Length)
                {
                    progress?.Report(new MessageWithProgress(""));
                    log?.Report($"Error writing image data @ offset {position}. Invalid next offset {nextPosition} reported by nanoDevice.");

                    return MonitorImageErrorCode.Write;
                }

                position = nextPosition;
                count = imageData.Length - position;
            }

            progress?.Report(new MessageWithProgress(""));

            return result;
        }

        /// <summary>
        /// Confirms the currently running image as permanent, preventing MCUboot from reverting it on the next boot.
        /// Only meaningful when <see cref="HasMCUboot"/> is <see langword="true"/>.
        /// </summary>
        public (MonitorImageErrorCode ErrorCode, bool Success) ConfirmImage(uint imageIndex = 0)
        {
            Commands.Monitor_ImageConfirm cmd = new Commands.Monitor_ImageConfirm
            {
                ImageIndex = imageIndex
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_ImageConfirm, 0, cmd);

            if (reply != null && reply.Payload is Commands.Monitor_ImageConfirm.Reply cmdReply)
            {
                MonitorImageErrorCode errorCode = (MonitorImageErrorCode)cmdReply.ErrorCode;

                if (errorCode == MonitorImageErrorCode.Success && !reply.IsPositiveAcknowledge())
                {
                    return (MonitorImageErrorCode.NotAcknowledged, false);
                }

                return (errorCode, errorCode == MonitorImageErrorCode.Success);
            }

            if (reply != null && !reply.IsPositiveAcknowledge())
            {
                return (MonitorImageErrorCode.NotAcknowledged, false);
            }

            return (MonitorImageErrorCode.NoReply, false);
        }

        private const int MaxImageWriteResyncs = 3;

        // the device replies only after the flash erase completes, which can take many seconds for large slots
        private const int ImageEraseTimeout = 60_000;

        /// <summary>
        /// Erases a slot (typically the secondary slot) for the given image.
        /// The device always replies with an ACK carrying the error code; a NACK (older firmware) or no reply is reported as
        /// <see cref="MonitorImageErrorCode.NotAcknowledged"/> or <see cref="MonitorImageErrorCode.NoReply"/>.
        /// When erasing a deployment image (image 1) the caller must stop the execution first (see <see cref="PauseExecution"/>)
        /// and reboot the device afterwards: the firmware doesn't do it and the CLR would keep running from erased flash.
        /// Only meaningful when <see cref="HasMCUboot"/> is <see langword="true"/>.
        /// </summary>
        public (MonitorImageErrorCode ErrorCode, bool Success) EraseImage(uint imageIndex, uint slotIndex)
        {
            Commands.Monitor_ImageErase cmd = new Commands.Monitor_ImageErase
            {
                ImageIndex = imageIndex,
                SlotIndex = slotIndex
            };

            if (imageIndex == 1)
            {
                // the caller is supposed to have just stopped the execution before erasing a deployment image
                // so we need to wait a bit for the CLR to settle down
                Thread.Sleep(ExecutionStopSettleTime);
            }

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_ImageErase, 0, cmd, Math.Max(4 * DefaultTimeout, ImageEraseTimeout));

            if (reply != null && reply.Payload is Commands.Monitor_ImageErase.Reply cmdReply)
            {
                MonitorImageErrorCode errorCode = (MonitorImageErrorCode)cmdReply.ErrorCode;

                if (errorCode == MonitorImageErrorCode.Success && !reply.IsPositiveAcknowledge())
                {
                    return (MonitorImageErrorCode.NotAcknowledged, false);
                }

                return (errorCode, errorCode == MonitorImageErrorCode.Success);
            }

            if (reply != null && !reply.IsPositiveAcknowledge())
            {
                return (MonitorImageErrorCode.NotAcknowledged, false);
            }

            return (MonitorImageErrorCode.NoReply, false);
        }

        /// <summary>
        /// Looks for the given image/slot in the image info reported by the device, so callers can tell "no such partition"
        /// apart from "erase failed". Only meaningful when <see cref="HasMCUboot"/> is <see langword="true"/>.
        /// </summary>
        /// <param name="slot">The slot entry reported by the device, or <see langword="null"/> if the device doesn't list it.</param>
        /// <returns><see langword="true"/> if the image info query succeeded (then <paramref name="slot"/> is <see langword="null"/> when the slot is absent);
        /// <see langword="false"/> if the query failed (no reply, NACK), in which case nothing can be said about the slot.</returns>
        public bool TryFindImageSlot(uint imageIndex, uint slotIndex, out Commands.Monitor_ImageInfo.Entry slot)
        {
            slot = null;

            List<Commands.Monitor_ImageInfo.Entry> images = QueryImageInfo();

            if (images == null)
            {
                return false;
            }

            foreach (Commands.Monitor_ImageInfo.Entry entry in images)
            {
                if (entry.ImageIndex == imageIndex && entry.SlotIndex == slotIndex)
                {
                    slot = entry;

                    break;
                }
            }

            return true;
        }

        #endregion

        public bool ExecuteMemory(uint address)
        {
            Commands.Monitor_Execute cmd = new Commands.Monitor_Execute
            {
                m_address = address
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_Execute, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        /// <summary>
        /// Requests the device to reboot with the specified options.
        /// </summary>
        /// <param name="options">Reboot options to request.</param>
        /// <param name="log">Optional progress report.</param>
        /// <returns><see langword="true"/> when the reboot is confirmed by the ping that follows it or,
        /// for <see cref="RebootOptions.EnterProprietaryBooter"/> and <see cref="RebootOptions.EnterMcubootSerial"/>, by the acknowledge
        /// to the request, as a proprietary bootloader or the MCUboot serial recovery don't talk Wire Protocol.</returns>
        internal bool RebootDevice(
            RebootOptions options = RebootOptions.NormalReboot,
            IProgress<string> log = null)
        {
            Commands.MonitorReboot cmd = new Commands.MonitorReboot();

            bool fThrowOnCommunicationFailureSav = ThrowOnCommunicationFailure;
            bool rebootSuccessful = false;

            ThrowOnCommunicationFailure = false;

            // check if device running nanoBooter or if it can handle soft reboot
            if (IsConnectedTonanoBooter ||
                Capabilities.SoftReboot)
            {
                cmd.flags = (uint)options;
            }
            else
            {
                // device can't soft reboot, so a normal reboot will have to do it
                cmd.flags = (uint)RebootOptions.NormalReboot;
            }

            bool overNetwork = (Device as NanoDeviceBase)?.Transport == TransportType.TcpIp;

            if (options.HasFlag(RebootOptions.EnterMcubootSerial)
                && (!HasMCUboot || !((RebootOptions)cmd.flags).HasFlag(RebootOptions.EnterMcubootSerial)))
            {
                // the device would reboot normally and still acknowledge the request
                log?.Report("ERROR: Rebooting into MCUboot serial recovery requires a target that has MCUboot and can soft reboot");

                ThrowOnCommunicationFailure = fThrowOnCommunicationFailureSav;

                return false;
            }

            if (overNetwork
                && (((RebootOptions)cmd.flags).HasFlag(RebootOptions.EnterNanoBooter)
                    || ((RebootOptions)cmd.flags).HasFlag(RebootOptions.EnterProprietaryBooter)
                    || ((RebootOptions)cmd.flags).HasFlag(RebootOptions.EnterMcubootSerial)))
            {
                // there is no network in the booters
                log?.Report("ERROR: Rebooting into a booter is not supported over network");

                ThrowOnCommunicationFailure = fThrowOnCommunicationFailureSav;

                return false;
            }

            try
            {
                log?.Report($"Rebooting ({(RebootOptions)cmd.flags})");

                _networkRebootInProgress = overNetwork;

                // reset event
                _pingEvent.Reset();

                // don't keep hopes too high on a reply from reboot request
                var reqResult = PerformSyncRequest(Commands.c_Monitor_Reboot, Flags.c_NoCaching, cmd);

                if (reqResult != null)
                {
                    var result = reqResult.IsPositiveAcknowledge() ? "successfully" : " without reply";

                    log?.Report($"Reboot command executed {result}");
                }

                if (overNetwork)
                {
                    rebootSuccessful = CompleteRebootOverNetwork((RebootOptions)cmd.flags, log);

                    return rebootSuccessful;
                }

                // the device reads this one as the flag it is, so test it the same way here
                // MCUboot serial recovery speaks SMP, so it's the same: no Wire Protocol ping is coming from it
                bool entersNonWireProtocolBooter = ((RebootOptions)cmd.flags).HasFlag(RebootOptions.EnterProprietaryBooter)
                                               || ((RebootOptions)cmd.flags).HasFlag(RebootOptions.EnterMcubootSerial);

                // if reboot options ends up on a hard reboot, force connection state to disconnected
                // a Connect request has to happen after this
                if (((RebootOptions)cmd.flags == RebootOptions.EnterNanoBooter) ||
                    ((RebootOptions)cmd.flags == RebootOptions.NormalReboot) ||
                    entersNonWireProtocolBooter)
                {
                    IsConnected = false;
                }

                if (entersNonWireProtocolBooter)
                {
                    // no ping is coming from a proprietary bootloader, so there is nothing to wait for
                    ConnectionSource = ConnectionSource.Unknown;

                    return reqResult != null && reqResult.IsPositiveAcknowledge();
                }

                var rebootTimeout = 5 * DefaultTimeout;

                // wait for ping after reboot
                log?.Report($"Waiting {rebootTimeout}ms for reboot...");

                // make it 3x the default timeout
                if (_pingEvent.WaitOne(rebootTimeout))
                {
                    log?.Report($"!! Device reboot confirmed !!");

                    rebootSuccessful = true;
                }
                else
                {
                    log?.Report($"ERROR: No activity detected from device after reboot...");

                    rebootSuccessful = false;

                    ConnectionSource = ConnectionSource.Unknown;
                }
            }
            catch (DeviceAuthenticationFailedException)
            {
                // the caller has to know that a new token is needed
                throw;
            }
#if DEBUG
            catch (Exception ex)
            {
                Debug.WriteLine($"*** ERROR when waiting for reboot operation to complete {ex.Message}");
            }
#endif
            finally
            {
                _networkRebootInProgress = false;

                ThrowOnCommunicationFailure = fThrowOnCommunicationFailureSav;
            }

            return rebootSuccessful;
        }

        /// <summary>
        /// Waits for the device to be back after a reboot request sent over network.
        /// </summary>
        /// <remarks>
        /// A CLR only reboot keeps the connection if the device has the network channel running during it, and then the device pings.
        /// In any other case the connection is dropped: it's closed here and the device is connected again, which includes the authentication.
        /// </remarks>
        private bool CompleteRebootOverNetwork(
            RebootOptions options,
            IProgress<string> log)
        {
            if (options.HasFlag(RebootOptions.ClrOnly))
            {
                var rebootTimeout = 5 * DefaultTimeout;

                log?.Report($"Waiting {rebootTimeout}ms for reboot...");

                var deadline = DateTime.UtcNow.AddMilliseconds(rebootTimeout);

                while (DateTime.UtcNow < deadline)
                {
                    if (_pingEvent.WaitOne(100))
                    {
                        log?.Report("!! Device reboot confirmed !!");

                        return true;
                    }

                    if (_portDefinition.AvailableBytes < 0)
                    {
                        // the connection is gone
                        break;
                    }
                }

                if (_portDefinition.AvailableBytes >= 0)
                {
                    log?.Report("ERROR: No activity detected from device after reboot...");

                    ConnectionSource = ConnectionSource.Unknown;

                    return false;
                }
            }

            log?.Report("Connection dropped, waiting for the device to come back...");

            return ReconnectOverNetwork(log);
        }

        private bool ReconnectOverNetwork(IProgress<string> log)
        {
            IsConnected = false;
            ConnectionSource = ConnectionSource.Unknown;

            // let the listener finish closing the port if it's doing it, or close it here
            var settleDeadline = DateTime.UtcNow.AddSeconds(5);
            while (_state.GetValue() == EngineState.Value.Stopping
                   && DateTime.UtcNow < settleDeadline)
            {
                Thread.Sleep(50);
            }

            Stop();

            var deadline = DateTime.UtcNow.AddMilliseconds(NetworkRebootTimeout);
            var delay = 250;

            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    if (Connect(DefaultTimeout, true))
                    {
                        log?.Report("!! Device reboot confirmed !!");

                        return true;
                    }
                }
                catch (DeviceAuthenticationFailedException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // the device is not accepting connections yet
                    Debug.WriteLine($"Reconnect attempt failed: {ex.Message}");
                }

                // drop whatever was left of the failed attempt
                Stop();

                Thread.Sleep(delay);

                delay = Math.Min(delay * 2, 2000);
            }

            log?.Report("ERROR: Device didn't come back after reboot...");

            return false;
        }

        public bool Reconnect(bool fSoftReboot, int millisecondsTimeout = TIMEOUT_DEFAULT)
        {
            var timeout = millisecondsTimeout != TIMEOUT_DEFAULT ? millisecondsTimeout : DefaultTimeout;

            if (!Connect(
                timeout,
                true))
            {
                if (ThrowOnCommunicationFailure)
                {
                    throw new Exception("Could not reconnect to nanoCLR");
                }
                return false;
            }

            return true;
        }

        public uint GetExecutionBasePtr()
        {
            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Execution_BasePtr, 0, null);
            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Execution_BasePtr.Reply cmdReply)
                {
                    return cmdReply.m_EE;
                }
            }

            return 0;
        }

        public Commands.DebuggingExecutionChangeConditions.State GetExecutionMode()
        {
            Commands.DebuggingExecutionChangeConditions cmd = new Commands.DebuggingExecutionChangeConditions
            {

                // setting these to 0 won't change anything in the target when the command is executed
                // BUT, because the current state is returned we can parse the return result to get the state
                FlagsToSet = 0,
                FlagsToReset = 0
            };

            // need to use a reasonably larger timeout because the device could be sending boot PINGs after a reboot
            // and a timeout too short will miss the reply
            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Execution_ChangeConditions, Flags.c_NoCaching, cmd, 6000);
            if (reply != null)
            {
                // need this to get DebuggingExecutionChangeConditions.State enum from raw value

                if (reply.Payload is Commands.DebuggingExecutionChangeConditions.Reply cmdReply)
                {
                    return (Commands.DebuggingExecutionChangeConditions.State)cmdReply.CurrentState;
                }
            }

            // default to unknown
            return Commands.DebuggingExecutionChangeConditions.State.Unknown;
        }

        public bool SetExecutionMode(Commands.DebuggingExecutionChangeConditions.State flagsToSet, Commands.DebuggingExecutionChangeConditions.State flagsToReset)
        {
            Commands.DebuggingExecutionChangeConditions cmd = new Commands.DebuggingExecutionChangeConditions
            {
                FlagsToSet = (uint)flagsToSet,
                FlagsToReset = (uint)flagsToReset
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Execution_ChangeConditions, Flags.c_NoCaching, cmd);

            if (reply != null)
            {
                if (reply.Payload is Commands.DebuggingExecutionChangeConditions.Reply cmdReply)
                {
                    if (cmdReply.CurrentState != (uint)Commands.DebuggingExecutionChangeConditions.State.Unknown)
                    {
                        return true;
                    }
                }
            }

            // default to false 
            return false;
        }

        public bool PauseExecution()
        {
            return SetExecutionMode(Commands.DebuggingExecutionChangeConditions.State.Stopped, 0);
        }

        public bool ResumeExecution()
        {
            return SetExecutionMode(0, Commands.DebuggingExecutionChangeConditions.State.Stopped);
        }

        public bool SetCurrentAppDomain(uint id)
        {
            Commands.Debugging_Execution_SetCurrentAppDomain cmd = new Commands.Debugging_Execution_SetCurrentAppDomain
            {
                m_id = id
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Execution_SetCurrentAppDomain, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public bool SetBreakpoints(Commands.Debugging_Execution_BreakpointDef[] breakpoints)
        {
            Commands.Debugging_Execution_Breakpoints cmd = new Commands.Debugging_Execution_Breakpoints
            {
                m_data = breakpoints
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Execution_Breakpoints, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public Commands.Debugging_Execution_BreakpointDef GetBreakpointStatus()
        {
            Commands.Debugging_Execution_BreakpointStatus cmd = new Commands.Debugging_Execution_BreakpointStatus();

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Execution_BreakpointStatus, 0, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Execution_BreakpointStatus.Reply cmdReply)
                    return cmdReply.m_lastHit;
            }

            return null;
        }

        public bool SetSecurityKey(byte[] key)
        {
            Commands.Debugging_Execution_SecurityKey cmd = new Commands.Debugging_Execution_SecurityKey
            {
                m_key = key
            };

            return PerformSyncRequest(Commands.c_Debugging_Execution_SecurityKey, 0, cmd) != null;
        }

        public bool UnlockDevice(byte[] blob)
        {
            Commands.Debugging_Execution_Unlock cmd = new Commands.Debugging_Execution_Unlock();

            Array.Copy(blob, 0, cmd.m_command, 0, 128);
            Array.Copy(blob, 128, cmd.m_hash, 0, 128);

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Execution_Unlock, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public (uint Address, bool Success) AllocateMemory(uint size)
        {
            Commands.Debugging_Execution_Allocate cmd = new Commands.Debugging_Execution_Allocate
            {
                m_size = size
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Execution_Allocate, 0, cmd);
            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Execution_Allocate.Reply cmdReply)
                {
                    return (cmdReply.m_address, true);
                }
            }

            return (0, false);
        }

        //public IAsyncResult UpgradeConnectionToSsl_Begin(X509Certificate2 cert, bool fRequireClientCert)
        //{
        //    AsyncNetworkStream ans = ((IControllerLocal)m_ctrl).OpenPort() as AsyncNetworkStream;

        //    if (ans == null)
        //        return null;

        //    m_ctrl.StopProcessing();

        //    IAsyncResult iar = ans.BeginUpgradeToSSL(cert, fRequireClientCert);

        //    return iar;
        //}

        //public bool UpgradeConnectionToSSL_End(IAsyncResult iar)
        //{
        //    AsyncNetworkStream ans = ((IControllerLocal)m_ctrl).OpenPort() as AsyncNetworkStream;

        //    if (ans == null)
        //        return false;

        //    bool result = ans.EndUpgradeToSSL(iar);

        //    m_ctrl.ResumeProcessing();

        //    return result;
        //}

        //public bool IsUsingSsl
        //{
        //    get
        //    {
        //        if (!IsConnected)
        //            return false;

        //        AsyncNetworkStream ans = ((IControllerLocal)m_ctrl).OpenPort() as AsyncNetworkStream;

        //        if (ans == null)
        //            return false;

        //        return ans.IsUsingSsl;
        //    }
        //}

        public bool CanUpgradeToSsl()
        {
            // TODO replace with token argument
            CancellationTokenSource cancelTSource = new CancellationTokenSource();

            Commands.Debugging_UpgradeToSsl cmd = new Commands.Debugging_UpgradeToSsl
            {
                m_flags = 0
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_UpgradeToSsl, Flags.c_NoCaching, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_UpgradeToSsl.Reply cmdReply)
                {
                    return cmdReply.m_success != 0;
                }
            }

            return false;

        }

        readonly Dictionary<int, uint[]> m_updateMissingPktTbl = new Dictionary<int, uint[]>();


        /// <summary>
        /// 
        /// </summary>
        /// <param name="provider"></param>
        /// <param name="versionMajor"></param>
        /// <param name="versionMinor"></param>
        /// <param name="updateId"></param>
        /// <param name="updateType"></param>
        /// <param name="updateSubType"></param>
        /// <param name="updateSize"></param>
        /// <param name="packetSize"></param>
        /// <param name="installAddress"></param>
        /// <returns>The update handle value. -1 if the start update request failed.</returns>
        public int StartUpdate(
            string provider,
            ushort versionMajor,
            ushort versionMinor,
            uint updateId,
            uint updateType,
            uint updateSubType,
            uint updateSize,
            uint packetSize,
            uint installAddress)
        {
            Commands.Debugging_MFUpdate_Start cmd = new Commands.Debugging_MFUpdate_Start();

            byte[] name = Encoding.UTF8.GetBytes(provider);

            Array.Copy(name, cmd.m_updateProvider, Math.Min(name.Length, cmd.m_updateProvider.Length));
            cmd.m_updateId = updateId;
            cmd.m_updateVerMajor = versionMajor;
            cmd.m_updateVerMinor = versionMinor;
            cmd.m_updateType = updateType;
            cmd.m_updateSubType = updateSubType;
            cmd.m_updateSize = updateSize;
            cmd.m_updatePacketSize = packetSize;

            // TODO replace with token argument
            CancellationTokenSource cancelTSource = new CancellationTokenSource();

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_MFUpdate_Start, Flags.c_NoCaching, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_MFUpdate_Start.Reply cmdReply)
                {
                    return cmdReply.m_updateHandle;
                }
            }

            return -1;
        }

        public (byte[] Response, bool Success) UpdateAuthCommand(int updateHandle, uint authCommand, byte[] commandArgs)
        {
            Commands.Debugging_MFUpdate_AuthCommand cmd = new Commands.Debugging_MFUpdate_AuthCommand();

            if (commandArgs == null)
            {
                commandArgs = new byte[0];
            }

            cmd.m_updateHandle = updateHandle;
            cmd.m_authCommand = authCommand;
            cmd.m_authArgs = commandArgs;
            cmd.m_authArgsSize = (uint)commandArgs.Length;

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_MFUpdate_AuthCmd, Flags.c_NoCaching, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_MFUpdate_AuthCommand.Reply cmdReply && cmdReply.m_success != 0)
                {
                    if (cmdReply.m_responseSize > 0)
                    {
                        byte[] response = new byte[4];
                        Array.Copy(cmdReply.m_response, response, Math.Min(response.Length, (int)cmdReply.m_responseSize));

                        return (response, true);
                    }
                }
            }

            return (new byte[4], true);
        }

        public bool UpdateAuthenticate(int updateHandle, byte[] authenticationData)
        {
            Commands.Debugging_MFUpdate_Authenticate cmd = new Commands.Debugging_MFUpdate_Authenticate
            {
                m_updateHandle = updateHandle
            };
            cmd.PrepareForSend(authenticationData);

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_MFUpdate_Authenticate, Flags.c_NoCaching, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_MFUpdate_Authenticate.Reply cmdReply && cmdReply.m_success != 0)
                {
                    return true;
                }
            }

            return false;
        }

        private bool UpdateGetMissingPackets(int updateHandle)
        {
            Commands.Debugging_MFUpdate_GetMissingPkts cmd = new Commands.Debugging_MFUpdate_GetMissingPkts
            {
                m_updateHandle = updateHandle
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_MFUpdate_GetMissingPkts, Flags.c_NoCaching, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_MFUpdate_GetMissingPkts.Reply cmdReply && cmdReply.m_success != 0)
                {
                    if (cmdReply.m_missingPktCount > 0)
                    {
                        m_updateMissingPktTbl[updateHandle] = cmdReply.m_missingPkts;
                    }
                    else
                    {
                        m_updateMissingPktTbl[updateHandle] = new uint[0];
                    }
                    return true;
                }
            }

            return false;
        }

        public bool AddPacket(int updateHandle, uint packetIndex, byte[] packetData, uint packetValidation)
        {
            if (!m_updateMissingPktTbl.ContainsKey(updateHandle))
            {
                UpdateGetMissingPackets(updateHandle);
            }

            if (m_updateMissingPktTbl.ContainsKey(updateHandle) && m_updateMissingPktTbl[updateHandle].Length > 0)
            {
                uint[] pktBits = m_updateMissingPktTbl[updateHandle];
                uint div = packetIndex >> 5;

                if (pktBits.Length > div)
                {
                    if (0 == (pktBits[div] & (1u << (int)(packetIndex % 32))))
                    {
                        return true;
                    }
                }
            }

            Commands.Debugging_MFUpdate_AddPacket cmd = new Commands.Debugging_MFUpdate_AddPacket
            {
                m_updateHandle = updateHandle,
                m_packetIndex = packetIndex,
                m_packetValidation = packetValidation
            };
            cmd.PrepareForSend(packetData);

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_MFUpdate_AddPacket, Flags.c_NoCaching, cmd);
            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_MFUpdate_AddPacket.Reply cmdReply)
                {
                    return cmdReply.m_success != 0;
                }
            }

            return false;
        }

        public bool InstallUpdate(int updateHandle, byte[] validationData)
        {
            if (m_updateMissingPktTbl.ContainsKey(updateHandle))
            {
                m_updateMissingPktTbl.Remove(updateHandle);
            }

            Commands.Debugging_MFUpdate_Install cmd = new Commands.Debugging_MFUpdate_Install
            {
                m_updateHandle = updateHandle
            };

            cmd.PrepareForSend(validationData);

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_MFUpdate_Install, Flags.c_NoCaching, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_MFUpdate_Install.Reply cmdReply)
                {
                    return cmdReply.m_success != 0;
                }
            }

            return false;
        }

        public uint CreateThread(uint methodIndex, int scratchPadLocation)
        {
            return CreateThread(methodIndex, scratchPadLocation, 0);
        }

        public uint CreateThread(uint methodIndex, int scratchPadLocation, uint pid)
        {
            if (Capabilities.ThreadCreateEx)
            {
                Commands.Debugging_Thread_CreateEx cmd = new Commands.Debugging_Thread_CreateEx
                {
                    m_md = methodIndex,
                    m_scratchPad = scratchPadLocation,
                    m_pid = pid
                };

                IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Thread_CreateEx, 0, cmd);

                if (reply != null)
                {
                    Commands.Debugging_Thread_CreateEx.Reply cmdReply = reply.Payload as Commands.Debugging_Thread_CreateEx.Reply;

                    return cmdReply.m_pid;
                }
            }

            return 0;
        }

        /// <summary>
        /// Creates a thread to run a method of a generic type, or a generic method.
        /// </summary>
        /// <param name="methodIndex">MethodDef index of the method.</param>
        /// <param name="scratchPadLocation">Scratchpad location for the thread.</param>
        /// <param name="pid">Thread to borrow the identity from.</param>
        /// <param name="declaringType">Closed declaring type of the method. Required only if it is generic.</param>
        /// <param name="methodArguments">Method type arguments. Required only if the method is generic.</param>
        /// <param name="threadId">ID of the new thread.</param>
        /// <returns>
        /// <see langword="false"/> if the type arguments are over the limits or don't fit in the device packet, or the device refused the request or didn't answer
        /// (including firmware without this command).
        /// </returns>
        public bool TryCreateGenericThread(
            uint methodIndex,
            int scratchPadLocation,
            uint pid,
            Commands.Debugging_Stack_GenericContext.Node declaringType,
            IReadOnlyList<Commands.Debugging_Stack_GenericContext.Node> methodArguments,
            out uint threadId)
        {
            threadId = 0;

            var cmd = Commands.Debugging_Thread_CreateGeneric.Create(
                methodIndex,
                scratchPadLocation,
                pid,
                declaringType,
                methodArguments);

            if (cmd == null || !FitsInPacket(cmd))
            {
                return false;
            }

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Thread_CreateGeneric, 0, cmd);

            if (reply != null
                && reply.IsPositiveAcknowledge()
                && reply.Payload is Commands.Debugging_Thread_CreateGeneric.Reply cmdReply
                && cmdReply.m_pid != uint.MaxValue)
            {
                threadId = cmdReply.m_pid;
                return true;
            }

            return false;
        }

        public uint[] GetThreadList()
        {
            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Thread_List, 0, null);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Thread_List.Reply cmdReply)
                {
                    return cmdReply.m_pids;
                }
            }

            return null;
        }

        public Commands.Debugging_Thread_Stack.Reply GetThreadStack(uint pid)
        {
            Commands.Debugging_Thread_Stack cmd = new Commands.Debugging_Thread_Stack
            {
                m_pid = pid
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Thread_Stack, 0, cmd);

            return reply != null ? reply.Payload as Commands.Debugging_Thread_Stack.Reply : null;
        }

        public bool KillThread(uint pid)
        {
            Commands.Debugging_Thread_Kill cmd = new Commands.Debugging_Thread_Kill
            {
                m_pid = pid
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Thread_Kill, 0, cmd);

            if (reply != null)
            {
                Commands.Debugging_Thread_Kill.Reply cmdReply = reply.Payload as Commands.Debugging_Thread_Kill.Reply;

                return cmdReply.m_result != 0;
            }

            return false;
        }

        public bool SuspendThread(uint pid)
        {
            Commands.Debugging_Thread_Suspend cmd = new Commands.Debugging_Thread_Suspend
            {
                m_pid = pid
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Thread_Suspend, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public bool ResumeThread(uint pid)
        {
            Commands.Debugging_Thread_Resume cmd = new Commands.Debugging_Thread_Resume
            {
                m_pid = pid
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Thread_Resume, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public RuntimeValue GetThreadException(uint pid)
        {
            Commands.Debugging_Thread_GetException cmd = new Commands.Debugging_Thread_GetException
            {
                m_pid = pid
            };

            return GetRuntimeValue(Commands.c_Debugging_Thread_GetException, cmd);
        }

        public RuntimeValue GetThread(uint pid)
        {
            Commands.Debugging_Thread_Get cmd = new Commands.Debugging_Thread_Get
            {
                m_pid = pid
            };

            return GetRuntimeValue(Commands.c_Debugging_Thread_Get, cmd);
        }

        public bool UnwindThread(uint pid, uint depth)
        {
            Commands.Debugging_Thread_Unwind cmd = new Commands.Debugging_Thread_Unwind
            {
                m_pid = pid,
                m_depth = depth
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Thread_Unwind, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public bool SetIPOfStackFrame(uint pid, uint depth, uint IP, uint depthOfEvalStack)
        {
            Commands.Debugging_Stack_SetIP cmd = new Commands.Debugging_Stack_SetIP
            {
                m_pid = pid,
                m_depth = depth,

                m_IP = IP,
                m_depthOfEvalStack = depthOfEvalStack
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Stack_SetIP, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public Commands.Debugging_Stack_Info.Reply GetStackInfo(uint pid, uint depth)
        {
            Commands.Debugging_Stack_Info cmd = new Commands.Debugging_Stack_Info
            {
                m_pid = pid,
                m_depth = depth
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Stack_Info, 0, cmd);

            return reply != null ? reply.Payload as Commands.Debugging_Stack_Info.Reply : null;
        }

        /// <summary>
        /// Gets the type arguments of a stack frame.
        /// </summary>
        /// <param name="pid">Thread ID.</param>
        /// <param name="depth">Depth of the stack frame.</param>
        /// <returns>
        /// The generic context of the frame, or <see langword="null"/> if the device refused the request or didn't answer
        /// (including firmware without this command), or the reply is malformed.
        /// </returns>
        public Commands.Debugging_Stack_GenericContext.Result GetStackGenericContext(uint pid, uint depth)
        {
            Commands.Debugging_Stack_GenericContext cmd = new Commands.Debugging_Stack_GenericContext
            {
                m_pid = pid,
                m_depth = depth
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Stack_GenericContext, 0, cmd);

            if (reply == null || !reply.IsPositiveAcknowledge())
            {
                return null;
            }

            return (reply.Payload as Commands.Debugging_Stack_GenericContext.Reply)?.Parse();
        }

        //--//

        public Commands.Debugging_TypeSys_AppDomains.Reply GetAppDomains()
        {
            if (!Capabilities.AppDomains)
                return null;

            Commands.Debugging_TypeSys_AppDomains cmd = new Commands.Debugging_TypeSys_AppDomains();

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_TypeSys_AppDomains, 0, cmd);

            return reply != null ? reply.Payload as Commands.Debugging_TypeSys_AppDomains.Reply : null;
        }

        public Commands.Debugging_TypeSys_Assemblies.Reply GetAssemblies()
        {
            Commands.Debugging_TypeSys_Assemblies cmd = new Commands.Debugging_TypeSys_Assemblies();

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_TypeSys_Assemblies, 0, cmd);

            return reply != null ? reply.Payload as Commands.Debugging_TypeSys_Assemblies.Reply : null;
        }

        public List<Commands.DebuggingResolveAssembly> ResolveAllAssemblies()
        {
            Commands.Debugging_TypeSys_Assemblies.Reply assemblies = GetAssemblies();
            List<Commands.DebuggingResolveAssembly> resolveAssemblies = new List<Commands.DebuggingResolveAssembly>();

            if (assemblies == null || assemblies.Data == null)
            {
                resolveAssemblies = new List<Commands.DebuggingResolveAssembly>();
            }
            else
            {
                List<OutgoingMessage> requests = new List<OutgoingMessage>();

                foreach (uint iAssembly in assemblies.Data)
                {
                    Commands.DebuggingResolveAssembly cmd = new Commands.DebuggingResolveAssembly()
                    {
                        Idx = iAssembly
                    };

                    requests.Add(CreateMessage(Commands.c_Debugging_Resolve_Assembly, 0, cmd));
                }

                List<IncomingMessage> replies = PerformRequestBatch(requests);

                foreach (IncomingMessage message in replies)
                {
                    if (message == null)
                    {
                        // can't happen, failing right now
                        break;
                    }

                    if (!message.IsPositiveAcknowledge())
                    {
                        // can't happen, failing right now
                        break;
                    }

                    // reply is a match for request which m_seq is same as reply m_seqReply
                    // need to check for null or invalid payload
                    var payload = requests.Find(req => req.Header.Seq == message.Header.SeqReply).Payload;

                    if (payload != null)
                    {
                        resolveAssemblies.Add(payload as Commands.DebuggingResolveAssembly);
                        resolveAssemblies[resolveAssemblies.Count - 1].Result = message.Payload as Commands.DebuggingResolveAssembly.Reply;
                    }
                    else
                    {
                        // failure
                        break;
                    }
                }
            }

            return resolveAssemblies;
        }

        public Commands.DebuggingResolveAssembly.Reply ResolveAssembly(uint idx)
        {
            Commands.DebuggingResolveAssembly cmd = new Commands.DebuggingResolveAssembly
            {
                Idx = idx
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Resolve_Assembly, 0, cmd);

            return reply != null ? reply.Payload as Commands.DebuggingResolveAssembly.Reply : null;
        }

        public enum StackValueKind
        {
            Local = 0,
            Argument = 1,
            EvalStack = 2,
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="pid"></param>
        /// <param name="depth"></param>
        /// <returns>Tuple with numOfArguments, numOfLocals, depthOfEvalStack and request success result.</returns>
        public (uint NumOfArguments, uint NnumOfLocals, uint DepthOfEvalStack, bool Success) GetStackFrameInfo(uint pid, uint depth)
        {
            Commands.Debugging_Stack_Info.Reply reply = GetStackInfo(pid, depth);

            return reply == null ? ((uint NumOfArguments, uint NnumOfLocals, uint DepthOfEvalStack, bool Success))(0, 0, 0, false) : (reply.m_numOfArguments, reply.m_numOfLocals, reply.m_depthOfEvalStack, true);
        }

        private RuntimeValue GetRuntimeValue(uint msg, object cmd)
        {
            IncomingMessage reply = PerformSyncRequest(msg, 0, cmd);

            if (reply != null && reply.Payload != null)
            {
                Commands.Debugging_Value_Reply cmdReply = reply.Payload as Commands.Debugging_Value_Reply;

                return RuntimeValue.Convert(this, cmdReply.m_values);
            }

            return null;
        }

        internal RuntimeValue GetFieldValue(RuntimeValue val, uint offset, uint fd)
        {
            Commands.Debugging_Value_GetField cmd = new Commands.Debugging_Value_GetField
            {
                m_heapblock = (val == null ? 0 : val.m_handle.m_referenceID),
                m_offset = offset,
                m_fd = fd
            };

            return GetRuntimeValue(Commands.c_Debugging_Value_GetField, cmd);
        }

        public RuntimeValue GetStaticFieldValue(uint fd)
        {
            return GetFieldValue(null, 0, fd);
        }

        /// <summary>
        /// Reads a static field of a closed generic type.
        /// </summary>
        /// <param name="fd">FieldDef index of the field.</param>
        /// <param name="declaringType">Closed declaring type of the field.</param>
        /// <returns>
        /// The value, or <see langword="null"/> if the type arguments are over the limits or don't fit in the device packet, or the device refused the request
        /// (including when that instantiation has no statics yet) or didn't answer (including firmware without this command).
        /// </returns>
        public RuntimeValue GetGenericStaticFieldValue(
            uint fd,
            Commands.Debugging_Stack_GenericContext.Node declaringType)
        {
            var cmd = Commands.Debugging_Value_GetGenericStaticField.Create(fd, declaringType);

            if (cmd == null || !FitsInPacket(cmd))
            {
                return null;
            }

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Value_GetGenericStaticField, 0, cmd);

            if (reply != null
                && reply.IsPositiveAcknowledge()
                && reply.Payload is Commands.Debugging_Value_Reply cmdReply)
            {
                return RuntimeValue.Convert(this, cmdReply.m_values);
            }

            return null;
        }

        internal RuntimeValue AssignRuntimeValue(uint heapblockSrc, uint heapblockDst)
        {
            Commands.Debugging_Value_Assign cmd = new Commands.Debugging_Value_Assign
            {
                m_heapblockSrc = heapblockSrc,
                m_heapblockDst = heapblockDst
            };

            return GetRuntimeValue(Commands.c_Debugging_Value_Assign, cmd);
        }

        internal bool SetBlock(uint heapblock, uint dt, byte[] data)
        {
            Commands.Debugging_Value_SetBlock setBlock = new Commands.Debugging_Value_SetBlock
            {
                m_heapblock = heapblock,
                m_dt = dt
            };

            data.CopyTo(setBlock.m_value, 0);

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Value_SetBlock, 0, setBlock);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        private OutgoingMessage CreateMessage_GetValue_Stack(uint pid, uint depth, StackValueKind kind, uint index)
        {
            Commands.Debugging_Value_GetStack cmd = new Commands.Debugging_Value_GetStack
            {
                m_pid = pid,
                m_depth = depth,
                m_kind = (uint)kind,
                m_index = index
            };

            return CreateMessage(Commands.c_Debugging_Value_GetStack, 0, cmd);
        }

        public bool ResizeScratchPad(int size)
        {
            Commands.Debugging_Value_ResizeScratchPad cmd = new Commands.Debugging_Value_ResizeScratchPad
            {
                m_size = size
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Value_ResizeScratchPad, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public RuntimeValue GetStackFrameValue(uint pid, uint depth, StackValueKind kind, uint index)
        {
            OutgoingMessage cmd = CreateMessage_GetValue_Stack(pid, depth, kind, index);

            IncomingMessage reply = PerformSyncRequest(cmd);

            if (reply != null)
            {
                Commands.Debugging_Value_Reply cmdReply = reply.Payload as Commands.Debugging_Value_Reply;

                return RuntimeValue.Convert(this, cmdReply.m_values);
            }

            return null;
        }

        public List<RuntimeValue> GetStackFrameValueAll(uint pid, uint depth, uint cValues, StackValueKind kind)
        {
            List<OutgoingMessage> commands = new List<OutgoingMessage>();
            List<RuntimeValue> vals = new List<RuntimeValue>();

            for (uint i = 0; i < cValues; i++)
            {
                commands.Add(CreateMessage_GetValue_Stack(pid, depth, kind, i));
            }

            List<IncomingMessage> replies = PerformRequestBatch(commands);

            if (replies != null)
            {
                foreach (IncomingMessage message in replies)
                {
                    if (message.Payload is Commands.Debugging_Value_Reply reply)
                    {
                        vals.Add(RuntimeValue.Convert(this, reply.m_values));
                    }
                }
            }

            return vals;
        }

        public RuntimeValue GetArrayElement(uint arrayReferenceId, uint index)
        {
            Commands.Debugging_Value_GetArray cmd = new Commands.Debugging_Value_GetArray
            {
                m_heapblock = arrayReferenceId,
                m_index = index
            };

            RuntimeValue rtv = GetRuntimeValue(Commands.c_Debugging_Value_GetArray, cmd);

            if (rtv != null)
            {
                rtv.m_handle.m_arrayref_referenceID = arrayReferenceId;
                rtv.m_handle.m_arrayref_index = index;
            }

            return rtv;
        }

        internal bool SetArrayElement(uint heapblock, uint index, byte[] data)
        {
            Commands.Debugging_Value_SetArray cmd = new Commands.Debugging_Value_SetArray
            {
                m_heapblock = heapblock,
                m_index = index
            };

            data.CopyTo(cmd.m_value, 0);

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Value_SetArray, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        public RuntimeValue GetScratchPadValue(int index)
        {
            Commands.Debugging_Value_GetScratchPad cmd = new Commands.Debugging_Value_GetScratchPad
            {
                m_index = index
            };

            return GetRuntimeValue(Commands.c_Debugging_Value_GetScratchPad, cmd);
        }

        public RuntimeValue AllocateObject(int scratchPadLocation, uint td)
        {
            Commands.Debugging_Value_AllocateObject cmd = new Commands.Debugging_Value_AllocateObject
            {
                m_index = scratchPadLocation,
                m_td = td
            };

            return GetRuntimeValue(Commands.c_Debugging_Value_AllocateObject, cmd);
        }

        /// <summary>
        /// Creates a new instance of a closed generic type, without running a constructor.
        /// </summary>
        /// <param name="scratchPadLocation">Scratchpad location for the instance.</param>
        /// <param name="type">Closed type to allocate.</param>
        /// <returns>
        /// The instance, or <see langword="null"/> if the type is missing, over the limits or doesn't fit in the device packet, or the device refused
        /// the request or didn't answer (including firmware without this command).
        /// </returns>
        public RuntimeValue AllocateGenericObject(
            int scratchPadLocation,
            Commands.Debugging_Stack_GenericContext.Node type)
        {
            var cmd = Commands.Debugging_Value_AllocateGenericObject.Create(scratchPadLocation, type);

            if (cmd == null || !FitsInPacket(cmd))
            {
                return null;
            }

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Value_AllocateGenericObject, 0, cmd);

            if (reply != null
                && reply.IsPositiveAcknowledge()
                && reply.Payload is Commands.Debugging_Value_Reply cmdReply)
            {
                return RuntimeValue.Convert(this, cmdReply.m_values);
            }

            return null;
        }

        /// <summary>
        /// Gets the closed declaring type of a method, as seen by an object.
        /// </summary>
        /// <param name="receiver">Object the method is called on.</param>
        /// <param name="md">MethodDef index of the method, as resolved for the object.</param>
        /// <returns>
        /// The closed declaring type, or <see langword="null"/> if it isn't generic or can't be resolved, or the device
        /// refused the request or didn't answer (including firmware without this command), or the reply is malformed.
        /// </returns>
        public Commands.Debugging_Stack_GenericContext.Node GetValueGenericContext(
            RuntimeValue receiver,
            uint md)
        {
            if (receiver == null)
            {
                return null;
            }

            Commands.Debugging_Value_GenericContext cmd = new Commands.Debugging_Value_GenericContext
            {
                m_heapblock = receiver.ReferenceId,
                m_md = md
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Value_GenericContext, 0, cmd);

            if (reply == null || !reply.IsPositiveAcknowledge())
            {
                return null;
            }

            return (reply.Payload as Commands.Debugging_Stack_GenericContext.Reply)?.Parse()?.DeclaringType;
        }

        public RuntimeValue AllocateString(int scratchPadLocation, string val)
        {
            Commands.Debugging_Value_AllocateString cmd = new Commands.Debugging_Value_AllocateString
            {
                m_index = scratchPadLocation,
                m_size = (uint)Encoding.UTF8.GetByteCount(val)
            };

            RuntimeValue rtv = GetRuntimeValue(Commands.c_Debugging_Value_AllocateString, cmd);

            if (rtv != null)
            {
                rtv.SetStringValue(val);
            }

            return rtv;
        }

        public RuntimeValue AllocateArray(int scratchPadLocation, uint td, int depth, int numOfElements)
        {
            Commands.Debugging_Value_AllocateArray cmd = new Commands.Debugging_Value_AllocateArray
            {
                m_index = scratchPadLocation,
                m_td = td,
                m_depth = (uint)depth,
                m_numOfElements = (uint)numOfElements
            };

            return GetRuntimeValue(Commands.c_Debugging_Value_AllocateArray, cmd);
        }

        public Commands.Debugging_Resolve_Type.Result ResolveType(uint td)
        {
            Commands.Debugging_Resolve_Type.Result result = (Commands.Debugging_Resolve_Type.Result)m_typeSysLookup.Lookup(TypeSysLookup.Type.Type, td);

            if (result == null)
            {
                Commands.Debugging_Resolve_Type cmd = new Commands.Debugging_Resolve_Type
                {
                    m_td = td
                };

                IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Resolve_Type, 0, cmd);

                if (reply != null)
                {

                    if (reply.Payload is Commands.Debugging_Resolve_Type.Reply cmdReply)
                    {
                        result = new Commands.Debugging_Resolve_Type.Result
                        {
                            m_name = Commands.GetZeroTerminatedString(cmdReply.m_type, false)
                        };

                        m_typeSysLookup.Add(TypeSysLookup.Type.Type, td, result);
                    }
                }
            }

            return result;
        }

        public Commands.Debugging_Resolve_Method.Result ResolveMethod(uint md)
        {
            Commands.Debugging_Resolve_Method.Result result = (Commands.Debugging_Resolve_Method.Result)m_typeSysLookup.Lookup(TypeSysLookup.Type.Method, md);

            if (result == null)
            {
                Commands.Debugging_Resolve_Method cmd = new Commands.Debugging_Resolve_Method
                {
                    m_md = md
                };

                IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Resolve_Method, 0, cmd);

                if (reply != null)
                {

                    if (reply.Payload is Commands.Debugging_Resolve_Method.Reply cmdReply)
                    {
                        result = new Commands.Debugging_Resolve_Method.Result
                        {
                            m_name = Commands.GetZeroTerminatedString(cmdReply.m_method, false),
                            m_td = cmdReply.m_td
                        };

                        m_typeSysLookup.Add(TypeSysLookup.Type.Method, md, result);
                    }
                }
            }

            return result;
        }

        public Commands.Debugging_Resolve_Field.Result ResolveField(uint fd)
        {
            Commands.Debugging_Resolve_Field.Result result = (Commands.Debugging_Resolve_Field.Result)m_typeSysLookup.Lookup(TypeSysLookup.Type.Field, fd);

            if (result == null)
            {
                Commands.Debugging_Resolve_Field cmd = new Commands.Debugging_Resolve_Field
                {
                    m_fd = fd
                };

                IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Resolve_Field, 0, cmd);
                if (reply != null)
                {

                    if (reply.Payload is Commands.Debugging_Resolve_Field.Reply cmdReply)
                    {
                        result = new Commands.Debugging_Resolve_Field.Result
                        {
                            m_name = Commands.GetZeroTerminatedString(cmdReply.m_name, false),
                            m_offset = cmdReply.m_offset,
                            m_td = cmdReply.m_td
                        };

                        m_typeSysLookup.Add(TypeSysLookup.Type.Field, fd, result);
                    }
                }
            }

            return result;
        }

        public Commands.Debugging_Resolve_AppDomain.Reply ResolveAppDomain(uint appDomainID)
        {
            if (!Capabilities.AppDomains)
                return null;

            Commands.Debugging_Resolve_AppDomain cmd = new Commands.Debugging_Resolve_AppDomain
            {
                m_id = appDomainID
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Resolve_AppDomain, 0, cmd);

            return reply != null ? reply.Payload as Commands.Debugging_Resolve_AppDomain.Reply : null;
        }

        public string GetTypeName(uint td)
        {
            Commands.Debugging_Resolve_Type.Result resolvedType = ResolveType(td);

            return resolvedType?.m_name;
        }

        public string GetMethodName(uint md, bool fIncludeType)
        {
            Commands.Debugging_Resolve_Method.Result resolvedMethod = ResolveMethod(md);
            string name = null;

            if (resolvedMethod != null)
            {
                if (fIncludeType)
                {
                    name = string.Format("{0}::{1}", GetTypeName(resolvedMethod.m_td), resolvedMethod.m_name);
                }
                else
                {
                    name = resolvedMethod.m_name;
                }
            }

            return name;
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="fd"></param>
        /// <returns>Tuple with field name, td and offset.</returns>
        public (string Td, uint Offset, uint Success) GetFieldName(uint fd)
        {
            Commands.Debugging_Resolve_Field.Result resolvedField = ResolveField(fd);

            return resolvedField != null ? (resolvedField.m_name, resolvedField.m_td, resolvedField.m_offset) : ((string Td, uint Offset, uint Success))(null, 0, 0);
        }

        public uint GetVirtualMethod(uint md, RuntimeValue obj)
        {
            Commands.Debugging_Resolve_VirtualMethod cmd = new Commands.Debugging_Resolve_VirtualMethod
            {
                m_md = md,
                m_obj = obj.ReferenceId
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Resolve_VirtualMethod, 0, cmd);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Resolve_VirtualMethod.Reply cmdReply)
                {
                    return cmdReply.m_md;
                }
            }

            return 0;
        }

        public void InjectButtons(uint pressed, uint released)
        {
            Commands.Debugging_Button_Inject cmd = new Commands.Debugging_Button_Inject
            {
                m_pressed = pressed,
                m_released = released
            };

            PerformSyncRequest(Commands.c_Debugging_Button_Inject, 0, cmd);
        }

        public List<ThreadStatus> GetThreads()
        {
            List<ThreadStatus> threads = new List<ThreadStatus>();
            uint[] pids = GetThreadList();

            if (pids != null)
            {
                for (int i = 0; i < pids.Length; i++)
                {
                    Commands.Debugging_Thread_Stack.Reply reply = GetThreadStack(pids[i]);

                    if (reply != null)
                    {
                        int depth = reply.m_data.Length;
                        ThreadStatus ts = new ThreadStatus
                        {
                            m_pid = pids[i],
                            m_status = reply.m_status,
                            m_flags = reply.m_flags,
                            m_calls = new string[depth]
                        };

                        for (int j = 0; j < depth; j++)
                        {
                            ts.m_calls[depth - 1 - j] = String.Format("{0} [IP:{1:X4}]", GetMethodName(reply.m_data[j].m_md, true), reply.m_data[j].m_IP);
                        }

                        threads.Add(ts);
                    }
                }

                return threads;
            }

            return null;
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="entrypoint"></param>
        /// <param name="storageStart"></param>
        /// <param name="storageLength"></param>
        /// <returns>Tuple with entrypoint, storageStart, storageLength and request success</returns>
        public (uint Entrypoint, uint StorageStart, uint StorageLength, bool Success) DeploymentGetStatusWithResult()
        {
            Commands.DebuggingDeploymentStatus.Reply status = DeploymentGetStatus();

            return status != null ? (status.EntryPoint, status.StorageStart, status.StorageLength, true) : ((uint Entrypoint, uint StorageStart, uint StorageLength, bool Success))(0, 0, 0, false);
        }

        public Commands.DebuggingDeploymentStatus.Reply DeploymentGetStatus()
        {
            // TODO replace with token argument
            CancellationTokenSource cancelTSource = new CancellationTokenSource();

            Commands.DebuggingDeploymentStatus cmd = new Commands.DebuggingDeploymentStatus();
            Commands.DebuggingDeploymentStatus.Reply cmdReply = null;

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Deployment_Status, Flags.c_NoCaching, cmd);

            if (reply != null)
            {
                cmdReply = reply.Payload as Commands.DebuggingDeploymentStatus.Reply;
            }

            return cmdReply;
        }

        public bool Info_SetJMC(bool fJMC, ReflectionDefinition.Kind kind, uint index)
        {
            Commands.Debugging_Info_SetJMC cmd = new Commands.Debugging_Info_SetJMC
            {
                m_fIsJMC = (uint)(fJMC ? 1 : 0),
                m_kind = (uint)kind,
                m_raw = index
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Debugging_Info_SetJMC, 0, cmd);

            return reply != null && reply.IsPositiveAcknowledge();
        }

        // MCUboot image_header / TLV constants used to compose a deployment image below.
        private const uint McubootImageMagic = 0x96f3b83d;
        private const ushort McubootTlvInfoMagic = 0x6907;
        private const ushort McubootTlvTypeSha256 = 0x10;
        private const int McubootImageHeaderStructSize = 32;

        // MCUboot writes its own trailer at the tail of every primary slot.
        // This is a flat 1 kB reserve, that keeps deployment writes from ever landing on it.
        private const int McubootTrailerReserve = 1024;

        private static void WriteUInt16LE(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
        }

        private static void WriteUInt32LE(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        /// <summary>
        /// Builds an MCUboot <c>image_header</c>, padded with the erased-flash value (0xFF) up to
        /// <paramref name="headerSize"/> bytes, matching what <c>imgtool sign --pad-header</c> produces.
        /// <c>ih_load_addr</c>, <c>ih_flags</c> and <c>ih_ver</c> are left zeroed: this image is never
        /// loaded to a fixed address and deployment images aren't independently versioned.
        /// </summary>
        private static byte[] BuildMcubootImageHeader(uint headerSize, uint imageSize)
        {
            byte[] header = new byte[headerSize];

            for (int i = McubootImageHeaderStructSize; i < header.Length; i++)
            {
                header[i] = 0xFF;
            }

            WriteUInt32LE(header, 0, McubootImageMagic);           // ih_magic
            WriteUInt16LE(header, 8, (ushort)headerSize);          // ih_hdr_size
            WriteUInt32LE(header, 12, imageSize);                  // ih_img_size

            return header;
        }

        /// <summary>
        /// Builds the unprotected TLV area MCUboot expects right after the image payload: a
        /// <c>image_tlv_info</c> header followed by a single SHA256 TLV, hashed over the header and
        /// the image payload exactly like <c>bootutil_img_hash()</c> does on the device.
        /// </summary>
        private static byte[] BuildMcubootTlvFooter(byte[] header, List<byte[]> assemblies)
        {
            byte[] hash;

            using (SHA256 sha256 = SHA256.Create())
            {
                if (assemblies.Count == 0)
                {
                    hash = sha256.ComputeHash(header);
                }
                else
                {
                    sha256.TransformBlock(header, 0, header.Length, null, 0);

                    for (int i = 0; i < assemblies.Count - 1; i++)
                    {
                        byte[] assembly = assemblies[i];
                        sha256.TransformBlock(assembly, 0, assembly.Length, null, 0);
                    }

                    byte[] lastAssembly = assemblies[assemblies.Count - 1];
                    sha256.TransformFinalBlock(lastAssembly, 0, lastAssembly.Length);

                    hash = sha256.Hash;
                }
            }

            // image_tlv_info (4 bytes) + image_tlv (4 bytes) + SHA256 hash
            byte[] footer = new byte[4 + 4 + hash.Length];

            WriteUInt16LE(footer, 0, McubootTlvInfoMagic);         // it_magic
            WriteUInt16LE(footer, 2, (ushort)footer.Length);       // it_tlv_tot
            WriteUInt16LE(footer, 4, McubootTlvTypeSha256);        // it_type
            WriteUInt16LE(footer, 6, (ushort)hash.Length);         // it_len
            Array.Copy(hash, 0, footer, 8, hash.Length);

            return footer;
        }

        private bool DeploymentExecuteIncremental(
            List<byte[]> assemblies,
            bool skipErase = false,
            IProgress<MessageWithProgress> progress = null,
            IProgress<string> log = null)
        {
            // check if we do have the map
            if (FlashSectorMap.Count != 0)
            {
                List<byte[]> chunksToWrite = new List<byte[]>(assemblies);

                if (HasMCUboot)
                {
                    // MCUboot targets required a specific layout (header + payload + TLV footer)
                    byte[] mcubootHeader = BuildMcubootImageHeader(McubootHeaderSize, (uint)assemblies.Sum(a => a.Length));
                    byte[] mcubootTlvFooter = BuildMcubootTlvFooter(mcubootHeader, assemblies);

                    chunksToWrite = new List<byte[]> { mcubootHeader };
                    chunksToWrite.AddRange(assemblies);
                    chunksToWrite.Add(mcubootTlvFooter);
                }

                // total size of the data to deploy
                int deployLength = chunksToWrite.Sum(a => a.Length);

                // build the deployment blob from the flash sector map
                // apply a filter so that we take only the blocks flag for deployment
                List<DeploymentSector> deploymentBlob = FlashSectorMap.Where(s => (s.Flags
                                                                                   & Commands.Monitor_FlashSectorMap.c_MEMORY_USAGE_MASK) == Commands.Monitor_FlashSectorMap.c_MEMORY_USAGE_DEPLOYMENT)
                                                                      .Select(s => s.ToDeploymentSector())
                                                                      .ToList();

                // rough check if there is enough room to deploy
                //
                // On MCUboot targets, hold back McubootTrailerReserve bytes at the tail of the reported region.
                int reportedCapacity = deploymentBlob.ToDeploymentBlockList().Sum(b => b.Size);
                int usableCapacity = HasMCUboot ? (reportedCapacity - McubootTrailerReserve) : reportedCapacity;

                if (usableCapacity < deployLength)
                {
                    // compose error message
                    string errorMessage = $"Deployment storage (available size: {usableCapacity} bytes) is not large enough for assemblies to deploy (total size: {deployLength} bytes).";

                    log?.Report(errorMessage);
                    progress?.Report(new MessageWithProgress(""));

                    return false;
                }

                while (chunksToWrite.Count > 0)
                {
                    //
                    // Only word-aligned chunks are allowed.
                    //
                    if (chunksToWrite.First().Length % 4 != 0)
                    {
                        log?.Report($"It's only possible to deploy word aligned assemblies. Failed to deploy assembly with {chunksToWrite.First().Length} bytes.");
                        progress?.Report(new MessageWithProgress(""));

                        return false;
                    }

                    // setup counters
                    int remainingBytes = chunksToWrite.First().Length;
                    int currentPosition = 0;

                    // find first block with available space
                    while (remainingBytes > 0)
                    {
                        // find the next sector with available space
                        var sector = deploymentBlob.FirstOrDefault(s => s.AvailableSpace > 0);

                        // check if there is available space
                        if (sector == null)
                        {
                            // couldn't find any more free blocks
                            break;
                        }
                        else
                        {
                            int bytesToCopy = Math.Min(sector.AvailableSpace, remainingBytes);

                            byte[] tempBuffer = new byte[bytesToCopy];

                            Array.Copy(chunksToWrite.First(), tempBuffer, bytesToCopy);
                            sector.DeploymentData = tempBuffer;

                            remainingBytes -= bytesToCopy;
                            currentPosition += bytesToCopy;
                        }
                    }

                    if (remainingBytes == 0)
                    {
                        // chunk fully stored for deployment, remove it from the list
                        chunksToWrite.RemoveAt(0);
                    }
                    else
                    {
                        // shouldn't happen!
                        // if got here that's because couldn't find enough space to deploy all the assemblies!!
                        string errorMessage = $"Couldn't find a free deployment block to complete the deployment (remaining: {remainingBytes} bytes).";

                        log?.Report(errorMessage);
                        progress?.Report(new MessageWithProgress(""));

                        return false;
                    }
                }

                // get the block list to deploy (not empty)
                List<DeploymentBlock> blocksToDeploy = deploymentBlob.ToDeploymentBlockList().FindAll(b => b.DeploymentData.Length > 0);
                int deploymentSize = blocksToDeploy.Sum(b => b.DeploymentData.Length);
                int deploymentOperationExecutedBytes = 0;
                int deploymentRegionSize = 0;
                int bytesDeployedCount = 0;
                int deploymentOperationTotalSize = deploymentSize;

                // start by checking if the content of the deployment region is the same as what we are about to deploy
                bool needsDeployment = false;

                foreach (DeploymentBlock block in blocksToDeploy)
                {
                    if (!PerformWriteMemoryCheck((uint)block.StartAddress, block.DeploymentData))
                    {
                        // content is different, we need to deploy
                        needsDeployment = true;

                        // no need to check further
                        break;
                    }
                }

                if (!needsDeployment)
                {
                    // all good, no need to deploy
                    log?.Report("Deployment skipped, deployment region content is the same.");
                    progress?.Report(new MessageWithProgress(""));

                    // done here
                    return true;
                }

                // compute progress information
                int deploymentTotalSize = deploymentSize;

                if (!skipErase)
                {
                    deploymentRegionSize = deploymentBlob.ToDeploymentBlockList().Sum(b => b.Size);
                    int erasedBytes = 0;

                    // compute a rough estimate of the progress step of each sector erase operation to have a consistent progress throughout the operation
                    deploymentOperationTotalSize += (int)(deploymentBlob.ToDeploymentBlockList().Count * WireProtocolPacketSize);

                    foreach (DeploymentBlock block in deploymentBlob.ToDeploymentBlockList())
                    {
                        progress?.Report(new MessageWithProgress($"Erasing block @ 0x{block.StartAddress:X8}...", (uint)erasedBytes, (uint)deploymentOperationTotalSize));
                        log?.Report($"Erasing block @ 0x{block.StartAddress:X8}...");

                        // erase memory sector
                        (AccessMemoryErrorCodes ErrorCode, bool Success) eraseMemoryResult = EraseMemory(
                            (uint)block.StartAddress,
                            (uint)block.Size);

                        if (!eraseMemoryResult.Success)
                        {
                            log?.Report($"Error erasing device memory @ 0x{block.StartAddress:X8}.");

                            return false;
                        }

                        // check the error code returned
                        if (eraseMemoryResult.ErrorCode != AccessMemoryErrorCodes.NoError)
                        {
                            log?.Report($"Error erasing device memory @ 0x{block.StartAddress:X8}. Error code: {eraseMemoryResult.ErrorCode}.");
                            progress?.Report(new MessageWithProgress(""));

                            return false;
                        }

                        // this is only used for progress reporting, is not the actual number of bytes erased
                        erasedBytes += (int)WireProtocolPacketSize;

                        // update progress counter
                        // this is only used for progress reporting, is not the actual number of bytes erased
                        deploymentOperationExecutedBytes += (int)WireProtocolPacketSize;
                    }
                }

                foreach (DeploymentBlock block in blocksToDeploy)
                {
                    // write buffer
                    AccessMemoryErrorCodes writeOpResult = WriteMemory(
                        (uint)block.StartAddress,
                        block.DeploymentData,
                        block.ProgramAligment,
                        bytesDeployedCount,
                        deploymentSize,
                        deploymentOperationExecutedBytes,
                        deploymentOperationTotalSize,
                        progress,
                        log);

                    // check operation success
                    if (writeOpResult != AccessMemoryErrorCodes.NoError)
                    {
                        progress?.Report(new MessageWithProgress(""));

                        return false;
                    }

                    // check memory
                    bool memCheck = PerformWriteMemoryCheck((uint)block.StartAddress, block.DeploymentData);

                    if (!memCheck)
                    {
                        log?.Report($"Failed memory check @ 0x{block.StartAddress:X8}.");
                        progress?.Report(new MessageWithProgress(""));

                        return false;
                    }

                    // all good
                    bytesDeployedCount += block.DeploymentData.Length;
                    deploymentOperationExecutedBytes += block.DeploymentData.Length;
                }

                // report progress
                progress?.Report(new MessageWithProgress(""));

                // deployment successful
                return true;
            }

            // invalid flash map
            progress?.Report(new MessageWithProgress(""));
            log?.Report("*** ERROR retrieving device flash map ***");

            return false;
        }

        private bool DeploymentExecuteFull(List<byte[]> assemblies, IProgress<string> progress)
        {
            uint storageStart;
            uint deployLength;
            byte[] closeHeader = new byte[8];

            // perform request
            var (Entrypoint, StorageStart, StorageLength, Success) = DeploymentGetStatusWithResult();

            // check if request was successfully executed
            if (!Success)
            {
                return false;
            }

            // fill in the local properties with the result
            storageStart = StorageStart;

            if (StorageLength == 0)
            {
                return false;
            }

            deployLength = (uint)closeHeader.Length;

            foreach (byte[] assembly in assemblies)
            {
                deployLength += (uint)assembly.Length;
            }

            progress?.Report(string.Format("Deploying assemblies for a total size of {0} bytes", deployLength));

            if (deployLength > StorageLength)
            {
                return false;
            }

            var eraseResult = EraseMemory(storageStart, deployLength);

            if (!eraseResult.Success)
            {
                return false;
            }

            foreach (byte[] assembly in assemblies)
            {
                //
                // Only word-aligned assemblies are allowed.
                //
                if (assembly.Length % 4 != 0)
                {
                    return false;
                }

                AccessMemoryErrorCodes writeResult1 = WriteMemory(storageStart, assembly);

                if (writeResult1 != AccessMemoryErrorCodes.NoError)
                {
                    return false;
                }

                storageStart += (uint)assembly.Length;
            }

            AccessMemoryErrorCodes writeResult2 = WriteMemory(storageStart, closeHeader);

            return writeResult2 == AccessMemoryErrorCodes.NoError;
        }

        /// <summary>
        /// Deploy a list of assemblies to the device and optionally reboot it.
        /// </summary>
        /// <param name="assemblies">A collection of assemblies to deploy.</param>
        /// <param name="rebootAfterDeploy"><see langword="true"/> to reboot device after a successfull deployment.</param>
        /// <param name="skipErase"><see langword="true"/> to skip erasing the storage block before writting to it.</param>
        /// <param name="progress">An <see cref="IProgress&lt;MessageWithProgress&gt;"/> object to track the progress of the deploy operation.</param>
        /// <param name="log">An <see cref="IProgress&lt;String&gt;"/> object to log the progress of the deploy operation.</param>
        /// <returns><see langword="true"/> upon a successfull deployment operation. <see langword="false"/> otherwise.</returns>
        /// <exception cref="NotSupportedException">In case the connected device doesn't have support for incremental deployment.</exception>
        public bool DeploymentExecute(
            List<byte[]> assemblies,
            bool rebootAfterDeploy = true,
            bool skipErase = false,
            IProgress<MessageWithProgress> progress = null,
            IProgress<string> log = null)
        {
            bool deployedOK;

            var executionState = GetExecutionMode();

            if (executionState == Commands.DebuggingExecutionChangeConditions.State.Unknown)
            {
                log?.Report("*** ERROR: failed to get device execution state, aborting deployment ***");
                return false;
            }

            if (!executionState.IsDeviceInStoppedState())
            {
                if (!PauseExecution())
                {
                    log?.Report("*** ERROR: failed to pause execution in device, aborting deployment ***");
                    return false;
                }
            }

            // wait even if it was already stopped: the caller may have just done it
            Thread.Sleep(ExecutionStopSettleTime);

            if (Capabilities.IncrementalDeployment)
            {
                log?.Report("Incrementally deploying assemblies to the device");

                deployedOK = DeploymentExecuteIncremental(
                    assemblies,
                    skipErase,
                    progress,
                    log);
            }
            else
            {
                throw new NotSupportedException("Current version only supports incremental deployment. Check the image source code for Debugging_Execution_QueryCLRCapabilities. The capabilities list has to include c_CapabilityFlags_IncrementalDeployment.");
            }

            if (!deployedOK)
            {
                log?.Report("*** ERROR deploying assemblies to the device ***");
            }
            else
            {
                log?.Report("Assemblies successfully deployed to the device");

                if (rebootAfterDeploy)
                {

                    progress?.Report(new MessageWithProgress("Rebooting device..."));
                    log?.Report("Rebooting device...");

                    RebootDevice(RebootOptions.ClrOnly, log);
                }
            }

            return deployedOK;
        }

        public (uint Current, bool Success) SetProfilingMode(uint iSet, uint iReset)
        {
            Commands.Profiling_Command cmd = new Commands.Profiling_Command
            {
                m_command = Commands.Profiling_Command.c_Command_ChangeConditions,
                m_parm1 = iSet,
                m_parm2 = iReset
            };

            IncomingMessage reply = PerformSyncRequest(Commands.c_Profiling_Command, 0, cmd);
            if (reply != null)
            {

                return reply.Payload is Commands.Profiling_Command.Reply cmdReply ? (cmdReply.m_raw, true) : ((uint Current, bool Success))(0, true);
            }

            return (0, false);
        }

        public bool FlushProfilingStream()
        {
            Commands.Profiling_Command cmd = new Commands.Profiling_Command
            {
                m_command = Commands.Profiling_Command.c_Command_FlushStream
            };
            PerformSyncRequest(Commands.c_Profiling_Command, 0, cmd);
            return true;
        }

        private IncomingMessage DiscoverCLRCapability(uint capabilities)
        {
            Commands.Debugging_Execution_QueryCLRCapabilities cmd = new Commands.Debugging_Execution_QueryCLRCapabilities
            {
                m_caps = capabilities
            };

            return PerformSyncRequest(Commands.c_Debugging_Execution_QueryCLRCapabilities, Flags.c_NoCaching, cmd);
        }

        private uint DiscoverCLRCapabilityAsUint(uint capabilities)
        {
            uint ret = 0;

            IncomingMessage reply = DiscoverCLRCapability(capabilities);

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Execution_QueryCLRCapabilities.Reply cmdReply && cmdReply.m_data != null && cmdReply.m_data.Length == 4)
                {
                    // can't use Converter because the deserialization of UInt32 is not supported
                    // replaced with a simple binary reader

                    MemoryStream stream = new MemoryStream(cmdReply.m_data);
                    BinaryReader reader = new BinaryReader(stream, Encoding.Unicode);

                    ret = reader.ReadUInt32();
                }
            }

            return ret;
        }

        private CLRCapabilities.Capability DiscoverCLRCapabilityFlags()
        {
            Debug.WriteLine("==============================");
            Debug.WriteLine("DiscoverCLRCapability");

            return (CLRCapabilities.Capability)DiscoverCLRCapabilityAsUint(Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilityFlags);
        }

        private CLRCapabilities.SoftwareVersionProperties DiscoverSoftwareVersionProperties()
        {
            Debug.WriteLine("==============================");
            Debug.WriteLine("DiscoverSoftwareVersionProperties");

            IncomingMessage reply = DiscoverCLRCapability(Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilitySoftwareVersion);

            Commands.Debugging_Execution_QueryCLRCapabilities.SoftwareVersion ver = new Commands.Debugging_Execution_QueryCLRCapabilities.SoftwareVersion();

            CLRCapabilities.SoftwareVersionProperties verCaps = new CLRCapabilities.SoftwareVersionProperties();

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Execution_QueryCLRCapabilities.Reply cmdReply && cmdReply.m_data != null)
                {
                    new Converter().Deserialize(ver, cmdReply.m_data);

                    verCaps = new CLRCapabilities.SoftwareVersionProperties(ver.BuildDate, ver.CompilerInfo, ver.CompilerVersion);
                }
            }

            return verCaps;
        }

        private CLRCapabilities.HalSystemInfoProperties DiscoverHalSystemInfoProperties()
        {
            Debug.WriteLine("==============================");
            Debug.WriteLine("DiscoverHalSystemInfoProperties");

            IncomingMessage reply = DiscoverCLRCapability(Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilityHalSystemInfo);

            Commands.Debugging_Execution_QueryCLRCapabilities.HalSystemInfo halSystemInfo = new Commands.Debugging_Execution_QueryCLRCapabilities.HalSystemInfo();

            CLRCapabilities.HalSystemInfoProperties halProps = new CLRCapabilities.HalSystemInfoProperties();

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Execution_QueryCLRCapabilities.Reply cmdReply && cmdReply.m_data != null)
                {
                    new Converter().Deserialize(halSystemInfo, cmdReply.m_data);

                    halProps = new CLRCapabilities.HalSystemInfoProperties(
                                    halSystemInfo.m_releaseInfo.Version, halSystemInfo.m_releaseInfo.Info,
                                    halSystemInfo.m_OemModelInfo.OEM, halSystemInfo.m_OemModelInfo.Model, halSystemInfo.m_OemModelInfo.SKU,
                                    halSystemInfo.m_OemSerialNumbers.module_serial_number, halSystemInfo.m_OemSerialNumbers.system_serial_number
                                    );
                }
            }

            return halProps;
        }

        private CLRCapabilities.ClrInfoProperties DiscoverClrInfoProperties()
        {
            Debug.WriteLine("==============================");
            Debug.WriteLine("DiscoverClrInfoProperties");

            IncomingMessage reply = DiscoverCLRCapability(Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilityClrInfo);

            Commands.Debugging_Execution_QueryCLRCapabilities.ClrInfo clrInfo = new Commands.Debugging_Execution_QueryCLRCapabilities.ClrInfo();

            CLRCapabilities.ClrInfoProperties clrInfoProps = new CLRCapabilities.ClrInfoProperties();

            if (reply != null)
            {

                if (reply.Payload is Commands.Debugging_Execution_QueryCLRCapabilities.Reply cmdReply && cmdReply.m_data != null)
                {
                    new Converter().Deserialize(clrInfo, cmdReply.m_data);

                    clrInfoProps = new CLRCapabilities.ClrInfoProperties(clrInfo.m_clrReleaseInfo.Version, clrInfo.m_clrReleaseInfo.Info, clrInfo.m_TargetFrameworkVersion.Version);
                }
            }

            return clrInfoProps;
        }

        private CLRCapabilities.TargetInfoProperties DiscoverTargetInfoProperties()
        {
            Debug.WriteLine("==============================");
            Debug.WriteLine("DiscoverTargetInfoProperties");

            IncomingMessage reply = DiscoverCLRCapability(Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilitySolutionReleaseInfo);

            ReleaseInfo targetInfo = new ReleaseInfo();

            CLRCapabilities.TargetInfoProperties targetInfoProps = new CLRCapabilities.TargetInfoProperties();

            if (reply != null)
            {
                if (reply.Payload is Commands.Debugging_Execution_QueryCLRCapabilities.Reply cmdReply && cmdReply.m_data != null)
                {

                    new Converter().Deserialize(targetInfo, cmdReply.m_data);

                    targetInfoProps = new CLRCapabilities.TargetInfoProperties(
                                                                        targetInfo.Version,
                                                                        targetInfo.Info,
                                                                        targetInfo.TargetName,
                                                                        targetInfo.PlatformName
                                                                        );
                }
            }

            return targetInfoProps;
        }

        /// <summary>
        /// Gets a list of the native assemblies available in the target device.
        /// </summary>
        /// <param name="clrVersion">nanoCLR version reported by the device. Used only to cross-check the detected record format.</param>
        /// <returns>A list of the native assemblies available in the target device</returns>
        private List<CLRCapabilities.NativeAssemblyProperties> DiscoveryInteropNativeAssemblies(Version clrVersion)
        {
            const int maxRetryCount = 2;

            Commands.Debugging_Execution_QueryCLRCapabilities.NativeAssemblies nativeInteropAssemblies = new Commands.Debugging_Execution_QueryCLRCapabilities.NativeAssemblies();
            List<CLRCapabilities.NativeAssemblyProperties> nativeAssemblies = new List<CLRCapabilities.NativeAssemblyProperties>();

            // dev notes: we have this extra processing to keep this implementation backwards compatible with older targets

            // request assembly count
            IncomingMessage reply = DiscoverCLRCapability(Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilityInteropNativeAssembliesCount);

            if (reply != null)
            {
                if (reply.IsPositiveAcknowledge())
                {
                    uint assemblyCount = 0;
                    int retryCount = 0;
                    bool batchSizeAdjusted = false;

                    if (reply.Payload is Commands.Debugging_Execution_QueryCLRCapabilities.Reply cmdReply && cmdReply.m_data != null)
                    {
                        // check length 4 = size of int32_t type
                        if (cmdReply.m_data.Length == 4)
                        {
                            // can't use Converter because the deserialization of UInt32 is not supported
                            // replaced with a simple binary reader

                            MemoryStream stream = new MemoryStream(cmdReply.m_data);
                            BinaryReader reader = new BinaryReader(stream, Encoding.Unicode);

                            assemblyCount = reader.ReadUInt32();

                            // request a single record to find out the record format used by the target
                            int recordSize = 0;

                            if (assemblyCount > 0)
                            {
                                for (int probeCount = 0; probeCount <= maxRetryCount && recordSize == 0; probeCount++)
                                {
                                    // need to pause between requests
                                    Thread.Sleep(_InterRequestSleep);

                                    // encode request for 1 record starting at index 0
                                    reply = DiscoverCLRCapability(
                                        Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilityInteropNativeAssemblies +
                                        (1u << 24));

                                    if (reply != null
                                        && reply.IsPositiveAcknowledge()
                                        && reply.Payload is Commands.Debugging_Execution_QueryCLRCapabilities.Reply probeReply
                                        && probeReply.m_data != null)
                                    {
                                        recordSize = Commands.Debugging_Execution_QueryCLRCapabilities.GetNativeAssemblyRecordSize(probeReply.m_data.Length, 1);
                                    }
                                }

                                if (recordSize == 0)
                                {
                                    Debug.WriteLine("couldn't find out the native assemblies record format");

                                    return null;
                                }

                                bool isV2Record = recordSize == Commands.Debugging_Execution_QueryCLRCapabilities.NativeAssemblyDetailsV2.Size;

                                if (clrVersion != null
                                    && clrVersion.Major >= 1
                                    && (clrVersion.Major >= 2) != isV2Record)
                                {
                                    Debug.WriteLine($"nanoCLR v{clrVersion} is reporting {(isV2Record ? "v2" : "v1")} native assemblies records");
                                }
                            }

                            // compute the assembly batch size that fits on target WP packet size
                            uint batchSize = recordSize > 0 ? WireProtocolPacketSize / (uint)recordSize : 1;
                            uint index = 0;

                            while (index < assemblyCount)
                            {
                                // get next batch

                                // need to pause between requests
                                Thread.Sleep(_InterRequestSleep);

                                // encode batch request
                                uint encodedRequest = batchSize << 24;
                                encodedRequest += index << 16;

                                // request assembly details
                                reply = DiscoverCLRCapability(
                                    Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilityInteropNativeAssemblies +
                                    encodedRequest);

                                if (reply != null)
                                {
                                    if (reply.IsPositiveAcknowledge())
                                    {
                                        cmdReply = reply.Payload as Commands.Debugging_Execution_QueryCLRCapabilities.Reply;

                                        if (cmdReply != null && cmdReply.m_data != null)
                                        {
                                            nativeAssemblies.AddRange(
                                                Commands.Debugging_Execution_QueryCLRCapabilities.ParseNativeAssemblies(
                                                    cmdReply.m_data,
                                                    recordSize));

                                            index += batchSize;

                                            // reset retry counter
                                            retryCount = 0;
                                        }
                                        else
                                        {
                                            if (retryCount < maxRetryCount)
                                            {
                                                retryCount++;
                                                // done here, try again
                                                continue;
                                            }

                                            return null;
                                        }
                                    }
                                    else
                                    {
                                        if (retryCount < maxRetryCount)
                                        {
                                            retryCount++;

                                            // done here, try again
                                            continue;
                                        }

                                        return null;
                                    }
                                }
                                else
                                {
                                    // check retry
                                    if (retryCount < maxRetryCount)
                                    {
                                        retryCount++;
                                    }
                                    else
                                    {
                                        // check if batch size has been adjusted
                                        if (!batchSizeAdjusted)
                                        {
                                            // adjust, if possible
                                            if (batchSize > 1)
                                            {
                                                // set to half the current size
                                                batchSize = (uint)Math.Floor(batchSize / 2.0);

                                                batchSizeAdjusted = true;

                                                // reset retry count
                                                retryCount = 0;

                                                // done here, try again
                                                continue;
                                            }
                                        }

                                        // nothing else to try, just quit
                                        return null;
                                    }
                                }
                            }

                            return nativeAssemblies;
                        }

                        // unexpected reply to the assembly count request
                        return null;
                    }
                }
                else
                {
                    // request failed, assuming that's because the target doesn't have support for this command, so going with the old style and get all assemblies at once

                    //////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////
                    // it should be OK to remove this after a while as all targets should be brought up to date to support c_CapabilityInteropNativeAssembliesCount //
                    //////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////////

                    reply = DiscoverCLRCapability(Commands.Debugging_Execution_QueryCLRCapabilities.c_CapabilityInteropNativeAssemblies);

                    if (reply != null)
                    {
                        if (reply.IsPositiveAcknowledge())
                        {

                            if (reply.Payload is Commands.Debugging_Execution_QueryCLRCapabilities.Reply cmdReply && cmdReply.m_data != null)
                            {
                                new Converter().Deserialize(nativeInteropAssemblies, cmdReply.m_data);

                                return nativeInteropAssemblies.NativeInteropAssemblies.Select(a => new CLRCapabilities.NativeAssemblyProperties(a.Name, a.CheckSum, a.AssemblyVersion.Version)).ToList();
                            }
                        }
                    }
                }

            }

            // device can't NEVER EVER report that no native assemblies are deployed
            return null;
        }

        private CLRCapabilities DiscoverCLRCapabilities(CancellationToken cancellationToken)
        {
            var clrFlags = DiscoverCLRCapabilityFlags();
            // check for cancellation request
            if (cancellationToken.IsCancellationRequested)
            {
                // cancellation requested
                Debug.WriteLine("cancellation requested");
                return null;
            }

            if (clrFlags == 0)
            {
                return null;
            }
            Thread.Sleep(_InterRequestSleep);

            var softwareVersion = DiscoverSoftwareVersionProperties();
            // check for cancellation request
            if (cancellationToken.IsCancellationRequested)
            {
                // cancellation requested
                Debug.WriteLine("cancellation requested");
                return null;
            }

            if (softwareVersion.BuildDate == "")
            {
                return null;
            }
            Thread.Sleep(_InterRequestSleep);

            var halSysInfo = DiscoverHalSystemInfoProperties();
            // check for cancellation request
            if (cancellationToken.IsCancellationRequested)
            {
                // cancellation requested
                Debug.WriteLine("cancellation requested");
                return null;
            }

            if (halSysInfo.halVendorInfo == "")
            {
                return null;
            }
            Thread.Sleep(_InterRequestSleep);

            var clrInfo = DiscoverClrInfoProperties();
            // check for cancellation request
            if (cancellationToken.IsCancellationRequested)
            {
                // cancellation requested
                Debug.WriteLine("cancellation requested");
                return null;
            }

            if (clrInfo.clrVendorInfo == "")
            {
                return null;
            }
            Thread.Sleep(_InterRequestSleep);

            var solutionInfo = DiscoverTargetInfoProperties();
            // check for cancellation request
            if (cancellationToken.IsCancellationRequested)
            {
                // cancellation requested
                Debug.WriteLine("cancellation requested");
                return null;
            }

            if (solutionInfo.TargetName == "")
            {
                return null;
            }

            Thread.Sleep(_InterRequestSleep);


            var nativeAssembliesInfo = DiscoveryInteropNativeAssemblies(clrInfo.clrVersion);
            // check for cancellation request
            if (cancellationToken.IsCancellationRequested)
            {
                // cancellation requested
                Debug.WriteLine("cancellation requested");
                return null;
            }

            Thread.Sleep(_InterRequestSleep);

            // sanity check for NULL native assemblies
            if (nativeAssembliesInfo == null)
            {
                Debug.WriteLine("device reporting no native assemblies deployed");
                return null;
            }

            return new CLRCapabilities(clrFlags, softwareVersion, halSysInfo, clrInfo, solutionInfo, nativeAssembliesInfo);
        }

        public CLRCapabilities.TargetInfoProperties GetTargetInfo()
        {
            return DiscoverTargetInfoProperties();
        }

        #endregion


        #region Device configuration methods

        public List<DeviceConfiguration.NetworkConfigurationProperties> GetAllNetworkConfigurations()
        {
            List<DeviceConfiguration.NetworkConfigurationProperties> networkConfigurations = new List<DeviceConfiguration.NetworkConfigurationProperties>();

            uint index = 0;
            DeviceConfiguration.NetworkConfigurationProperties networkConfig;

            do
            {
                // get next network configuration block, if available
                networkConfig = GetNetworkConfiguratonProperties(index++);

                // was there an answer?
                if (networkConfig != null)
                {
                    // add to list, if valid
                    if (!networkConfig.IsUnknown)
                    {
                        networkConfigurations.Add(networkConfig);
                    }
                }
                else
                {
                    // no reply from device or no more config blocks available
                    break;
                }
            }
            while (!networkConfig.IsUnknown);

            return networkConfigurations;
        }

        public List<DeviceConfiguration.Wireless80211ConfigurationProperties> GetAllWireless80211Configurations()
        {
            List<DeviceConfiguration.Wireless80211ConfigurationProperties> wireless80211Configurations = new List<DeviceConfiguration.Wireless80211ConfigurationProperties>();

            DeviceConfiguration.Wireless80211ConfigurationProperties wirelessConfigProperties = null;
            uint index = 0;

            do
            {
                // get next network configuration block, if available
                wirelessConfigProperties = GetWireless80211ConfiguratonProperties(index++);

                // was there an answer?
                if (wirelessConfigProperties != null)
                {
                    // add to list, if valid
                    if (!wirelessConfigProperties.IsUnknown)
                    {
                        wireless80211Configurations.Add(wirelessConfigProperties);
                    }
                }
                else
                {
                    // no reply from device or no more config blocks available
                    break;
                }
            }
            while (!wirelessConfigProperties.IsUnknown);

            return wireless80211Configurations;
        }

        public List<DeviceConfiguration.WirelessAPConfigurationProperties> GetAllWirelessAPConfigurations()
        {
            List<DeviceConfiguration.WirelessAPConfigurationProperties> wirelessAPConfigurations = new List<DeviceConfiguration.WirelessAPConfigurationProperties>();

            DeviceConfiguration.WirelessAPConfigurationProperties wirelessAPConfigProperties = null;
            uint index = 0;

            do
            {
                // get next network configuration block, if available
                wirelessAPConfigProperties = GetWirelessAPConfiguratonProperties(index++);

                // was there an answer?
                if (wirelessAPConfigProperties != null)
                {
                    // add to list, if valid
                    if (!wirelessAPConfigProperties.IsUnknown)
                    {
                        wirelessAPConfigurations.Add(wirelessAPConfigProperties);
                    }
                }
                else
                {
                    // no reply from device or no more config blocks available
                    break;
                }
            }
            while (!wirelessAPConfigProperties.IsUnknown);

            return wirelessAPConfigurations;
        }

        public DeviceConfiguration.NetworkConfigurationProperties GetNetworkConfiguratonProperties(uint configurationBlockIndex)
        {
            Debug.WriteLine("NetworkConfiguratonProperties");

            IncomingMessage reply = GetDeviceConfiguration((uint)DeviceConfiguration.DeviceConfigurationOption.Network, configurationBlockIndex);

            Commands.Monitor_QueryConfiguration.NetworkConfiguration networkConfiguration = new Commands.Monitor_QueryConfiguration.NetworkConfiguration();

            DeviceConfiguration.NetworkConfigurationProperties networkConfigProperties = null;

            if (reply != null)
            {
                if (reply.IsPositiveAcknowledge())
                {
                    if (reply.Payload is Commands.Monitor_QueryConfiguration.Reply cmdReply && cmdReply.Data != null)
                    {
                        new Converter().Deserialize(networkConfiguration, cmdReply.Data);

                        // sanity check for invalid configuration (can occur for example when flash is erased and reads as 0xFF)
                        if (networkConfiguration.StartupAddressMode > (byte)AddressMode.AutoIP)
                        {
                            // fix this to invalid
                            networkConfiguration.StartupAddressMode = (byte)AddressMode.Invalid;
                        }

                        if (networkConfiguration.InterfaceType > (byte)NetworkInterfaceType.WirelessAP)
                        {
                            // fix this to invalid
                            networkConfiguration.InterfaceType = (byte)NetworkInterfaceType.Unknown;
                        }

                        networkConfigProperties = new DeviceConfiguration.NetworkConfigurationProperties(networkConfiguration);
                    }
                }
            }

            return networkConfigProperties;
        }

        public DeviceConfiguration.Wireless80211ConfigurationProperties GetWireless80211ConfiguratonProperties(uint configurationBlockIndex)
        {
            Debug.WriteLine("NetworkWirelessConfiguratonProperties");

            IncomingMessage reply = GetDeviceConfiguration((uint)DeviceConfiguration.DeviceConfigurationOption.Wireless80211Network, configurationBlockIndex);

            Commands.Monitor_QueryConfiguration.NetworkWirelessConfiguration wirelessConfiguration = new Commands.Monitor_QueryConfiguration.NetworkWirelessConfiguration();

            DeviceConfiguration.Wireless80211ConfigurationProperties wirelessConfigProperties = null;

            if (reply != null)
            {
                if (reply.IsPositiveAcknowledge())
                {
                    if (reply.Payload is Commands.Monitor_QueryConfiguration.Reply cmdReply && cmdReply.Data != null)
                    {
                        new Converter().Deserialize(wirelessConfiguration, cmdReply.Data);

                        wirelessConfigProperties = new DeviceConfiguration.Wireless80211ConfigurationProperties(wirelessConfiguration);
                    }
                }
            }

            return wirelessConfigProperties;
        }

        public DeviceConfiguration.WirelessAPConfigurationProperties GetWirelessAPConfiguratonProperties(uint configurationBlockIndex)
        {
            Debug.WriteLine("NetworkWirelessAPConfiguratonProperties");

            IncomingMessage reply = GetDeviceConfiguration((uint)DeviceConfiguration.DeviceConfigurationOption.WirelessNetworkAP, configurationBlockIndex);

            Commands.Monitor_QueryConfiguration.NetworkWirelessAPConfiguration wirelessAPConfiguration = new Commands.Monitor_QueryConfiguration.NetworkWirelessAPConfiguration();

            DeviceConfiguration.WirelessAPConfigurationProperties wirelessAPConfigProperties = null;

            if (reply != null)
            {
                if (reply.IsPositiveAcknowledge())
                {
                    if (reply.Payload is Commands.Monitor_QueryConfiguration.Reply cmdReply && cmdReply.Data != null)
                    {
                        new Converter().Deserialize(wirelessAPConfiguration, cmdReply.Data);

                        wirelessAPConfigProperties = new DeviceConfiguration.WirelessAPConfigurationProperties(wirelessAPConfiguration);
                    }
                }
            }

            return wirelessAPConfigProperties;
        }

        private IncomingMessage GetDeviceConfiguration(uint configuration, uint configurationBlockIndex)
        {
            Commands.Monitor_QueryConfiguration cmd = new Commands.Monitor_QueryConfiguration
            {
                Configuration = configuration,
                BlockIndex = configurationBlockIndex
            };

            return PerformSyncRequest(Commands.c_Monitor_QueryConfiguration, 0, cmd);
        }

        // the device drops a request with a payload larger than its packet size
        private bool FitsInPacket(object cmd)
        {
            int size = CreateConverter().Serialize(cmd).Length;

            if (size <= WireProtocolPacketSize)
            {
                return true;
            }

            Debug.WriteLine($"{cmd.GetType().Name} takes {size} bytes, over the {WireProtocolPacketSize} bytes packet size of the device.");

            return false;
        }

        public int GetPacketMaxLength(Commands.OverheadBase cmd)
        {
            return (int)WireProtocolPacketSize - cmd.Overhead;
        }

        #region Storage methods

        /// <summary>
        /// Add a file to the device storage.
        /// </summary>
        /// <param name="fileName">File name.</param>
        /// <param name="fileContent">Content of the file.</param>
        /// <param name="operationExecutedLenght">Count of bytes already executed in this operation.</param>
        /// <param name="operationTotalLength">Total length of the operation, in bytes.</param>
        /// <param name="progress">An <see cref="IProgress&lt;MessageWithProgress&gt;"/> object to track the progress of the deploy operation.</param>
        /// <param name="log">An <see cref="IProgress&lt;String&gt;"/> object to log the progress of the deploy operation.</param>
        /// <returns>Operation result as a <see cref="StorageOperationErrorCode"/>.</returns>
        public StorageOperationErrorCode AddStorageFile(
            string fileName,
            byte[] fileContent,
            int operationExecutedLenght = 0,
            int operationTotalLength = 0,
            IProgress<MessageWithProgress> progress = null,
            IProgress<string> log = null)
        {
            // counters to manage the chunked update process
            int count = fileContent.Length;
            int position = 0;
            int packetLength = 0;

            StorageOperationErrorCode operationOutcome = StorageOperationErrorCode.WriteError;

            log?.Report($"Storing '{fileName}'...");

            while (count > 0)
            {
                // Send by chunk, the first chunk is a write, the others will be appened
                var storageOperation = new Commands.Monitor_StorageOperation();

                storageOperation.SetupOperation(
                    position == 0 ? Commands.Monitor_StorageOperation.StorageOperation.Write : Commands.Monitor_StorageOperation.StorageOperation.Append,
                    fileName);

                // get packet length, either the maximum allowed size or whatever is still available to TX
                packetLength = Math.Min(GetPacketMaxLength(storageOperation), count);

                storageOperation.PrepareForSend(fileContent, packetLength, position);

                // update offset field
                storageOperation.Offset = (uint)position;

                progress?.Report(new MessageWithProgress($"Storing '{fileName}' file in target storage...", (uint)(operationExecutedLenght + position + packetLength), (uint)operationTotalLength));
                log?.Report($"Sent {position + packetLength}/{fileContent.Length} bytes.");

                // send the file chunk to the device
                IncomingMessage reply = PerformSyncRequest(Commands.c_Monitor_StorageOperation, 0, storageOperation);

                if (reply != null)
                {
                    if (!reply.IsPositiveAcknowledge())
                    {
                        // target doesn't support this command
                        operationOutcome = StorageOperationErrorCode.NotSupported;
                    }
                    else
                    {
                        if (reply.Payload is Commands.Monitor_StorageOperation.Reply cmdReply)
                        {
                            operationOutcome = (StorageOperationErrorCode)cmdReply.ErrorCode;
                            if (operationOutcome != StorageOperationErrorCode.NoError)
                            {
                                // done here
                                break;
                            }
                        }
                        else
                        {
                            // set generic write error
                            operationOutcome = StorageOperationErrorCode.WriteError;

                            // done here
                            break;
                        }
                    }
                }
                else
                {
                    // set generic write error
                    operationOutcome = StorageOperationErrorCode.WriteError;

                    // done here
                    break;
                }

                // update counters
                count -= packetLength;
                position += packetLength;
            }

            // clear progress report message
            progress?.Report(new MessageWithProgress(""));

            if (operationOutcome != StorageOperationErrorCode.NoError)
            {
                // there was an error, compose error message...
                var errorMessage = new StringBuilder($"Error sending {packetLength} bytes to device. Store operation failed. ");

                switch (operationOutcome)
                {
                    case StorageOperationErrorCode.PlatformError:
                        errorMessage.Append("Error is platform related.");
                        break;

                    case StorageOperationErrorCode.NotSupported:
                        errorMessage = new StringBuilder($"Target doesn't have support to access storage. "); ;
                        break;

                    default:
                        errorMessage.Append("Unknown error.");
                        break;
                }

                // ...and report it
                log?.Report(errorMessage.ToString());
            }

            return operationOutcome;
        }

        /// <summary>
        /// Delete a file from the device storage.
        /// </summary>
        /// <param name="fileName">Name of file to delete.</param>
        /// <param name="operationExecutedLenght">Count of bytes already executed in this operation.</param>
        /// <param name="operationTotalLength">Total length of the operation, in bytes.</param>
        /// <param name="progress">An <see cref="IProgress&lt;MessageWithProgress&gt;"/> object to track the progress of the deploy operation.</param>
        /// <param name="log">An <see cref="IProgress&lt;String&gt;"/> object to log the progress of the deploy operation.</param>
        /// <returns>Operation result as a <see cref="StorageOperationErrorCode"/>.</returns>
        /// <remarks>
        /// When computing the operation total length, use the constant <see cref="StorageDeleteOperationProgressStep"/> as the step weight and consider that this will be executed in a single step.
        /// </remarks>
        public StorageOperationErrorCode DeleteStorageFile(
            string fileName,
            int operationExecutedLenght = 0,
            int operationTotalLength = 0,
            IProgress<MessageWithProgress> progress = null,
            IProgress<string> log = null)
        {
            StorageOperationErrorCode operationOutcome = StorageOperationErrorCode.DeleteError;

            var storop = new Commands.Monitor_StorageOperation();

            storop.SetupOperation(
                Commands.Monitor_StorageOperation.StorageOperation.Delete,
                fileName);

            storop.PrepareForSend();

            progress?.Report(new MessageWithProgress($"Deleting '{fileName}' from target storage...", (uint)(operationExecutedLenght + StorageDeleteOperationProgressStep), (uint)operationTotalLength));
            log?.Report($"Deleting '{fileName}' from target storage...");

            IncomingMessage reply = PerformSyncRequest(
                Commands.c_Monitor_StorageOperation,
                0,
                storop);

            if (reply != null)
            {
                if (!reply.IsPositiveAcknowledge())
                {
                    // target doesn't support this command
                    operationOutcome = StorageOperationErrorCode.NotSupported;
                }
                else
                {
                    if (reply.Payload is Commands.Monitor_StorageOperation.Reply cmdReply)
                    {
                        operationOutcome = (StorageOperationErrorCode)cmdReply.ErrorCode;
                    }
                    else
                    {
                        // set generic write error
                        operationOutcome = StorageOperationErrorCode.DeleteError;
                    }
                }
            }

            // clear progress report message
            progress?.Report(new MessageWithProgress(""));

            if (operationOutcome != StorageOperationErrorCode.NoError)
            {
                // there was an error, compose error message...
                var errorMessage = new StringBuilder($"Error deleting file from storage. ");

                switch (operationOutcome)
                {
                    case StorageOperationErrorCode.PlatformError:
                        errorMessage.Append("Error platform related.");
                        break;

                    case StorageOperationErrorCode.DeleteError:
                        errorMessage.Append("Couldn't delete the file.");
                        break;

                    case StorageOperationErrorCode.NotSupported:
                        errorMessage = new StringBuilder($"Target doesn't have support to access storage. "); ;
                        break;

                    default:
                        errorMessage.Append("Unknown error.");
                        break;
                }

                // ...and report it
                log?.Report(errorMessage.ToString());
            }

            return operationOutcome;
        }

        #endregion

        #endregion

        #region Configuration storage methods

        /// <summary>
        /// Gets the information about the configuration storage of the device: count of blocks of each type, limits,
        /// allowed operations and free space. The content of the blocks isn't included.
        /// </summary>
        /// <returns>The information, or <see langword="null"/> if the device firmware doesn't have the configuration storage API
        /// (firmware has to be updated to change the configuration).</returns>
        public ConfigurationStorageInfo GetConfigurationStorageInfo()
        {
            IncomingMessage reply = PerformSyncRequest(
                Commands.c_Monitor_ConfigurationInfo,
                0,
                new Commands.Monitor_ConfigurationInfo());

            if (reply != null
                && reply.IsPositiveAcknowledge()
                && reply.Payload is Commands.Monitor_ConfigurationInfo.Reply cmdReply
                && cmdReply.Version >= 1)
            {
                return new ConfigurationStorageInfo(cmdReply);
            }

            // device firmware without the configuration storage API
            return null;
        }

        /// <summary>
        /// Adds a wireless station profile. Set its Id to <see cref="DeviceConfiguration.ConfigurationBlockIdAuto"/>
        /// to have the device assign one.
        /// </summary>
        /// <param name="profile">The wireless station profile.</param>
        /// <returns>The result of the operation, with the index and the Id of the profile.</returns>
        public ConfigurationOperationResult AddConfigurationBlock(DeviceConfiguration.Wireless80211ConfigurationProperties profile)
        {
            return PerformConfigurationOperation(
                ConfigurationOperation.Add,
                DeviceConfiguration.DeviceConfigurationOption.Wireless80211Network,
                0,
                ConfigurationOperationFlags.None,
                CreateConverter().Serialize((Wireless80211ConfigurationBase)profile),
                null);
        }

        /// <summary>
        /// Adds a wireless AP profile. Set its Id to <see cref="DeviceConfiguration.ConfigurationBlockIdAuto"/>
        /// to have the device assign one.
        /// </summary>
        /// <param name="profile">The wireless AP profile.</param>
        /// <returns>The result of the operation, with the index and the Id of the profile.</returns>
        public ConfigurationOperationResult AddConfigurationBlock(DeviceConfiguration.WirelessAPConfigurationProperties profile)
        {
            return PerformConfigurationOperation(
                ConfigurationOperation.Add,
                DeviceConfiguration.DeviceConfigurationOption.WirelessNetworkAP,
                0,
                ConfigurationOperationFlags.None,
                CreateConverter().Serialize((WirelessAPConfigurationBase)profile),
                null);
        }

        /// <summary>
        /// Replaces the configuration of a network interface.
        /// </summary>
        /// <param name="configuration">The network interface configuration.</param>
        /// <param name="index">Index of the network interface.</param>
        /// <returns>The result of the operation.</returns>
        public ConfigurationOperationResult ReplaceConfigurationBlock(
            DeviceConfiguration.NetworkConfigurationProperties configuration,
            uint index)
        {
            return PerformConfigurationOperation(
                ConfigurationOperation.Replace,
                DeviceConfiguration.DeviceConfigurationOption.Network,
                index,
                ConfigurationOperationFlags.None,
                CreateConverter().Serialize((NetworkConfigurationBase)configuration),
                null);
        }

        /// <summary>
        /// Replaces a wireless station profile.
        /// </summary>
        /// <param name="profile">The wireless station profile.</param>
        /// <param name="index">Index of the profile to replace.</param>
        /// <param name="keepPassword"><see langword="true"/> to keep the password stored on the device (passwords can't be read back).</param>
        /// <returns>The result of the operation, with the Id of the profile.</returns>
        public ConfigurationOperationResult ReplaceConfigurationBlock(
            DeviceConfiguration.Wireless80211ConfigurationProperties profile,
            uint index,
            bool keepPassword = false)
        {
            return PerformConfigurationOperation(
                ConfigurationOperation.Replace,
                DeviceConfiguration.DeviceConfigurationOption.Wireless80211Network,
                index,
                keepPassword ? ConfigurationOperationFlags.KeepPassword : ConfigurationOperationFlags.None,
                CreateConverter().Serialize((Wireless80211ConfigurationBase)profile),
                null);
        }

        /// <summary>
        /// Replaces a wireless AP profile.
        /// </summary>
        /// <param name="profile">The wireless AP profile.</param>
        /// <param name="index">Index of the profile to replace.</param>
        /// <param name="keepPassword"><see langword="true"/> to keep the password stored on the device (passwords can't be read back).</param>
        /// <returns>The result of the operation, with the Id of the profile.</returns>
        public ConfigurationOperationResult ReplaceConfigurationBlock(
            DeviceConfiguration.WirelessAPConfigurationProperties profile,
            uint index,
            bool keepPassword = false)
        {
            return PerformConfigurationOperation(
                ConfigurationOperation.Replace,
                DeviceConfiguration.DeviceConfigurationOption.WirelessNetworkAP,
                index,
                keepPassword ? ConfigurationOperationFlags.KeepPassword : ConfigurationOperationFlags.None,
                CreateConverter().Serialize((WirelessAPConfigurationBase)profile),
                null);
        }

        /// <summary>
        /// Deletes a configuration block. The indexes of the blocks of the same type that follow shift down by one.
        /// Deleting a network interface configuration resets it to the defaults.
        /// </summary>
        /// <param name="option">Type of the configuration block.</param>
        /// <param name="index">Index of the block to delete.</param>
        /// <param name="force"><see langword="true"/> to delete a wireless profile that a network interface is using.</param>
        /// <returns>The result of the operation.</returns>
        public ConfigurationOperationResult DeleteConfigurationBlock(
            DeviceConfiguration.DeviceConfigurationOption option,
            uint index,
            bool force = false)
        {
            return PerformConfigurationOperation(
                ConfigurationOperation.Delete,
                option,
                index,
                force ? ConfigurationOperationFlags.Force : ConfigurationOperationFlags.None,
                null,
                null);
        }

        /// <summary>
        /// Stores the CA root certificates bundle, replacing the one stored, if any. Certificates can't be read back.
        /// </summary>
        /// <param name="certificate">The certificates (PEM or DER).</param>
        /// <param name="progress">An <see cref="IProgress&lt;MessageWithProgress&gt;"/> object to track the progress of the operation.</param>
        /// <returns>The result of the operation.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="certificate"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="certificate"/> is empty. Use <see cref="DeleteRootCaBundle"/> to remove it.</exception>
        public ConfigurationOperationResult StoreRootCaBundle(
            byte[] certificate,
            IProgress<MessageWithProgress> progress = null)
        {
            ValidateCertificate(certificate, nameof(DeleteRootCaBundle));

            return StoreCertificate(
                DeviceConfiguration.DeviceConfigurationOption.X509Certificate,
                CreateConverter().Serialize(new X509CaRootBundleBase()
                {
                    Marker = Encoding.UTF8.GetBytes(DeviceConfiguration.MarkerConfigurationX509CaRootBundle_v1),
                    CertificateSize = (uint)certificate.Length,
                    Certificate = certificate
                }),
                progress);
        }

        /// <summary>
        /// Stores the device certificate, replacing the one stored, if any. Certificates can't be read back.
        /// </summary>
        /// <param name="certificate">The certificate and private key (PEM or DER).</param>
        /// <param name="progress">An <see cref="IProgress&lt;MessageWithProgress&gt;"/> object to track the progress of the operation.</param>
        /// <returns>The result of the operation.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="certificate"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="certificate"/> is empty. Use <see cref="DeleteDeviceCertificate"/> to remove it.</exception>
        public ConfigurationOperationResult StoreDeviceCertificate(
            byte[] certificate,
            IProgress<MessageWithProgress> progress = null)
        {
            ValidateCertificate(certificate, nameof(DeleteDeviceCertificate));

            return StoreCertificate(
                DeviceConfiguration.DeviceConfigurationOption.X509DeviceCertificates,
                CreateConverter().Serialize(new X509DeviceCertificatesBase()
                {
                    Marker = Encoding.UTF8.GetBytes(DeviceConfiguration.MarkerConfigurationX509DeviceCertificate_v1),
                    CertificateSize = (uint)certificate.Length,
                    Certificate = certificate
                }),
                progress);
        }

        /// <summary>
        /// Deletes the CA root certificates bundle.
        /// </summary>
        /// <returns>The result of the operation, <see cref="ConfigurationOperationError.NotFound"/> if there is none stored.</returns>
        public ConfigurationOperationResult DeleteRootCaBundle()
        {
            return DeleteConfigurationBlock(DeviceConfiguration.DeviceConfigurationOption.X509Certificate, 0);
        }

        /// <summary>
        /// Deletes the device certificate.
        /// </summary>
        /// <returns>The result of the operation, <see cref="ConfigurationOperationError.NotFound"/> if there is none stored.</returns>
        public ConfigurationOperationResult DeleteDeviceCertificate()
        {
            return DeleteConfigurationBlock(DeviceConfiguration.DeviceConfigurationOption.X509DeviceCertificates, 0);
        }

        /// <summary>
        /// Stores the WP authentication token of the device, replacing the one stored, if any.
        /// The token can't be read back.
        /// </summary>
        /// <param name="token">The token (UTF-8, at most <see cref="DeviceConfiguration.WPAuthTokenMaxTokenLength"/> bytes).
        /// An empty token turns the authentication off, even if the firmware has a default token.</param>
        /// <returns>The result of the operation. <see cref="ConfigurationOperationError.NotSupported"/> if the firmware has
        /// no network channel.</returns>
        /// <remarks>
        /// The device reads the token once, when the network channel starts: the change takes effect after a full
        /// device reboot (not a CLR-only reboot).
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="token"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">The UTF-8 encoding of <paramref name="token"/> is longer than
        /// <see cref="DeviceConfiguration.WPAuthTokenMaxTokenLength"/> bytes.</exception>
        public ConfigurationOperationResult StoreWPAuthToken(string token)
        {
            // single instance: replace the one at index 0, or add it if there is none
            return PerformConfigurationOperation(
                ConfigurationOperation.Replace,
                DeviceConfiguration.DeviceConfigurationOption.WPAuthToken,
                0,
                ConfigurationOperationFlags.Upsert,
                CreateConverter().Serialize(WPAuthTokenConfigurationBase.Create(token)),
                null);
        }

        /// <summary>
        /// Deletes the WP authentication token stored in the device, so the default of the firmware
        /// (if any) applies again.
        /// </summary>
        /// <returns>The result of the operation, <see cref="ConfigurationOperationError.NotFound"/> if there is none stored.</returns>
        /// <remarks>
        /// The device reads the token once, when the network channel starts: the change takes effect after a full
        /// device reboot (not a CLR-only reboot).
        /// </remarks>
        public ConfigurationOperationResult DeleteWPAuthToken()
        {
            return DeleteConfigurationBlock(DeviceConfiguration.DeviceConfigurationOption.WPAuthToken, 0);
        }

        private static void ValidateCertificate(
            byte[] certificate,
            string deleteMethod)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            // an empty certificate isn't a valid block, the device would reject it with InvalidBlock
            if (certificate.Length == 0)
            {
                throw new ArgumentException($"The certificate is empty. To remove it use {deleteMethod}.", nameof(certificate));
            }
        }

        private ConfigurationOperationResult StoreCertificate(
            DeviceConfiguration.DeviceConfigurationOption option,
            byte[] block,
            IProgress<MessageWithProgress> progress)
        {
            // single instance: replace the one at index 0, or add it if there is none
            return PerformConfigurationOperation(
                ConfigurationOperation.Replace,
                option,
                0,
                ConfigurationOperationFlags.Upsert,
                block,
                progress);
        }

        private ConfigurationOperationResult PerformConfigurationOperation(
            ConfigurationOperation operation,
            DeviceConfiguration.DeviceConfigurationOption option,
            uint index,
            ConfigurationOperationFlags flags,
            byte[] block,
            IProgress<MessageWithProgress> progress)
        {
            block ??= Array.Empty<byte>();

            // on flash-sector targets the chunk with the Last flag makes the device erase and rewrite the whole config region
            // before replying, so that chunk gets a longer timeout
            int lastChunkTimeout = GetConfigurationEraseTimeout(GetConfigurationStorageInfo());

            int position = 0;

            do
            {
                var cmd = new Commands.Monitor_ConfigurationOperation
                {
                    Operation = (uint)operation,
                    Configuration = (uint)option,
                    BlockIndex = index,
                    TotalLength = (uint)block.Length
                };

                // get chunk length, either the maximum allowed size or whatever is still available to send
                int chunkLength = Math.Min(GetPacketMaxLength(cmd), block.Length - position);

                ConfigurationOperationFlags chunkFlags = flags;

                if (position == 0)
                {
                    chunkFlags |= ConfigurationOperationFlags.First;
                }

                if (position + chunkLength >= block.Length)
                {
                    chunkFlags |= ConfigurationOperationFlags.Last;
                }

                cmd.Flags = (uint)chunkFlags;
                cmd.PrepareForSend(block, chunkLength, position);

                IncomingMessage reply = PerformSyncRequest(
                    Commands.c_Monitor_ConfigurationOperation,
                    0,
                    cmd,
                    chunkFlags.HasFlag(ConfigurationOperationFlags.Last) ? lastChunkTimeout : TIMEOUT_DEFAULT);

                if (reply == null)
                {
                    return new ConfigurationOperationResult(ConfigurationOperationError.NoReply);
                }

                if (!reply.IsPositiveAcknowledge()
                    || reply.Payload is not Commands.Monitor_ConfigurationOperation.Reply cmdReply)
                {
                    // device firmware without the configuration storage API
                    return new ConfigurationOperationResult(ConfigurationOperationError.FirmwareUpdateRequired);
                }

                position += chunkLength;

                if ((ConfigurationOperationError)cmdReply.ErrorCode != ConfigurationOperationError.Pending)
                {
                    progress?.Report(new MessageWithProgress(""));

                    return new ConfigurationOperationResult(cmdReply);
                }

                progress?.Report(new MessageWithProgress(
                    "Sending configuration block to the device...",
                    (uint)position,
                    (uint)block.Length));
            }
            while (position < block.Length);

            // the device is still waiting for data after the last chunk
            return new ConfigurationOperationResult(ConfigurationOperationError.Sequence);
        }

        /// <summary>
        /// Timeout for the last chunk of a configuration operation. <see cref="TIMEOUT_DEFAULT"/> (the engine default timeout)
        /// unless the device reports <see cref="ConfigurationStorageFlags.ErasesStorage"/>.
        /// </summary>
        private int GetConfigurationEraseTimeout(ConfigurationStorageInfo storageInfo)
        {
            if (storageInfo is null
                || !storageInfo.Flags.HasFlag(ConfigurationStorageFlags.ErasesStorage))
            {
                return TIMEOUT_DEFAULT;
            }

            // On the last chunk the device erases the whole config region, writes the new image, reads it back to verify it
            // and, on a failure, writes it once more. All of that happens before it replies.
            const int eraseTimePerkb = 100;
            const int writeTimePerkb = 100;

            // config region size to assume if the device doesn't report it: largest STM32F4/F7 config sector
            const uint defaultConfigRegionSize = 128 * 1024;

            // to account for comm times and for the processing of the operation on the device (same as EraseMemory)
            const int extraTimeoutForErase = 800;

            uint regionSizeKb = ((storageInfo.TotalSize ?? defaultConfigRegionSize) + 1023) / 1024;

            int timeout = (int)(regionSizeKb * (eraseTimePerkb + writeTimePerkb)) + extraTimeoutForErase;

            // never shorter than the default timeout
            return Math.Max(timeout, DefaultTimeout);
        }

        #endregion

        private void StartBackgroundProcessor()
        {
            var thread = new Thread(new ThreadStart(IncomingMessagesListener))
            {
                IsBackground = true
            };

            // assigned before starting it: the listener stops when it finds the field empty
            _backgroundProcessor = thread;

            thread.Start();
        }
    }
}
