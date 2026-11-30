// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>
    /// Details of a device found running the MCUboot SMP (serial recovery) client.
    /// </summary>
    public class McubootSmpInfo
    {
        /// <summary>MCUmgr transport parameters (the probe reply).</summary>
        public McumgrParameters Parameters { get; set; }

        /// <summary>Image slots reported by the device, if they could be read.</summary>
        public List<McumgrImageInfo> Images { get; set; }

        /// <summary>Reason the image list couldn't be read, if it failed.</summary>
        public string ImageListError { get; set; }

        /// <summary>Device identity reported by the bootloader, if supported.</summary>
        public McumgrDeviceInfo DeviceInfo { get; set; }
    }

    /// <summary>
    /// Detects devices running the MCUboot SMP client on a serial port.
    /// </summary>
    internal static class McubootSmpProbe
    {
        internal const int BaudRate = 115_200;
        internal const int ProbeTimeoutMs = 500;
        internal const int DetailsTimeoutMs = 5_000;
        internal const int EraseTimeoutMs = 30_000;

        /// <summary>
        /// Erases the deployment partition (secondary slot) of the device on a serial port. The port must not be open.
        /// </summary>
        /// <exception cref="InvalidOperationException">The device refused the command.</exception>
        /// <exception cref="McumgrTimeoutException">The device didn't answer in time.</exception>
        public static void EraseDeploymentSecondary(string portName)
        {
            using (var client = new McumgrClient(portName, BaudRate, EraseTimeoutMs))
            {
                client.Open();
                client.EraseDeploymentSecondary();
            }
        }

        /// <summary>
        /// Tells if an exception is a failure to talk to the device, as opposed to a bug.
        /// </summary>
        internal static bool IsCommunicationFailure(Exception ex)
        {
            return ex is McumgrTimeoutException
                   || ex is UnauthorizedAccessException
                   || ex is IOException
                   || ex is ArgumentException
                   || ex is InvalidOperationException
                   || ex is TimeoutException;
        }

        /// <summary>
        /// Resets the device on a serial port, so it boots normally. The port must not be open.
        /// </summary>
        public static void Reset(string portName)
        {
            using (var client = new McumgrClient(portName, BaudRate, ProbeTimeoutMs))
            {
                client.Open();
                client.Reset();
            }
        }

        /// <summary>
        /// Probes a serial port for an MCUboot SMP responder. The port must not be open.
        /// </summary>
        /// <returns>The device info, or <see langword="null"/> if no SMP responder answered.</returns>
        public static McubootSmpInfo Probe(
            string portName,
            CancellationToken cancellationToken)
        {
            try
            {
                using (var client = new McumgrClient(portName, BaudRate, ProbeTimeoutMs))
                {
                    client.Open();

                    var info = new McubootSmpInfo
                    {
                        Parameters = client.GetParameters(cancellationToken)
                    };

                    // slot signature validation can be slow
                    client.TimeoutMs = DetailsTimeoutMs;

                    try
                    {
                        info.Images = client.GetImageList(cancellationToken);
                    }
                    catch (Exception ex) when (ex is McumgrTimeoutException || ex is IOException || ex is InvalidOperationException)
                    {
                        info.ImageListError = ex.Message;
                    }

                    try
                    {
                        var deviceInfo = client.GetDeviceInfo(cancellationToken);

                        // older bootloaders reply ENOTSUP, which decodes to an empty info
                        if (!string.IsNullOrEmpty(deviceInfo?.TargetName))
                        {
                            info.DeviceInfo = deviceInfo;
                        }
                    }
                    catch (Exception ex) when (ex is McumgrTimeoutException || ex is IOException || ex is InvalidOperationException)
                    {
                        // device info is optional
                    }

                    return info;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is McumgrTimeoutException
                                       || ex is UnauthorizedAccessException
                                       || ex is IOException
                                       || ex is ArgumentException
                                       || ex is InvalidOperationException
                                       || ex is TimeoutException)
            {
                return null;
            }
        }
    }
}
