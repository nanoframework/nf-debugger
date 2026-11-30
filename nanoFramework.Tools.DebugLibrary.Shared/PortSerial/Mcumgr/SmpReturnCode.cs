// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>SMP protocol return codes carried in the <c>rc</c> CBOR field of response payloads.</summary>
    internal enum SmpReturnCode
    {
        /// <summary>Success.</summary>
        Ok = 0,
        /// <summary>Command or feature not supported by the device.</summary>
        NotSupported = 8,
    }
}
