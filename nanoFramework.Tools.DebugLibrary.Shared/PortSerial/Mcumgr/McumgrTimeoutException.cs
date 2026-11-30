// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace nanoFramework.Tools.Debugger.Mcumgr
{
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
