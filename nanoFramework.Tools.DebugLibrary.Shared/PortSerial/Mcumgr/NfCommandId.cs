// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace nanoFramework.Tools.Debugger.Mcumgr
{
    /// <summary>Command IDs for the <see cref="SmpGroup.NanoFramework"/> custom group.</summary>
    internal enum NfCommandId : byte
    {
        /// <summary>Query nanoFramework runtime information (target, CLR version, OEM, MCUboot presence).</summary>
        DeviceInfo = 5,
    }
}
