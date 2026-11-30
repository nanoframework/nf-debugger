// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>
    /// Outcome of an SMP deployment erase.
    /// </summary>
    public enum SmpEraseStatus
    {
        /// <summary>The device confirmed the erase.</summary>
        Success,

        /// <summary>The device didn't answer in time.</summary>
        Timeout,

        /// <summary>The serial port couldn't be opened or used (busy, gone, I/O error).</summary>
        PortUnavailable,

        /// <summary>The device answered with an error return code (see the message for rc=...).</summary>
        Refused,
    }

    /// <summary>
    /// Thrown when an SMP command doesn't get a response within the configured timeout.
    /// </summary>
    public class McumgrTimeoutException : Exception
    {
        public McumgrTimeoutException()
        {
        }

        public McumgrTimeoutException(string message) : base(message)
        {
        }

        public McumgrTimeoutException(string message, Exception innerException) : base(message, innerException)
        {
        }
    }
}
